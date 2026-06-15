using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeSecureTransport(
    string sessionId,
    WindowsBridgeDeviceIdentity identity,
    WindowsBridgePairingPayload pairing,
    Func<DateTimeOffset>? now = null,
    Action<WindowsBridgeDeviceIdentity>? saveIdentity = null,
    bool allowNativePlaintextForTest = false)
{
    public const int PairingQrVersion = 2;
    public const int SecureProtocolVersion = 1;
    private const string HandshakeTag = "remodex-e2ee-v1";
    private const string HandshakeModeQrBootstrap = "qr_bootstrap";
    private const string HandshakeModeTrustedReconnect = "trusted_reconnect";
    private const string SecureSenderMac = "mac";
    private const string SecureSenderIphone = "iphone";
    private const int MaxBridgeOutboundMessages = 500;
    private const int MaxBridgeOutboundBytes = 10 * 1024 * 1024;

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private WindowsBridgeDeviceIdentity _identity = identity;
    private PendingHandshake? _pendingHandshake;
    private ActiveSession? _activeSession;
    private Func<string, Task>? _liveSendWireMessage;
    private int _lastRelayedBridgeOutboundSeq;
    private int _nextKeyEpoch = 1;
    private int _nextBridgeOutboundSeq = 1;
    private int _outboundBufferBytes;
    private readonly List<OutboundBufferEntry> _outboundBuffer = [];

    public bool HandleIncomingWireMessage(
        string rawMessage,
        Func<object, Task> sendControlMessage,
        Func<string, Task> onApplicationMessage,
        CancellationToken cancellationToken = default)
    {
        using var document = TryParseJson(rawMessage);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var root = document.RootElement;
        var kind = ReadString(root, "kind");
        if (string.IsNullOrWhiteSpace(kind))
        {
            if (root.TryGetProperty("method", out _) || root.TryGetProperty("id", out _))
            {
                Send(sendControlMessage, SecureError(
                    "update_required",
                    "This bridge requires the latest Remodex iPhone app for secure pairing."),
                    cancellationToken);
                return true;
            }

            return false;
        }

        switch (kind)
        {
            case "clientHello":
                HandleClientHello(root, sendControlMessage, cancellationToken);
                return true;
            case "clientAuth":
                HandleClientAuth(root, sendControlMessage, cancellationToken);
                return true;
            case "resumeState":
                HandleResumeState(root);
                return true;
            case "encryptedEnvelope":
                return HandleEncryptedEnvelope(root, sendControlMessage, onApplicationMessage, cancellationToken);
            case "nativePlaintextForTest" when allowNativePlaintextForTest:
                var payloadText = ReadString(root, "payloadText");
                if (!string.IsNullOrWhiteSpace(payloadText))
                {
                    TryWait(onApplicationMessage(payloadText));
                }
                return true;
            case "nativePlaintextForTest":
                Send(sendControlMessage, SecureError(
                    "secure_channel_unavailable",
                    "The native plaintext test channel is not enabled."),
                    cancellationToken);
                return true;
            default:
                return false;
        }
    }

    public bool QueueOutboundApplicationMessage(
        string payloadText,
        Func<string, Task> sendWireMessage,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(payloadText))
        {
            return false;
        }

        var bufferEntry = new OutboundBufferEntry(
            _nextBridgeOutboundSeq,
            payloadText.Trim(),
            Encoding.UTF8.GetByteCount(payloadText.Trim()));
        _nextBridgeOutboundSeq += 1;
        _outboundBuffer.Add(bufferEntry);
        _outboundBufferBytes += bufferEntry.SizeBytes;
        TrimOutboundBuffer();

        var effectiveSendWireMessage = _activeSession?.SendWireMessage ?? sendWireMessage;
        if (_activeSession?.IsResumed == true)
        {
            SendBufferedEntry(bufferEntry, effectiveSendWireMessage, cancellationToken);
        }

        return true;
    }

    public bool QueueOutboundApplicationMessage(
        string payloadText,
        Func<object, Task> sendWireMessage,
        CancellationToken cancellationToken = default)
    {
        if (_activeSession?.IsResumed == true)
        {
            return QueueOutboundApplicationMessage(
                payloadText,
                message => sendWireMessage(JsonDocument.Parse(message).RootElement.Clone()),
                cancellationToken);
        }

        if (!allowNativePlaintextForTest || string.IsNullOrWhiteSpace(payloadText))
        {
            return false;
        }

        Send(sendWireMessage, new
        {
            kind = "nativePlaintextForTest",
            sessionId,
            payloadText = payloadText.Trim(),
        }, cancellationToken);
        return true;
    }

    public void BindLiveSendWireMessage(Func<string, Task> sendWireMessage)
    {
        _liveSendWireMessage = sendWireMessage;
        if (_activeSession is not null)
        {
            _activeSession.SendWireMessage = sendWireMessage;
            ReplayBufferedOutboundMessages(CancellationToken.None);
        }
    }

    public bool IsSecureChannelReady => _activeSession?.IsResumed == true;

    private void HandleClientHello(JsonElement message, Func<object, Task> sendControlMessage, CancellationToken cancellationToken)
    {
        var protocolVersion = ReadInt(message, "protocolVersion");
        var incomingSessionId = ReadString(message, "sessionId");
        var handshakeMode = ReadString(message, "handshakeMode");
        var phoneDeviceId = ReadString(message, "phoneDeviceId");
        var phoneIdentityPublicKey = ReadString(message, "phoneIdentityPublicKey");
        var phoneEphemeralPublicKey = ReadString(message, "phoneEphemeralPublicKey");
        var clientNonceBase64 = ReadString(message, "clientNonce");

        if (protocolVersion != SecureProtocolVersion || incomingSessionId != sessionId)
        {
            Send(sendControlMessage, SecureError(
                "update_required",
                "The bridge and iPhone are not using the same secure transport version."),
                cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(phoneDeviceId) ||
            string.IsNullOrWhiteSpace(phoneIdentityPublicKey) ||
            string.IsNullOrWhiteSpace(phoneEphemeralPublicKey) ||
            string.IsNullOrWhiteSpace(clientNonceBase64))
        {
            Send(sendControlMessage, SecureError(
                "invalid_client_hello",
                "The iPhone handshake is missing required secure fields."),
                cancellationToken);
            return;
        }

        if (handshakeMode is not HandshakeModeQrBootstrap and not HandshakeModeTrustedReconnect)
        {
            Send(sendControlMessage, SecureError(
                "invalid_handshake_mode",
                "The iPhone requested an unknown secure pairing mode."),
                cancellationToken);
            return;
        }

        if (handshakeMode == HandshakeModeQrBootstrap && _now() > pairing.ExpiresAt)
        {
            Send(sendControlMessage, SecureError(
                "pairing_expired",
                "The pairing QR code has expired. Generate a new QR code from the bridge."),
                cancellationToken);
            return;
        }

        var trustedPhones = _identity.TrustedPhones ?? new Dictionary<string, string>();
        trustedPhones.TryGetValue(phoneDeviceId, out var trustedPhonePublicKey);
        if (handshakeMode == HandshakeModeTrustedReconnect)
        {
            if (string.IsNullOrWhiteSpace(trustedPhonePublicKey))
            {
                Send(sendControlMessage, SecureError(
                    "phone_not_trusted",
                    "This iPhone is not trusted by the current bridge session. Scan a fresh QR code to pair again."),
                    cancellationToken);
                return;
            }

            if (trustedPhonePublicKey != phoneIdentityPublicKey)
            {
                Send(sendControlMessage, SecureError(
                    "phone_identity_changed",
                    "The trusted iPhone identity does not match this reconnect attempt."),
                    cancellationToken);
                return;
            }
        }

        var clientNonce = TryFromBase64(clientNonceBase64);
        var phoneEphemeralPublicKeyBytes = TryFromBase64(phoneEphemeralPublicKey);
        if (clientNonce is null || clientNonce.Length == 0)
        {
            Send(sendControlMessage, SecureError(
                "invalid_client_nonce",
                "The iPhone secure nonce could not be decoded."),
                cancellationToken);
            return;
        }

        if (phoneEphemeralPublicKeyBytes is null || phoneEphemeralPublicKeyBytes.Length != 32)
        {
            Send(sendControlMessage, SecureError(
                "invalid_client_hello",
                "The iPhone handshake included an invalid ephemeral public key."),
                cancellationToken);
            return;
        }

        var ephemeral = GenerateX25519KeyPair();
        var serverNonce = RandomNumberGenerator.GetBytes(32);
        var keyEpoch = _nextKeyEpoch;
        var expiresAtForTranscript = handshakeMode == HandshakeModeQrBootstrap
            ? pairing.ExpiresAt.ToUnixTimeMilliseconds()
            : 0;
        var macEphemeralPublicKey = Convert.ToBase64String(ephemeral.PublicKey.GetEncoded());
        var transcriptBytes = BuildTranscriptBytes(
            sessionId,
            protocolVersion,
            handshakeMode,
            keyEpoch,
            _identity.DeviceId,
            phoneDeviceId,
            _identity.IdentityPublicKey,
            phoneIdentityPublicKey,
            macEphemeralPublicKey,
            phoneEphemeralPublicKey,
            clientNonce,
            serverNonce,
            expiresAtForTranscript);
        var macSignature = SignTranscript(
            _identity.IdentityPrivateKey,
            _identity.IdentityPublicKey,
            transcriptBytes);

        _pendingHandshake = new PendingHandshake(
            sessionId,
            handshakeMode,
            phoneDeviceId,
            phoneIdentityPublicKey,
            phoneEphemeralPublicKey,
            ephemeral.PrivateKey,
            macEphemeralPublicKey,
            transcriptBytes,
            keyEpoch,
            expiresAtForTranscript);
        _activeSession = null;

        Send(sendControlMessage, new
        {
            kind = "serverHello",
            protocolVersion = SecureProtocolVersion,
            sessionId,
            handshakeMode,
            macDeviceId = _identity.DeviceId,
            macIdentityPublicKey = _identity.IdentityPublicKey,
            macEphemeralPublicKey,
            serverNonce = Convert.ToBase64String(serverNonce),
            keyEpoch,
            expiresAtForTranscript,
            macSignature,
            clientNonce = clientNonceBase64,
            displayName = Environment.MachineName,
        }, cancellationToken);
    }

    private void HandleClientAuth(JsonElement message, Func<object, Task> sendControlMessage, CancellationToken cancellationToken)
    {
        if (_pendingHandshake is null)
        {
            Send(sendControlMessage, SecureError(
                "unexpected_client_auth",
                "The bridge did not have a pending secure handshake to finalize."),
                cancellationToken);
            return;
        }

        var incomingSessionId = ReadString(message, "sessionId");
        var phoneDeviceId = ReadString(message, "phoneDeviceId");
        var keyEpoch = ReadInt(message, "keyEpoch");
        var phoneSignature = ReadString(message, "phoneSignature");
        if (incomingSessionId != _pendingHandshake.SessionId ||
            phoneDeviceId != _pendingHandshake.PhoneDeviceId ||
            keyEpoch != _pendingHandshake.KeyEpoch ||
            string.IsNullOrWhiteSpace(phoneSignature))
        {
            _pendingHandshake = null;
            Send(sendControlMessage, SecureError(
                "invalid_client_auth",
                "The secure client authentication payload was invalid."),
                cancellationToken);
            return;
        }

        var clientAuthTranscript = Concat(
            _pendingHandshake.TranscriptBytes,
            EncodeLengthPrefixedUtf8("client-auth"));
        if (!VerifyTranscript(_pendingHandshake.PhoneIdentityPublicKey, clientAuthTranscript, phoneSignature))
        {
            _pendingHandshake = null;
            Send(sendControlMessage, SecureError(
                "invalid_phone_signature",
                "The iPhone secure signature could not be verified."),
                cancellationToken);
            return;
        }

        var sharedSecret = DeriveSharedSecret(
            _pendingHandshake.MacEphemeralPrivateKey,
            _pendingHandshake.PhoneEphemeralPublicKey);
        var salt = SHA256.HashData(_pendingHandshake.TranscriptBytes);
        var infoPrefix = string.Join(
            "|",
            HandshakeTag,
            _pendingHandshake.SessionId,
            _identity.DeviceId,
            _pendingHandshake.PhoneDeviceId,
            _pendingHandshake.KeyEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _activeSession = new ActiveSession(
            _pendingHandshake.SessionId,
            _pendingHandshake.KeyEpoch,
            _pendingHandshake.PhoneDeviceId,
            _pendingHandshake.PhoneIdentityPublicKey,
            HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, Encoding.UTF8.GetBytes($"{infoPrefix}|phoneToMac")),
            HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, Encoding.UTF8.GetBytes($"{infoPrefix}|macToPhone")),
            _liveSendWireMessage,
            _nextBridgeOutboundSeq);
        _nextKeyEpoch = _pendingHandshake.KeyEpoch + 1;

        var trustedPhones = new Dictionary<string, string>(_identity.TrustedPhones ?? new Dictionary<string, string>())
        {
            [_pendingHandshake.PhoneDeviceId] = _pendingHandshake.PhoneIdentityPublicKey,
        };
        _identity = _identity with { TrustedPhones = trustedPhones };
        saveIdentity?.Invoke(_identity);

        if (_pendingHandshake.HandshakeMode == HandshakeModeQrBootstrap)
        {
            ResetOutboundReplayState();
            _activeSession.FirstOutboundSeq = _nextBridgeOutboundSeq;
        }

        _pendingHandshake = null;
        Send(sendControlMessage, new
        {
            kind = "secureReady",
            sessionId,
            keyEpoch = _activeSession.KeyEpoch,
            macDeviceId = _identity.DeviceId,
        }, cancellationToken);
    }

    private void HandleResumeState(JsonElement message)
    {
        if (_activeSession is null)
        {
            return;
        }

        var incomingSessionId = ReadString(message, "sessionId");
        var keyEpoch = ReadInt(message, "keyEpoch");
        if (incomingSessionId != sessionId || keyEpoch != _activeSession.KeyEpoch)
        {
            return;
        }

        var lastAppliedBridgeOutboundSeq = ReadInt(message, "lastAppliedBridgeOutboundSeq");
        _lastRelayedBridgeOutboundSeq = lastAppliedBridgeOutboundSeq;
        var missingEntries = ReplayableOutboundEntries(
            lastAppliedBridgeOutboundSeq,
            includeCurrentSessionEntries: true);
        _activeSession.IsResumed = true;
        foreach (var entry in missingEntries)
        {
            if (!SendBufferedEntry(entry, _activeSession.SendWireMessage, CancellationToken.None))
            {
                break;
            }
        }
    }

    private bool HandleEncryptedEnvelope(
        JsonElement message,
        Func<object, Task> sendControlMessage,
        Func<string, Task> onApplicationMessage,
        CancellationToken cancellationToken)
    {
        if (_activeSession is null)
        {
            Send(sendControlMessage, SecureError(
                "secure_channel_unavailable",
                "The secure channel is not ready yet on the bridge."),
                cancellationToken);
            return true;
        }

        var incomingSessionId = ReadString(message, "sessionId");
        var keyEpoch = ReadInt(message, "keyEpoch");
        var sender = ReadString(message, "sender");
        var counter = ReadLong(message, "counter");
        if (incomingSessionId != sessionId ||
            keyEpoch != _activeSession.KeyEpoch ||
            sender != SecureSenderIphone ||
            counter is null ||
            counter <= _activeSession.LastInboundCounter)
        {
            Send(sendControlMessage, SecureError(
                "invalid_envelope",
                "The bridge rejected an invalid or replayed secure envelope."),
                cancellationToken);
            return true;
        }

        var plaintextBuffer = DecryptEnvelopeBuffer(message, _activeSession.PhoneToMacKey, SecureSenderIphone, counter.Value);
        if (plaintextBuffer is null)
        {
            Send(sendControlMessage, SecureError(
                "decrypt_failed",
                "The bridge could not decrypt the iPhone secure payload."),
                cancellationToken);
            return true;
        }

        _activeSession.LastInboundCounter = counter.Value;
        using var payloadDocument = TryParseJson(Encoding.UTF8.GetString(plaintextBuffer));
        var payloadText = payloadDocument is not null &&
            payloadDocument.RootElement.ValueKind == JsonValueKind.Object
            ? ReadString(payloadDocument.RootElement, "payloadText")
            : "";
        if (string.IsNullOrWhiteSpace(payloadText))
        {
            Send(sendControlMessage, SecureError(
                "invalid_payload",
                "The secure payload did not contain a usable application message."),
                cancellationToken);
            return true;
        }

        TryWait(onApplicationMessage(payloadText));
        return true;
    }

    private void TrimOutboundBuffer()
    {
        var removeCount = 0;
        var removedBytes = 0;
        while ((_outboundBuffer.Count - removeCount) > MaxBridgeOutboundMessages ||
               (_outboundBufferBytes - removedBytes) > MaxBridgeOutboundBytes)
        {
            var entry = _outboundBuffer[removeCount];
            removedBytes += entry.SizeBytes;
            removeCount += 1;
        }

        if (removeCount <= 0)
        {
            return;
        }

        _outboundBuffer.RemoveRange(0, removeCount);
        _outboundBufferBytes = Math.Max(0, _outboundBufferBytes - removedBytes);
    }

    private void ResetOutboundReplayState()
    {
        _outboundBuffer.Clear();
        _outboundBufferBytes = 0;
        _lastRelayedBridgeOutboundSeq = 0;
        _nextBridgeOutboundSeq = 1;
    }

    private bool SendBufferedEntry(
        OutboundBufferEntry entry,
        Func<string, Task>? sendWireMessage,
        CancellationToken cancellationToken)
    {
        if (_activeSession?.IsResumed != true || sendWireMessage is null)
        {
            return false;
        }

        var envelope = EncryptEnvelopePayload(
            new Dictionary<string, object?>
            {
                ["bridgeOutboundSeq"] = entry.BridgeOutboundSeq,
                ["payloadText"] = entry.PayloadText,
            },
            _activeSession.MacToPhoneKey,
            SecureSenderMac,
            _activeSession.NextOutboundCounter,
            sessionId,
            _activeSession.KeyEpoch);
        _activeSession.NextOutboundCounter += 1;
        return TryWait(sendWireMessage(JsonSerializer.Serialize(envelope)));
    }

    private IReadOnlyList<OutboundBufferEntry> ReplayableOutboundEntries(
        int lastAppliedBridgeOutboundSeq,
        bool includeCurrentSessionEntries = false)
    {
        return _outboundBuffer
            .Where(entry =>
                entry.BridgeOutboundSeq > lastAppliedBridgeOutboundSeq ||
                (includeCurrentSessionEntries &&
                 _activeSession is not null &&
                 entry.BridgeOutboundSeq >= _activeSession.FirstOutboundSeq))
            .ToArray();
    }

    private void ReplayBufferedOutboundMessages(CancellationToken cancellationToken)
    {
        if (_activeSession?.IsResumed != true || _activeSession.SendWireMessage is null)
        {
            return;
        }

        foreach (var entry in ReplayableOutboundEntries(_lastRelayedBridgeOutboundSeq))
        {
            if (!SendBufferedEntry(entry, _activeSession.SendWireMessage, cancellationToken))
            {
                break;
            }
        }
    }

    private static IReadOnlyDictionary<string, object?> EncryptEnvelopePayload(
        IReadOnlyDictionary<string, object?> payloadObject,
        byte[] key,
        string sender,
        long counter,
        string sessionId,
        int keyEpoch)
    {
        var nonce = NonceForDirection(sender, counter);
        var plaintext = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObject));
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);
        return new Dictionary<string, object?>
        {
            ["kind"] = "encryptedEnvelope",
            ["v"] = SecureProtocolVersion,
            ["sessionId"] = sessionId,
            ["keyEpoch"] = keyEpoch,
            ["sender"] = sender,
            ["counter"] = counter,
            ["ciphertext"] = Convert.ToBase64String(ciphertext),
            ["tag"] = Convert.ToBase64String(tag),
        };
    }

    private static byte[]? DecryptEnvelopeBuffer(JsonElement envelope, byte[] key, string sender, long counter)
    {
        try
        {
            var ciphertext = TryFromBase64(ReadString(envelope, "ciphertext"));
            var tag = TryFromBase64(ReadString(envelope, "tag"));
            if (ciphertext is null || tag is null)
            {
                return null;
            }

            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(key, tag.Length);
            aes.Decrypt(NonceForDirection(sender, counter), ciphertext, tag, plaintext);
            return plaintext;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] NonceForDirection(string sender, long counter)
    {
        var nonce = new byte[12];
        nonce[0] = sender == SecureSenderMac ? (byte)1 : (byte)2;
        var value = counter;
        for (var index = 11; index >= 1; index -= 1)
        {
            nonce[index] = (byte)(value & 0xff);
            value >>= 8;
        }

        return nonce;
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
            EncodeLengthPrefixedUtf8(HandshakeTag),
            EncodeLengthPrefixedUtf8(sessionId),
            EncodeLengthPrefixedUtf8(protocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            EncodeLengthPrefixedUtf8(handshakeMode),
            EncodeLengthPrefixedUtf8(keyEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            EncodeLengthPrefixedUtf8(macDeviceId),
            EncodeLengthPrefixedUtf8(phoneDeviceId),
            EncodeLengthPrefixedBuffer(TryFromBase64(macIdentityPublicKey) ?? []),
            EncodeLengthPrefixedBuffer(TryFromBase64(phoneIdentityPublicKey) ?? []),
            EncodeLengthPrefixedBuffer(TryFromBase64(macEphemeralPublicKey) ?? []),
            EncodeLengthPrefixedBuffer(TryFromBase64(phoneEphemeralPublicKey) ?? []),
            EncodeLengthPrefixedBuffer(clientNonce),
            EncodeLengthPrefixedBuffer(serverNonce),
            EncodeLengthPrefixedUtf8(expiresAtForTranscript.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static byte[] EncodeLengthPrefixedUtf8(string value)
    {
        return EncodeLengthPrefixedBuffer(Encoding.UTF8.GetBytes(value));
    }

    private static byte[] EncodeLengthPrefixedBuffer(byte[] buffer)
    {
        var result = new byte[4 + buffer.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), (uint)buffer.Length);
        buffer.CopyTo(result.AsSpan(4));
        return result;
    }

    private static byte[] SignTranscript(string privateKeyBase64, string publicKeyBase64, byte[] transcriptBytes)
    {
        var privateKey = new Ed25519PrivateKeyParameters(Convert.FromBase64String(privateKeyBase64), 0);
        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, privateKey);
        signer.BlockUpdate(transcriptBytes, 0, transcriptBytes.Length);
        return Convert.FromBase64String(Convert.ToBase64String(signer.GenerateSignature()));
    }

    private static bool VerifyTranscript(string publicKeyBase64, byte[] transcriptBytes, string signatureBase64)
    {
        try
        {
            var publicKey = new Ed25519PublicKeyParameters(Convert.FromBase64String(publicKeyBase64), 0);
            var verifier = new Ed25519Signer();
            verifier.Init(forSigning: false, publicKey);
            verifier.BlockUpdate(transcriptBytes, 0, transcriptBytes.Length);
            return verifier.VerifySignature(Convert.FromBase64String(signatureBase64));
        }
        catch
        {
            return false;
        }
    }

    private static string SignTranscript(string privateKeyBase64, string publicKeyBase64, ReadOnlySpan<byte> transcriptBytes)
    {
        var signature = SignTranscript(privateKeyBase64, publicKeyBase64, transcriptBytes.ToArray());
        return Convert.ToBase64String(signature);
    }

    private static byte[] DeriveSharedSecret(X25519PrivateKeyParameters privateKey, string peerPublicKeyBase64)
    {
        var peerPublicKey = new X25519PublicKeyParameters(Convert.FromBase64String(peerPublicKeyBase64), 0);
        var agreement = new X25519Agreement();
        agreement.Init(privateKey);
        var sharedSecret = new byte[agreement.AgreementSize];
        agreement.CalculateAgreement(peerPublicKey, sharedSecret, 0);
        return sharedSecret;
    }

    private static (X25519PrivateKeyParameters PrivateKey, X25519PublicKeyParameters PublicKey) GenerateX25519KeyPair()
    {
        var generator = new X25519KeyPairGenerator();
        generator.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var keyPair = generator.GenerateKeyPair();
        return ((X25519PrivateKeyParameters)keyPair.Private, (X25519PublicKeyParameters)keyPair.Public);
    }

    private static byte[] Concat(params byte[][] buffers)
    {
        var totalLength = buffers.Sum(static buffer => buffer.Length);
        var result = new byte[totalLength];
        var offset = 0;
        foreach (var buffer in buffers)
        {
            buffer.CopyTo(result.AsSpan(offset));
            offset += buffer.Length;
        }

        return result;
    }

    private static object SecureError(string code, string message)
    {
        return new
        {
            kind = "secureError",
            code,
            message,
        };
    }

    private static bool Send(Func<object, Task> sendControlMessage, object message, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return TryWait(sendControlMessage(message));
    }

    private static bool TryWait(Task task)
    {
        try
        {
            task.GetAwaiter().GetResult();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static JsonDocument? TryParseJson(string value)
    {
        try
        {
            return JsonDocument.Parse(value);
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? TryFromBase64(string value)
    {
        try
        {
            return Convert.FromBase64String(value);
        }
        catch
        {
            return null;
        }
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";
    }

    private static int ReadInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return 0;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var number) => number,
            _ => 0,
        };
    }

    private static long? ReadLong(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), out var number) => number,
            _ => null,
        };
    }

    private sealed record PendingHandshake(
        string SessionId,
        string HandshakeMode,
        string PhoneDeviceId,
        string PhoneIdentityPublicKey,
        string PhoneEphemeralPublicKey,
        X25519PrivateKeyParameters MacEphemeralPrivateKey,
        string MacEphemeralPublicKey,
        byte[] TranscriptBytes,
        int KeyEpoch,
        long ExpiresAtForTranscript);

    private sealed record ActiveSession(
        string SessionId,
        int KeyEpoch,
        string PhoneDeviceId,
        string PhoneIdentityPublicKey,
        byte[] PhoneToMacKey,
        byte[] MacToPhoneKey,
        Func<string, Task>? SendWireMessage,
        int FirstOutboundSeq)
    {
        public long LastInboundCounter { get; set; } = -1;

        public long NextOutboundCounter { get; set; }

        public bool IsResumed { get; set; }

        public int FirstOutboundSeq { get; set; } = FirstOutboundSeq;

        public Func<string, Task>? SendWireMessage { get; set; } = SendWireMessage;
    }

    private sealed record OutboundBufferEntry(int BridgeOutboundSeq, string PayloadText, int SizeBytes);
}
