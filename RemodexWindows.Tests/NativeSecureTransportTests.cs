using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using RemodexWindows.BridgeRuntime;
using Xunit;

namespace RemodexWindows.Tests;

public sealed class NativeSecureTransportTests
{
    [Fact]
    public async Task PairingPayloadUsesSecureTransportVersionAndIdentityFields()
    {
        var store = new InMemoryStateStore();
        var controller = new NativeWindowsBridgeServiceController(
            store,
            new EmptyRelayClientFactory(),
            () => DateTimeOffset.Parse("2026-06-14T12:00:00Z"));

        await controller.ConfigureAndStartAsync(new WindowsBridgeConfig(
            @"C:\state",
            "ws://127.0.0.1:9000/relay",
            null,
            null,
            false));

        var payload = store.PairingPayload!.Payload;
        Assert.Equal(NativeSecureTransport.PairingQrVersion, payload["v"]);
        Assert.Equal("windows-device", payload["macDeviceId"]);
        Assert.Equal("mac-public", payload["macIdentityPublicKey"]);
        Assert.Equal(1781438700000, payload["expiresAt"]);
    }

    [Fact]
    public void RejectsPlaintextJsonRpcBeforeSecureHandshake()
    {
        var transport = CreateTransport();
        var controlMessages = new List<JsonElement>();

        var handled = transport.HandleIncomingWireMessage(
            """{"id":"1","method":"initialize","params":{}}""",
            message =>
            {
                controlMessages.Add(ToJsonElement(message));
                return Task.CompletedTask;
            },
            _ => throw new InvalidOperationException("plaintext should not be forwarded"));

        Assert.True(handled);
        Assert.Equal("secureError", controlMessages[0].GetProperty("kind").GetString());
        Assert.Equal("update_required", controlMessages[0].GetProperty("code").GetString());
    }

