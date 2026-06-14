using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativePetService(Func<string?>? codexHomeProvider = null)
{
    private const int AtlasWidth = 1536;
    private const int AtlasHeight = 1872;
    private const long MaxSpritesheetBytes = 16 * 1024 * 1024;
    private readonly Func<string?> _codexHomeProvider = codexHomeProvider ?? (() => Environment.GetEnvironmentVariable("CODEX_HOME"));

    public async Task<PetListResult> ListAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var codexHome = CodexHome();
        var includeData = !Bool(parameters, "metadataOnly") && (!HasProperty(parameters, "includeData") || Bool(parameters, "includeData"));
        var avatars = new List<PetAvatar>();
        var errors = new List<PetPackageError>();
        foreach (var directory in PetDirectories(codexHome))
        {
            var discovered = await LoadPetDirectoryAsync(directory, includeData, cancellationToken);
            avatars.AddRange(discovered.Avatars);
            errors.AddRange(discovered.Errors);
        }

        var merged = avatars
            .GroupBy(static avatar => avatar.Id, StringComparer.Ordinal)
            .Select(static group => group.OrderByDescending(static avatar => avatar.Kind == "pet").First())
            .OrderBy(static avatar => avatar.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var petDirectory = Path.Combine(codexHome, "pets");
        return new PetListResult(petDirectory, petDirectory, merged, merged, errors);
    }

    public async Task<PetAvatar> ReadAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var folderName = PetFolderNameFromId(FirstString(parameters, "id", "folderName"));
        NativePetException? lastError = null;
        foreach (var directory in PetDirectories(CodexHome()))
        {
            try
            {
                var avatar = await LoadCustomAvatarAsync(directory, folderName, includeData: true, cancellationToken);
                if (avatar is not null)
                {
                    return avatar;
                }
            }
            catch (NativePetException ex)
            {
                lastError = ex;
            }
        }

        if (lastError is not null)
        {
            throw lastError;
        }

        throw new NativePetException("pet_not_found", "The selected Codex pet could not be found.");
    }

    private async Task<(IReadOnlyList<PetAvatar> Avatars, IReadOnlyList<PetPackageError> Errors)> LoadPetDirectoryAsync(PetDirectory directory, bool includeData, CancellationToken cancellationToken)
    {
        var avatars = new List<PetAvatar>();
        var errors = new List<PetPackageError>();
        if (!Directory.Exists(directory.Root))
        {
            return (avatars, errors);
        }

        foreach (var child in Directory.EnumerateDirectories(directory.Root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folderName = Path.GetFileName(child);
            try
            {
                var avatar = await LoadCustomAvatarAsync(directory, folderName, includeData, cancellationToken);
                if (avatar is not null)
                {
                    avatars.Add(avatar);
                }
            }
            catch (NativePetException ex)
            {
                errors.Add(new PetPackageError(folderName, directory.Kind, ex.Message, ex.ErrorCode));
            }
        }

        return (avatars, errors);
    }

    private static async Task<PetAvatar?> LoadCustomAvatarAsync(PetDirectory directory, string folderName, bool includeData, CancellationToken cancellationToken)
    {
        var root = Path.Combine(directory.Root, folderName);
        var manifestPath = Path.Combine(root, directory.ManifestName);
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        JsonElement manifest;
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, cancellationToken));
            manifest = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new NativePetException("pet_manifest_invalid", "The pet manifest is not valid JSON.");
        }
        catch
        {
            throw new NativePetException("pet_manifest_unreadable", "Could not read the pet manifest.");
        }

        var spritesheetPath = ResolveSpritesheetPath(root, ReadString(manifest, "spritesheetPath") ?? "spritesheet.webp");
        var image = await ReadValidatedSpritesheetAsync(spritesheetPath, includeData, cancellationToken);
        var displayName = FirstNonEmpty(ReadString(manifest, "displayName"), ReadString(manifest, "name"), DisplayFromSlug(folderName));
        var description = FirstNonEmpty(ReadString(manifest, "description"), "A custom Codex pet.");
        return new PetAvatar(
            $"custom:{folderName}",
            folderName,
            directory.Kind,
            displayName,
            description,
            spritesheetPath,
            image.MimeType,
            image.ByteLength,
            image.DataUrl);
    }

    private static async Task<PetImage> ReadValidatedSpritesheetAsync(string path, bool includeData, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var mimeType = extension switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            _ => throw new NativePetException("pet_spritesheet_type_invalid", "Pet spritesheets must be PNG or WebP files."),
        };

        if (!File.Exists(path))
        {
            throw new NativePetException("pet_spritesheet_missing", "The pet spritesheet file does not exist.");
        }

        var info = new FileInfo(path);
        if (info.Length > MaxSpritesheetBytes)
        {
            throw new NativePetException("pet_spritesheet_too_large", "Pet spritesheets must be 16 MB or smaller.");
        }

        var data = await File.ReadAllBytesAsync(path, cancellationToken);
        var dimensions = ImageDimensions(data, mimeType);
        if (dimensions is null || dimensions.Value.Width != AtlasWidth || dimensions.Value.Height != AtlasHeight)
        {
            throw new NativePetException("pet_spritesheet_dimensions_invalid", "Pet spritesheets must be exactly 1536x1872 pixels.");
        }

        var dataUrl = includeData ? $"data:{mimeType};base64,{Convert.ToBase64String(data)}" : null;
        return new PetImage(mimeType, info.Length, dataUrl);
    }

    private static (int Width, int Height)? ImageDimensions(byte[] data, string mimeType)
    {
        if (mimeType == "image/png")
        {
            if (data.Length < 24 ||
                data[0] != 0x89 ||
                data[1] != 0x50 ||
                data[2] != 0x4e ||
                data[3] != 0x47 ||
                data[4] != 0x0d ||
                data[5] != 0x0a ||
                data[6] != 0x1a ||
                data[7] != 0x0a)
            {
                return null;
            }

            return (ReadUInt32BE(data, 16), ReadUInt32BE(data, 20));
        }

        return WebPDimensions(data);
    }

    private static (int Width, int Height)? WebPDimensions(byte[] data)
    {
        if (data.Length < 30 ||
            System.Text.Encoding.ASCII.GetString(data, 0, 4) != "RIFF" ||
            System.Text.Encoding.ASCII.GetString(data, 8, 4) != "WEBP")
        {
            return null;
        }

        var offset = 12;
        while (offset + 8 <= data.Length)
        {
            var chunkType = System.Text.Encoding.ASCII.GetString(data, offset, 4);
            var chunkSize = BitConverter.ToUInt32(data, offset + 4);
            var payloadOffset = offset + 8;
            if (payloadOffset + chunkSize > data.Length)
            {
                return null;
            }

            if (chunkType == "VP8X" && chunkSize >= 10)
            {
                return (ReadUInt24LE(data, payloadOffset + 4) + 1, ReadUInt24LE(data, payloadOffset + 7) + 1);
            }

            offset = payloadOffset + (int)chunkSize + ((int)chunkSize % 2);
        }

        return null;
    }

    private static string ResolveSpritesheetPath(string root, string rawPath)
    {
        var trimmed = string.IsNullOrWhiteSpace(rawPath) ? "spritesheet.webp" : rawPath.Trim();
        if (Path.IsPathFullyQualified(trimmed))
        {
            throw new NativePetException("pet_spritesheet_path_invalid", "Pet spritesheet paths must be relative.");
        }

        var candidate = Path.GetFullPath(Path.Combine(root, trimmed));
        var relative = Path.GetRelativePath(root, candidate);
        if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            throw new NativePetException("pet_spritesheet_path_invalid", "Pet spritesheet paths cannot escape the pet folder.");
        }

        return candidate;
    }

    private static string PetFolderNameFromId(string rawId)
    {
        var folderName = rawId.StartsWith("custom:", StringComparison.Ordinal) ? rawId["custom:".Length..] : rawId;
        if (string.IsNullOrWhiteSpace(folderName) ||
            folderName is "." or ".." ||
            Path.IsPathFullyQualified(folderName) ||
            folderName.Contains('/') ||
            folderName.Contains('\\') ||
            folderName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new NativePetException("pet_id_invalid", "The selected pet id is invalid.");
        }

        return folderName;
    }

    private IReadOnlyList<PetDirectory> PetDirectories(string codexHome)
    {
        return
        [
            new PetDirectory(Path.Combine(codexHome, "pets"), "pet.json", "pet"),
            new PetDirectory(Path.Combine(codexHome, "avatars"), "avatar.json", "avatar"),
        ];
    }

    private string CodexHome()
    {
        var home = _codexHomeProvider();
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }

        return Path.GetFullPath(home);
    }

    private static string? ReadString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;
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

    private static bool Bool(JsonElement parameters, string name)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.True;
    }

    private static bool HasProperty(JsonElement parameters, string name)
    {
        return parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty(name, out _);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }

    private static string DisplayFromSlug(string slug)
    {
        var parts = slug.Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? slug : string.Join(" ", parts.Select(static part => char.ToUpperInvariant(part[0]) + part[1..]));
    }

    private static int ReadUInt32BE(byte[] data, int offset)
    {
        return (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];
    }

    private static int ReadUInt24LE(byte[] data, int offset)
    {
        return data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16);
    }
}

public sealed class NativePetException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record PetAvatar(
    string Id,
    string FolderName,
    string Kind,
    string DisplayName,
    string Description,
    string SpritesheetPath,
    string SpritesheetMimeType,
    long SpritesheetByteLength,
    string? SpritesheetDataUrl);

public sealed record PetPackageError(string FolderName, string Kind, string Message, string ErrorCode);

public sealed record PetListResult(
    string AvatarDirectory,
    string PetDirectory,
    IReadOnlyList<PetAvatar> Avatars,
    IReadOnlyList<PetAvatar> Pets,
    IReadOnlyList<PetPackageError> Errors);

internal sealed record PetDirectory(string Root, string ManifestName, string Kind);

internal sealed record PetImage(string MimeType, long ByteLength, string? DataUrl);
