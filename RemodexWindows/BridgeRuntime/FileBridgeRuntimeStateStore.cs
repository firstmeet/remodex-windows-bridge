using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace RemodexWindows.BridgeRuntime;

public sealed class FileBridgeRuntimeStateStore(string stateDirectory) : IBridgeRuntimeStateStore
{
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
        WriteJson(StatusPath, status);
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
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(
                LogPath,
                $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}",
                Encoding.UTF8);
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

                return JsonSerializer.Deserialize<T>(File.ReadAllText(path, Encoding.UTF8));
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
            File.WriteAllText(path, JsonSerializer.Serialize(value, _jsonOptions), Encoding.UTF8);
        }
    }

    private void DeleteIfExists(string path)
    {
        lock (_fileGate)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static string CreateToken(int byteCount)
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteCount))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