    [Fact]
    public void ClientHelloReturnsServerHelloShape()
    {
        var macIdentity = CreateEd25519KeyPair();
        var phoneIdentity = CreateEd25519KeyPair();
        var phoneEphemeral = CreateX25519KeyPair();
        var transport = CreateTransport(new WindowsBridgeDeviceIdentity(
            "windows-device",
            macIdentity.PublicKey,
            macIdentity.PrivateKey));
        var controlMessages = new List<JsonElement>();

        var handled = transport.HandleIncomingWireMessage(
            """
            {
              "kind": "clientHello",
              "protocolVersion": 1,
              "sessionId": "live-session",
              "handshakeMode": "qr_bootstrap",
              "phoneDeviceId": "phone-1",
              "phoneIdentityPublicKey": "__PHONE_IDENTITY__",
              "phoneEphemeralPublicKey": "__PHONE_EPHEMERAL__",
              "clientNonce": "AQID"
            }
            """.Replace("__PHONE_IDENTITY__", phoneIdentity.PublicKey)
                .Replace("__PHONE_EPHEMERAL__", phoneEphemeral.PublicKey),
            message =>
            {
                controlMessages.Add(ToJsonElement(message));
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask);

        Assert.True(handled);
        var serverHello = controlMessages.Single();
        Assert.Equal("serverHello", serverHello.GetProperty("kind").GetString());
        Assert.Equal(1, serverHello.GetProperty("protocolVersion").GetInt32());
        Assert.Equal("live-session", serverHello.GetProperty("sessionId").GetString());
        Assert.Equal("windows-device", serverHello.GetProperty("macDeviceId").GetString());
        Assert.Equal(macIdentity.PublicKey, serverHello.GetProperty("macIdentityPublicKey").GetString());
        Assert.Equal("AQID", serverHello.GetProperty("clientNonce").GetString());
        Assert.Equal(1781438700000, serverHello.GetProperty("expiresAtForTranscript").GetInt64());
        Assert.False(string.IsNullOrWhiteSpace(serverHello.GetProperty("macSignature").GetString()));
    }

    [Fact]
    public void ClientHelloRejectsInvalidSession()
    {
        var transport = CreateTransport();
        var controlMessages = new List<JsonElement>();

        var handled = transport.HandleIncomingWireMessage(
            """
            {
              "kind": "clientHello",
              "protocolVersion": 1,
              "sessionId": "wrong-session",
              "handshakeMode": "qr_bootstrap",
              "phoneDeviceId": "phone-1",
              "phoneIdentityPublicKey": "phone-public",
              "phoneEphemeralPublicKey": "phone-ephemeral",
              "clientNonce": "AQID"
            }
            """,
            message =>
            {
                controlMessages.Add(ToJsonElement(message));
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask);

        Assert.True(handled);
        Assert.Equal("secureError", controlMessages[0].GetProperty("kind").GetString());
        Assert.Equal("update_required", controlMessages[0].GetProperty("code").GetString());
    }

    [Fact]
    public void NativePlaintextTestMessagesForwardToApplicationAndOutboundQueueWrapsResponse()
    {
        var transport = CreateTransport(allowNativePlaintextForTest: true);
        var applicationMessages = new List<string>();
        var wireMessages = new List<JsonElement>();

        var handled = transport.HandleIncomingWireMessage(
            """{"kind":"nativePlaintextForTest","payloadText":"{\"id\":\"1\",\"method\":\"thread/list\"}"}""",
            _ => Task.CompletedTask,
            message =>
            {
                applicationMessages.Add(message);
                return Task.CompletedTask;
            });

        var queued = transport.QueueOutboundApplicationMessage(
            """{"id":"1","result":{"ok":true}}""",
            message =>
            {
                wireMessages.Add(ToJsonElement(message));
                return Task.CompletedTask;
            });

        Assert.True(handled);
        Assert.True(queued);
        Assert.Equal("""{"id":"1","method":"thread/list"}""", Assert.Single(applicationMessages));
        Assert.Equal("nativePlaintextForTest", wireMessages[0].GetProperty("kind").GetString());
        Assert.Equal("""{"id":"1","result":{"ok":true}}""", wireMessages[0].GetProperty("payloadText").GetString());
    }

    [Fact]
    public void TrustedReconnectRoundTripsEncryptedPayloads()
    {
        var macIdentity = CreateEd25519KeyPair();
        var phoneIdentity = CreateEd25519KeyPair();
        var phoneEphemeral = CreateX25519KeyPair();
        var transport = CreateTransport(new WindowsBridgeDeviceIdentity(
            "windows-device",
            macIdentity.PublicKey,
            macIdentity.PrivateKey,
            new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey }));
        var controlMessages = new List<JsonElement>();
        var applicationMessages = new List<string>();
        var wireMessages = new List<string>();
        transport.BindLiveSendWireMessage(message =>
        {
            wireMessages.Add(message);
            return Task.CompletedTask;
        });

        var clientNonce = Enumerable.Repeat((byte)7, 32).ToArray();
        transport.HandleIncomingWireMessage(
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["kind"] = "clientHello",
                ["protocolVersion"] = 1,
                ["sessionId"] = "live-session",
                ["handshakeMode"] = "trusted_reconnect",
                ["phoneDeviceId"] = "phone-1",
                ["phoneIdentityPublicKey"] = phoneIdentity.PublicKey,
                ["phoneEphemeralPublicKey"] = phoneEphemeral.PublicKey,
                ["clientNonce"] = Convert.ToBase64String(clientNonce),
            }),
            message =>
            {
                controlMessages.Add(ToJsonElement(message));
                return Task.CompletedTask;
            },
            message =>
            {
                applicationMessages.Add(message);
                return Task.CompletedTask;
            });

        var serverHello = controlMessages.Single(message => message.GetProperty("kind").GetString() == "serverHello");
        var transcriptBytes = BuildTranscriptBytes(
            "live-session",
            1,
            "trusted_reconnect",
            serverHello.GetProperty("keyEpoch").GetInt32(),
            "windows-device",
            "phone-1",
            macIdentity.PublicKey,
            phoneIdentity.PublicKey,
            serverHello.GetProperty("macEphemeralPublicKey").GetString()!,
            phoneEphemeral.PublicKey,
            clientNonce,
            Convert.FromBase64String(serverHello.GetProperty("serverNonce").GetString()!),
            0);
        Assert.True(VerifyEd25519(
            macIdentity.PublicKey,
            transcriptBytes,
            serverHello.GetProperty("macSignature").GetString()!));

