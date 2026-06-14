using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeVoiceService(HttpClient? httpClient = null)
{
    private const string OpenAiTranscriptionsUrl = "https://api.openai.com/v1/audio/transcriptions";
    private const string ChatGptTranscriptionsUrl = "https://chatgpt.com/backend-api/transcribe";
    private const string DefaultTranscriptionModel = "gpt-4o-mini-transcribe";
    private const int MaxAudioBytes = 10 * 1024 * 1024;
    private const int MaxDurationMs = 150_000;

    private readonly HttpClient _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

    public async Task<VoiceTranscriptionResult> TranscribeAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        var audio = ValidateAudio(parameters);
        var auth = await LoadAuthContextAsync(codexClient, cancellationToken);
        using var response = await SendTranscriptionRequestAsync(auth, audio, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new NativeVoiceException("auth_rejected", auth.IsChatGpt
                    ? "Your ChatGPT login has expired. Sign in again."
                    : "Your OpenAI API key was rejected. Update the API key on Windows, then try again.");
            }

            throw new NativeVoiceException("transcription_failed", await ReadProviderErrorAsync(response, cancellationToken));
        }

        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(payload);
            var text = ReadString(document.RootElement, "text") ?? ReadString(document.RootElement, "transcript");
            if (!string.IsNullOrWhiteSpace(text))
            {
                return new VoiceTranscriptionResult(text);
            }
        }
        catch (JsonException)
        {
        }

        throw new NativeVoiceException("transcription_invalid_response", "The transcription response did not include any text.");
    }

    private async Task<VoiceAuthContext> LoadAuthContextAsync(CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        var token = NormalizeBearerToken(Environment.GetEnvironmentVariable("OPENAI_API_KEY"));
        if (!string.IsNullOrWhiteSpace(token))
        {
            return new VoiceAuthContext(token, IsChatGpt: false, ResolveOpenAiTranscriptionsUrl());
        }

        var client = codexClient ?? throw new NativeVoiceException("bridge_not_ready", "Voice transcription is not available right now.");
        JsonElement authStatus;
        try
        {
            authStatus = await client.SendRequestAsync("getAuthStatus", new { includeToken = true, refreshToken = true }, cancellationToken);
        }
        catch (Exception ex) when (ex is CodexRequestException or TaskCanceledException)
        {
            throw new NativeVoiceException("auth_unavailable", "Could not read OpenAI auth from the Windows runtime.");
        }

        var authMethod = ReadString(authStatus, "authMethod");
        token = NormalizeBearerToken(ReadString(authStatus, "authToken"));
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new NativeVoiceException("not_authenticated", "Sign in with ChatGPT or configure an OpenAI API key before using voice transcription.");
        }

        var isChatGpt = IsChatGptAuthMethod(authMethod);
        return new VoiceAuthContext(token, isChatGpt, isChatGpt ? ResolveChatGptTranscriptionsUrl() : ResolveOpenAiTranscriptionsUrl());
    }

    private async Task<HttpResponseMessage> SendTranscriptionRequestAsync(VoiceAuthContext auth, byte[] audio, CancellationToken cancellationToken)
    {
        using var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(audio);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(fileContent, "file", "voice.wav");
        if (!auth.IsChatGpt)
        {
            content.Add(new StringContent(DefaultTranscriptionModel), "model");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, auth.TranscriptionUri)
        {
            Content = content,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        return await _httpClient.SendAsync(request, cancellationToken);
    }

    private static byte[] ValidateAudio(JsonElement parameters)
    {
        if (FirstString(parameters, "mimeType") != "audio/wav")
        {
            throw new NativeVoiceException("unsupported_mime_type", "Only WAV audio is supported for voice transcription.");
        }

        if (ReadPositiveInt(parameters, "sampleRateHz") != 24_000)
        {
            throw new NativeVoiceException("unsupported_sample_rate", "Voice transcription requires 24 kHz mono WAV audio.");
        }

        var durationMs = ReadPositiveInt(parameters, "durationMs");
        if (durationMs <= 0)
        {
            throw new NativeVoiceException("invalid_duration", "Voice messages must include a positive duration.");
        }

        if (durationMs > MaxDurationMs)
        {
            throw new NativeVoiceException("duration_too_long", "Voice messages are limited to 150 seconds.");
        }

        var base64 = FirstString(parameters, "audioBase64").Replace(" ", "", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(base64))
        {
            throw new NativeVoiceException("missing_audio", "The voice request did not include any audio.");
        }

        byte[] audio;
        try
        {
            audio = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new NativeVoiceException("invalid_audio", "The recorded audio could not be decoded.");
        }

        if (audio.Length == 0)
        {
            throw new NativeVoiceException("invalid_audio", "The recorded audio could not be decoded.");
        }

        if (audio.Length > MaxAudioBytes)
        {
            throw new NativeVoiceException("audio_too_large", "Voice messages are limited to 10 MB.");
        }

        var wavInfo = ReadWavInfo(audio);
        if (wavInfo is null)
        {
            throw new NativeVoiceException("invalid_audio", "The recorded audio is not a valid WAV file.");
        }

        if (wavInfo.AudioFormat != 1 ||
            wavInfo.ChannelCount != 1 ||
            wavInfo.SampleRateHz != 24_000 ||
            wavInfo.BitsPerSample != 16)
        {
            throw new NativeVoiceException("unsupported_sample_rate", "Voice transcription requires 24 kHz mono WAV audio.");
        }

        return audio;
    }

    private static NativeWavInfo? ReadWavInfo(byte[] buffer)
    {
        if (buffer.Length < 44 ||
            System.Text.Encoding.ASCII.GetString(buffer, 0, 4) != "RIFF" ||
            System.Text.Encoding.ASCII.GetString(buffer, 8, 4) != "WAVE")
        {
            return null;
        }

        var offset = 12;
        NativeWavInfo? info = null;
        var hasData = false;
        while (offset + 8 <= buffer.Length)
        {
            var chunkId = System.Text.Encoding.ASCII.GetString(buffer, offset, 4);
            var chunkSize = BitConverter.ToUInt32(buffer, offset + 4);
            var payloadStart = offset + 8;
            var payloadEnd = payloadStart + checked((int)chunkSize);
            if (payloadEnd > buffer.Length)
            {
                return null;
            }

            if (chunkId == "fmt ")
            {
                if (chunkSize < 16)
                {
                    return null;
                }

                info = new NativeWavInfo(
                    BitConverter.ToUInt16(buffer, payloadStart),
                    BitConverter.ToUInt16(buffer, payloadStart + 2),
                    BitConverter.ToUInt32(buffer, payloadStart + 4),
                    BitConverter.ToUInt16(buffer, payloadStart + 14));
            }
            else if (chunkId == "data")
            {
                hasData = chunkSize > 0;
            }

            offset = payloadEnd + ((int)chunkSize % 2);
        }

        return hasData ? info : null;
    }

    private static async Task<string> ReadProviderErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var fallback = $"Transcription failed with status {(int)response.StatusCode}.";
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return fallback;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return ReadString(document.RootElement.GetProperty("error"), "message") ??
                ReadString(document.RootElement, "message") ??
                fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static string FirstString(JsonElement parameters, params string[] names)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        foreach (var name in names)
        {
            if (parameters.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString()?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return "";
    }

    private static int ReadPositiveInt(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty(name, out var value))
        {
            return 0;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var result) => result,
            JsonValueKind.String when int.TryParse(value.GetString(), out var result) => result,
            _ => 0,
        };
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var child) &&
            child.ValueKind == JsonValueKind.String
            ? child.GetString()?.Trim()
            : null;
    }

    private static string NormalizeBearerToken(string? value)
    {
        var token = value?.Trim() ?? "";
        return token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? token["Bearer ".Length..].Trim() : token;
    }

    private static bool IsChatGptAuthMethod(string? authMethod)
    {
        return authMethod?.Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal)
            .Contains("chatgpt", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static Uri ResolveOpenAiTranscriptionsUrl()
    {
        return new Uri(Environment.GetEnvironmentVariable("REMODEX_OPENAI_TRANSCRIPTIONS_URL") ?? OpenAiTranscriptionsUrl);
    }

    private static Uri ResolveChatGptTranscriptionsUrl()
    {
        return new Uri(Environment.GetEnvironmentVariable("REMODEX_CHATGPT_TRANSCRIPTIONS_URL") ?? ChatGptTranscriptionsUrl);
    }
}

public sealed class NativeVoiceException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record VoiceTranscriptionResult(string Text);

internal sealed record VoiceAuthContext(string Token, bool IsChatGpt, Uri TranscriptionUri);

internal sealed record NativeWavInfo(ushort AudioFormat, ushort ChannelCount, uint SampleRateHz, ushort BitsPerSample);
