using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace RemodexWindows.BridgeRuntime;

public sealed class FileBridgeRuntimeStateStore(string stateDirectory) : IBridgeRuntimeStateStore
{
    private const int FileRetryCount = 5;
    private static readonly TimeSpan FileRetryDelay = TimeSpan.FromMilliseconds(50);
    private readonly object _fileGate = new();
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    public string StateDirectory { get; } = stateDirectory;

    public WindowsBridgeConfig? LoadConfig()
    {
        return ReadJson<WindowsBridgeConfig>(ConfigPath);
    }

    public void SaveConfig(WindowsBridgeConfig config)
    {
        WriteJson(ConfigPath, config);
    }

    public WindowsBridgeRuntimeStatus? LoadRuntimeStatus()
    {
        return ReadJson<WindowsBridgeRuntimeStatus>(StatusPath);
    }

    public void SaveRuntimeStatus(WindowsBridgeRuntimeStatus status)
    {
        TryWriteJson(StatusPath, status);
    }

    public WindowsBridgePairingPayload? LoadPairingPayload()
    {
        return ReadJson<WindowsBridgePairingPayload>(NativePairingPath);
    }

    public void SavePairingPayload(WindowsBridgePairingPayload payload)
    {
        WriteJson(NativePairingPath, payload);
        WriteJson(PairingPath, new
        {
            pairingCode = payload.PairingCode,
            createdAt = payload.CreatedAt,
            pairingPayload = payload.Payload,
        });
    }

    public WindowsBridgeDeviceIdentity LoadOrCreateDeviceIdentity()
    {
        var identity = ReadJson<WindowsBridgeDeviceIdentity>(IdentityPath);
        if (identity is not null &&
            !string.IsNullOrWhiteSpace(identity.DeviceId) &&
            !string.IsNullOrWhiteSpace(identity.IdentityPublicKey) &&
            !string.IsNullOrWhiteSpace(identity.IdentityPrivateKey))
        {
            return identity;
        }

        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var keyPair = generator.GenerateKeyPair();
        var privateKey = (Ed25519PrivateKeyParameters)keyPair.Private;
        var publicKey = (Ed25519PublicKeyParameters)keyPair.Public;
        var created = new WindowsBridgeDeviceIdentity(
            DeviceId: $"windows-{CreateToken(18)}",
            IdentityPublicKey: Convert.ToBase64String(publicKey.GetEncoded()),
            IdentityPrivateKey: Convert.ToBase64String(privateKey.GetEncoded()),
            TrustedPhones: new Dictionary<string, string>());
        SaveDeviceIdentity(created);
        return created;
    }

    public void SaveDeviceIdentity(WindowsBridgeDeviceIdentity identity)
    {
        WriteJson(IdentityPath, identity);
    }

    public IReadOnlyList<string> ReadLogTail()
    {
        lock (_fileGate)
        {
            if (!File.Exists(LogPath))
            {
                return [];
            }

            return File.ReadLines(LogPath, Encoding.UTF8)
                .TakeLast(80)
                .ToArray();
        }
    }

    public void AppendLog(string message)
    {
        lock (_fileGate)
        {
            try
            {
                TryWithFileRetries(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                    File.AppendAllText(
                        LogPath,
                        $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}",
                        Encoding.UTF8);
                });
            }
            catch
            {
                // Runtime diagnostics are best effort and must not crash the bridge.
            }
        }
    }

    public void ClearTransientRuntimeState()
    {
        DeleteIfExists(StatusPath);
        DeleteIfExists(PairingPath);
        DeleteIfExists(NativePairingPath);
    }

    public void RevokeTrust()
    {
        ClearTransientRuntimeState();
        DeleteIfExists(TrustPath);
        var identity = LoadOrCreateDeviceIdentity();
        SaveDeviceIdentity(identity with { TrustedPhones = new Dictionary<string, string>() });
        AppendLog("Revoked local bridge trust state.");
    }

    private string ConfigPath => Path.Combine(StateDirectory, "windows-bridge-config.json");

    private string StatusPath => Path.Combine(StateDirectory, "windows-bridge-status.json");

    private string PairingPath => Path.Combine(StateDirectory, "pairing-session.json");

    private string NativePairingPath => Path.Combine(StateDirectory, "windows-pairing-session.json");

    private string TrustPath => Path.Combine(StateDirectory, "bridge-device-state.json");

    private string IdentityPath => Path.Combine(StateDirectory, "windows-device-identity.json");

    private string LogPath => Path.Combine(StateDirectory, "logs", "windows-bridge.log");

    private T? ReadJson<T>(string path)
    {
        lock (_fileGate)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return default;
                }

                return JsonSerializer.Deserialize<T>(ReadAllTextWithRetries(path));
            }
            catch (Exception ex)
            {
                AppendLog($"Could not read {Path.GetFileName(path)}: {ex.Message}");
                return default;
            }
        }
    }

    private void WriteJson<T>(string path, T value)
    {
        lock (_fileGate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteAllTextAtomically(path, JsonSerializer.Serialize(value, _jsonOptions));
        }
    }

    private void TryWriteJson<T>(string path, T value)
    {
        try
        {
            WriteJson(path, value);
        }
        catch (Exception ex) when (IsTransientFileException(ex))
        {
            AppendLog($"Could not write {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private void DeleteIfExists(string path)
    {
        lock (_fileGate)
        {
            TryWithFileRetries(() =>
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            });
        }
    }

    private static string ReadAllTextWithRetries(string path)
    {
        return WithFileRetries(() => File.ReadAllText(path, Encoding.UTF8));
    }

    private static void WriteAllTextAtomically(string path, string value)
    {
        TryWithFileRetries(() =>
        {
            var directory = Path.GetDirectoryName(path)!;
            var tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(tempPath, value, Encoding.UTF8);
                if (File.Exists(path))
                {
                    File.Replace(tempPath, path, null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
            finally
            {
                TryDeleteTempFile(tempPath);
            }
        });
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort cleanup for a transient write file.
        }
    }

    private static void TryWithFileRetries(Action action)
    {
        WithFileRetries(
            () =>
            {
                action();
                return true;
            });
    }

    private static T WithFileRetries<T>(Func<T> action)
    {
        for (var attempt = 1; ; attempt += 1)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (IsTransientFileException(ex) && attempt < FileRetryCount)
            {
                Thread.Sleep(FileRetryDelay);
            }
        }
    }

    private static bool IsTransientFileException(Exception ex)
    {
        return ex is IOException or UnauthorizedAccessException;
    }

    private static string CreateToken(int byteCount)
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteCount))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