        var phoneAuthTranscript = Concat(transcriptBytes, EncodeLengthPrefixedUtf8("client-auth"));
        transport.HandleIncomingWireMessage(
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["kind"] = "clientAuth",
                ["sessionId"] = "live-session",
                ["phoneDeviceId"] = "phone-1",
                ["keyEpoch"] = serverHello.GetProperty("keyEpoch").GetInt32(),
                ["phoneSignature"] = SignEd25519(phoneIdentity.PrivateKey, phoneAuthTranscript),
            }),
            message =>
            {
                controlMessages.Add(ToJsonElement(message));
                return Task.CompletedTask;
            },
            message =>
            {
                applicationMessages.Add(message);
                return Task.CompletedTask;
            });
        Assert.Contains(controlMessages, message => message.GetProperty("kind").GetString() == "secureReady");

        var sharedSecret = DeriveSharedSecret(phoneEphemeral.PrivateParameter, serverHello.GetProperty("macEphemeralPublicKey").GetString()!);
        var salt = SHA256.HashData(transcriptBytes);
        var infoPrefix = $"remodex-e2ee-v1|live-session|windows-device|phone-1|{serverHello.GetProperty("keyEpoch").GetInt32()}";
        var phoneToMacKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, Encoding.UTF8.GetBytes($"{infoPrefix}|phoneToMac"));
        var macToPhoneKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, Encoding.UTF8.GetBytes($"{infoPrefix}|macToPhone"));

        transport.HandleIncomingWireMessage(
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["kind"] = "resumeState",
                ["sessionId"] = "live-session",
                ["keyEpoch"] = serverHello.GetProperty("keyEpoch").GetInt32(),
                ["lastAppliedBridgeOutboundSeq"] = 0,
            }),
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);

        transport.QueueOutboundApplicationMessage(
            """{"id":"1","result":{"ok":true}}""",
            message =>
            {
                wireMessages.Add(message);
                return Task.CompletedTask;
            });

        var outboundEnvelope = JsonDocument.Parse(Assert.Single(wireMessages)).RootElement;
        var outboundPayload = DecryptEnvelope(outboundEnvelope, macToPhoneKey);
        Assert.Equal(1, outboundPayload.GetProperty("bridgeOutboundSeq").GetInt32());
        Assert.Equal("""{"id":"1","result":{"ok":true}}""", outboundPayload.GetProperty("payloadText").GetString());

        var inboundEnvelope = EncryptEnvelope(
            new Dictionary<string, object?>
            {
                ["payloadText"] = """{"id":"2","method":"thread/list","params":{}}""",
            },
            phoneToMacKey,
            "iphone",
            0,
            "live-session",
            serverHello.GetProperty("keyEpoch").GetInt32());
        transport.HandleIncomingWireMessage(
            JsonSerializer.Serialize(inboundEnvelope),
            message =>
            {
                controlMessages.Add(ToJsonElement(message));
                return Task.CompletedTask;
            },
            message =>
            {
                applicationMessages.Add(message);
                return Task.CompletedTask;
            });

        Assert.Equal("""{"id":"2","method":"thread/list","params":{}}""", Assert.Single(applicationMessages));
    }

    private static NativeSecureTransport CreateTransport(
        WindowsBridgeDeviceIdentity? identity = null,
        bool allowNativePlaintextForTest = false)
    {
        return new NativeSecureTransport(
            "live-session",
            identity ?? new WindowsBridgeDeviceIdentity("windows-device", "mac-public", "mac-private"),
            new WindowsBridgePairingPayload(
                "live-session",
                "remodex://pair",
                DateTimeOffset.Parse("2026-06-14T12:00:00Z"),
                DateTimeOffset.Parse("2026-06-14T12:05:00Z"),
                "ABCDEFGHJK",
                new Dictionary<string, object?>
                {
                    ["v"] = 2,
                    ["expiresAt"] = 1781438700000,
                }),
            () => DateTimeOffset.Parse("2026-06-14T12:01:00Z"),
            allowNativePlaintextForTest: allowNativePlaintextForTest);
    }

    private static JsonElement ToJsonElement(object value)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return document.RootElement.Clone();
    }

    private static (string PrivateKey, string PublicKey) CreateEd25519KeyPair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var keyPair = generator.GenerateKeyPair();
        return (
            Convert.ToBase64String(((Ed25519PrivateKeyParameters)keyPair.Private).GetEncoded()),
            Convert.ToBase64String(((Ed25519PublicKeyParameters)keyPair.Public).GetEncoded()));
    }

    private static (X25519PrivateKeyParameters PrivateParameter, string PrivateKey, string PublicKey) CreateX25519KeyPair()
    {
        var generator = new X25519KeyPairGenerator();
        generator.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var keyPair = generator.GenerateKeyPair();
        return (
            (X25519PrivateKeyParameters)keyPair.Private,
            Convert.ToBase64String(((X25519PrivateKeyParameters)keyPair.Private).GetEncoded()),
            Convert.ToBase64String(((X25519PublicKeyParameters)keyPair.Public).GetEncoded()));
    }

    private static string SignEd25519(string privateKeyBase64, byte[] payload)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(Convert.FromBase64String(privateKeyBase64), 0));
        signer.BlockUpdate(payload, 0, payload.Length);
        return Convert.ToBase64String(signer.GenerateSignature());
    }

    private static bool VerifyEd25519(string publicKeyBase64, byte[] payload, string signatureBase64)
    {
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(Convert.FromBase64String(publicKeyBase64), 0));
        verifier.BlockUpdate(payload, 0, payload.Length);
        return verifier.VerifySignature(Convert.FromBase64String(signatureBase64));
    }

    private static byte[] DeriveSharedSecret(X25519PrivateKeyParameters privateKey, string peerPublicKeyBase64)
    {
        var agreement = new X25519Agreement();
        agreement.Init(privateKey);
        var sharedSecret = new byte[agreement.AgreementSize];
        agreement.CalculateAgreement(new X25519PublicKeyParameters(Convert.FromBase64String(peerPublicKeyBase64), 0), sharedSecret, 0);
        return sharedSecret;
    }

    private static IReadOnlyDictionary<string, object?> EncryptEnvelope(
        IReadOnlyDictionary<string, object?> payloadObject,
        byte[] key,
        string sender,
        long counter,
        string sessionId,
        int keyEpoch)
    {
        var plaintext = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObject));
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(NonceForDirection(sender, counter), plaintext, ciphertext, tag);
        return new Dictionary<string, object?>
        {
            ["kind"] = "encryptedEnvelope",
            ["v"] = 1,
            ["sessionId"] = sessionId,
            ["keyEpoch"] = keyEpoch,
            ["sender"] = sender,
            ["counter"] = counter,
            ["ciphertext"] = Convert.ToBase64String(ciphertext),
            ["tag"] = Convert.ToBase64String(tag),
        };
    }

    private static JsonElement DecryptEnvelope(JsonElement envelope, byte[] key)
    {
        var ciphertext = Convert.FromBase64String(envelope.GetProperty("ciphertext").GetString()!);
        var tag = Convert.FromBase64String(envelope.GetProperty("tag").GetString()!);
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, tag.Length);
        aes.Decrypt(
            NonceForDirection(envelope.GetProperty("sender").GetString()!, envelope.GetProperty("counter").GetInt64()),
            ciphertext,
            tag,
            plaintext);
        return JsonDocument.Parse(Encoding.UTF8.GetString(plaintext)).RootElement.Clone();
    }

    private static byte[] BuildTranscriptBytes(
        string sessionId,
        int protocolVersion,
        string handshakeMode,
        int keyEpoch,
        string macDeviceId,
        string phoneDeviceId,
        string macIdentityPublicKey,
        string phoneIdentityPublicKey,
        string macEphemeralPublicKey,
        string phoneEphemeralPublicKey,
        byte[] clientNonce,
        byte[] serverNonce,
        long expiresAtForTranscript)
    {
        return Concat(
            EncodeLengthPrefixedUtf8("remodex-e2ee-v1"),
            EncodeLengthPrefixedUtf8(sessionId),
            EncodeLengthPrefixedUtf8(protocolVersion.ToString()),
            EncodeLengthPrefixedUtf8(handshakeMode),
            EncodeLengthPrefixedUtf8(keyEpoch.ToString()),
            EncodeLengthPrefixedUtf8(macDeviceId),
            EncodeLengthPrefixedUtf8(phoneDeviceId),
            EncodeLengthPrefixedBuffer(Convert.FromBase64String(macIdentityPublicKey)),
            EncodeLengthPrefixedBuffer(Convert.FromBase64String(phoneIdentityPublicKey)),
            EncodeLengthPrefixedBuffer(Convert.FromBase64String(macEphemeralPublicKey)),
            EncodeLengthPrefixedBuffer(Convert.FromBase64String(phoneEphemeralPublicKey)),
            EncodeLengthPrefixedBuffer(clientNonce),
            EncodeLengthPrefixedBuffer(serverNonce),
            EncodeLengthPrefixedUtf8(expiresAtForTranscript.ToString()));
    }

    private static byte[] EncodeLengthPrefixedUtf8(string value)
    {
        return EncodeLengthPrefixedBuffer(Encoding.UTF8.GetBytes(value));
    }

    private static byte[] EncodeLengthPrefixedBuffer(byte[] buffer)
    {
        var result = new byte[buffer.Length + 4];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), (uint)buffer.Length);
        buffer.CopyTo(result.AsSpan(4));
        return result;
    }

    private static byte[] Concat(params byte[][] buffers)
    {
        var result = new byte[buffers.Sum(buffer => buffer.Length)];
        var offset = 0;
        foreach (var buffer in buffers)
        {
            buffer.CopyTo(result.AsSpan(offset));
            offset += buffer.Length;
        }

        return result;
    }

    private static byte[] NonceForDirection(string sender, long counter)
    {
        var nonce = new byte[12];
        nonce[0] = sender == "mac" ? (byte)1 : (byte)2;
        var value = counter;
        for (var index = 11; index >= 1; index -= 1)
        {
            nonce[index] = (byte)(value & 0xff);
            value >>= 8;
        }

        return nonce;
    }

    private sealed class EmptyRelayClientFactory : IRelayClientFactory
    {
        public IRelayClient CreateClient()
        {
            return new EmptyRelayClient();
        }
    }

    private sealed class EmptyRelayClient : IRelayClient
    {
        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<string?>(null);
        }

        public Task SendTextAsync(string message, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InMemoryStateStore : IBridgeRuntimeStateStore
    {
        public WindowsBridgeConfig? Config { get; private set; }
        public WindowsBridgeRuntimeStatus? RuntimeStatus { get; private set; }
        public WindowsBridgePairingPayload? PairingPayload { get; private set; }

        public WindowsBridgeConfig? LoadConfig() => Config;

        public void SaveConfig(WindowsBridgeConfig config) => Config = config;

        public WindowsBridgeRuntimeStatus? LoadRuntimeStatus() => RuntimeStatus;

        public void SaveRuntimeStatus(WindowsBridgeRuntimeStatus status) => RuntimeStatus = status;

        public WindowsBridgePairingPayload? LoadPairingPayload() => PairingPayload;

        public void SavePairingPayload(WindowsBridgePairingPayload payload) => PairingPayload = payload;

        public WindowsBridgeDeviceIdentity LoadOrCreateDeviceIdentity()
        {
            return new WindowsBridgeDeviceIdentity("windows-device", "mac-public", "mac-private");
        }

        public void SaveDeviceIdentity(WindowsBridgeDeviceIdentity identity) { }

        public IReadOnlyList<string> ReadLogTail() => [];

        public void AppendLog(string message) { }

        public void ClearTransientRuntimeState()
        {
            RuntimeStatus = null;
            PairingPayload = null;
        }

        public void RevokeTrust() => ClearTransientRuntimeState();
    }
}
