using System.Text.Json;
using System.Text.RegularExpressions;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeProjectService(Func<string>? homeProvider = null, Func<string?>? codexHomeProvider = null)
{
    private const int DefaultDirectoryLimit = 200;
    private const int DefaultDirectorySearchLimit = 80;
    private const int DefaultDirectorySearchMaxDepth = 8;
    private const int DefaultDirectorySearchMaxVisited = 5000;
    private const int RootlessChatDedupLimit = 50;
    private static readonly Regex IsoDateRegex = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled);
    private readonly Func<string> _homeProvider = homeProvider ?? (() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    private readonly Func<string?> _codexHomeProvider = codexHomeProvider ?? (() => Environment.GetEnvironmentVariable("CODEX_HOME"));

    public async Task<ProjectQuickLocationsResult> QuickLocationsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var home = HomeDirectory();
        var candidates = new[]
        {
            new ProjectLocation("home", "Home", home),
            new ProjectLocation("developer", "Developer", Path.Combine(home, "Developer")),
            new ProjectLocation("documents", "Documents", Path.Combine(home, "Documents")),
            new ProjectLocation("desktop", "Desktop", Path.Combine(home, "Desktop")),
        };

        var locations = new List<ProjectLocation>();
        foreach (var candidate in candidates)
        {
            var validated = await ValidateDirectoryCoreAsync(candidate.Path, cancellationToken);
            if (validated.Exists && validated.IsDirectory && validated.IsAllowed)
            {
                locations.Add(candidate with { Path = validated.Path });
            }
        }

        return new ProjectQuickLocationsResult(locations);
    }

    public Task<ProjectlessRootsResult> ProjectlessRootsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var home = HomeDirectory();
        var codexHome = _codexHomeProvider();
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            codexHome = Path.Combine(home, ".codex");
        }

        codexHome = NormalizePath(codexHome);
        var documentedThreadsRoot = NormalizePath(Path.Combine(codexHome, "threads"));
        var desktopDocumentsRoot = NormalizePath(Path.Combine(home, "Documents", "Codex"));
        var roots = new[] { documentedThreadsRoot, desktopDocumentsRoot }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Task.FromResult(new ProjectlessRootsResult(codexHome, roots, documentedThreadsRoot, desktopDocumentsRoot));
    }

    public async Task<ProjectDirectoryListingResult> ListDirectoryAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var requestedPath = FirstString(parameters, "path");
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            requestedPath = HomeDirectory();
        }

        var directory = await RequireUsableDirectoryAsync(requestedPath, cancellationToken);
        var includeHidden = Bool(parameters, "includeHidden");
        var entries = await ReadDirectoryEntriesAsync(directory.Path, includeHidden, NormalizeLimit(parameters, "limit", DefaultDirectoryLimit), cancellationToken);
        return new ProjectDirectoryListingResult(directory.Path, ParentPathWithinAllowedRoots(directory.Path), entries);
    }

    public async Task<ProjectDirectorySearchResult> SearchDirectoriesAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var requestedPath = FirstString(parameters, "path");
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            requestedPath = HomeDirectory();
        }

        var query = FirstString(parameters, "query");
        var directory = await RequireUsableDirectoryAsync(requestedPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(query))
        {
            return new ProjectDirectorySearchResult(directory.Path, []);
        }

        var entries = await SearchDirectoryEntriesAsync(
            directory.Path,
            query,
            Bool(parameters, "includeHidden"),
            NormalizeLimit(parameters, "limit", DefaultDirectorySearchLimit),
            NormalizeLimit(parameters, "maxDepth", DefaultDirectorySearchMaxDepth),
            NormalizeLimit(parameters, "maxVisited", DefaultDirectorySearchMaxVisited),
            cancellationToken);
        return new ProjectDirectorySearchResult(directory.Path, entries);
    }

    public async Task<ProjectDirectoryValidationResult> ValidatePathAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var path = FirstString(parameters, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new NativeProjectException("missing_path", "A folder path is required.");
        }

        return await ValidateDirectoryCoreAsync(path, cancellationToken);
    }

    public async Task<ProjectDirectoryCreatedResult> CreateDirectoryAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var parentPath = FirstString(parameters, "parentPath", "parent", "path");
        var rawName = FirstString(parameters, "name", "folderName", "directoryName");
        if (string.IsNullOrWhiteSpace(parentPath))
        {
            throw new NativeProjectException("missing_parent_path", "A parent folder path is required.");
        }

        if (string.IsNullOrWhiteSpace(rawName))
        {
            throw new NativeProjectException("missing_directory_name", "A new folder name is required.");
        }

        var parent = await RequireUsableDirectoryAsync(parentPath, cancellationToken);
        var name = NormalizeNewDirectoryName(rawName);
        var targetPath = NormalizePath(Path.Combine(parent.Path, name));
        AssertPathAllowed(targetPath);
        if (Directory.Exists(targetPath) || File.Exists(targetPath))
        {
            throw new NativeProjectException("directory_exists", "A folder with that name already exists.");
        }

        try
        {
            Directory.CreateDirectory(targetPath);
        }
        catch (Exception ex)
        {
            throw new NativeProjectException("create_failed", ex.Message);
        }

        var created = await RequireUsableDirectoryAsync(targetPath, cancellationToken);
        return new ProjectDirectoryCreatedResult(created.Path, parent.Path, Path.GetFileName(created.Path));
    }

    public async Task<ProjectRootlessChatRootResult> CreateRootlessChatRootAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var documentsRoot = Path.Combine(HomeDirectory(), "Documents");
        var desktopDocumentsRoot = Path.Combine(documentsRoot, "Codex");
        var dateFolder = FirstString(parameters, "dateFolder");
        if (string.IsNullOrWhiteSpace(dateFolder))
        {
            dateFolder = DateTime.Now.ToString("yyyy-MM-dd");
        }

        if (!IsoDateRegex.IsMatch(dateFolder))
        {
            throw new NativeProjectException("invalid_date_folder", "The chat date folder must be in YYYY-MM-DD format.");
        }

        var slug = RootlessChatSlugFromPromptHint(FirstString(parameters, "promptHint"));
        var dateRootPath = Path.Combine(desktopDocumentsRoot, dateFolder);
        try
        {
            Directory.CreateDirectory(dateRootPath);
        }
        catch (Exception ex)
        {
            throw new NativeProjectException("create_failed", ex.Message);
        }

        var targetPath = ReserveUniqueRootlessChatPath(dateRootPath, slug);
        Directory.CreateDirectory(targetPath);
        var resolvedPath = NormalizePath(targetPath);
        return await Task.FromResult(new ProjectRootlessChatRootResult(
            resolvedPath,
            NormalizePath(dateRootPath),
            Path.GetFileName(resolvedPath),
            slug,
            dateFolder,
            NormalizePath(desktopDocumentsRoot)));
    }

    private async Task<IReadOnlyList<ProjectDirectoryEntry>> ReadDirectoryEntriesAsync(string directoryPath, bool includeHidden, int limit, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Directory.EnumerateFileSystemEntries(directoryPath)
                .Select(path => DirectoryEntryForPath(path, includeHidden))
                .Where(static entry => entry is not null)
                .Cast<ProjectDirectoryEntry>()
                .OrderBy(static entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .ToArray();
        }, cancellationToken);
    }

    private async Task<IReadOnlyList<ProjectDirectoryEntry>> SearchDirectoryEntriesAsync(
        string rootPath,
        string query,
        bool includeHidden,
        int limit,
        int maxDepth,
        int maxVisited,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            var tokens = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var queue = new Queue<(string Path, int Depth)>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootPath };
            var matches = new List<ProjectDirectoryEntry>();
            queue.Enqueue((rootPath, 0));
            var visitedCount = 0;

            while (queue.Count > 0 && matches.Count < limit && visitedCount < maxVisited)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (current, depth) = queue.Dequeue();
                visitedCount++;
                IEnumerable<string> children;
                try
                {
                    children = Directory.EnumerateFileSystemEntries(current).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                }
                catch
                {
                    continue;
                }

                foreach (var child in children)
                {
                    var entry = DirectoryEntryForPath(child, includeHidden);
                    if (entry is null)
                    {
                        continue;
                    }

                    if (tokens.All(token => entry.Name.Contains(token, StringComparison.OrdinalIgnoreCase)))
                    {
                        matches.Add(entry);
                        if (matches.Count >= limit)
                        {
                            break;
                        }
                    }

                    if (!entry.IsSymlink && depth < maxDepth && visited.Add(entry.Path))
                    {
                        queue.Enqueue((entry.Path, depth + 1));
                    }
                }
            }

            return matches.ToArray();
        }, cancellationToken);
    }

    private ProjectDirectoryEntry? DirectoryEntryForPath(string candidatePath, bool includeHidden)
    {
        var name = Path.GetFileName(candidatePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name) || (!includeHidden && IsHiddenDirectoryName(name)))
        {
            return null;
        }

        try
        {
            var attributes = File.GetAttributes(candidatePath);
            var isSymlink = attributes.HasFlag(FileAttributes.ReparsePoint);
            if (!attributes.HasFlag(FileAttributes.Directory))
            {
                return null;
            }

            var realPath = NormalizePath(candidatePath);
            if (!IsPathAllowed(realPath))
            {
                return null;
            }

            return new ProjectDirectoryEntry(name, realPath, isSymlink);
        }
        catch
        {
            return null;
        }
    }

    private async Task<ProjectDirectoryValidationResult> RequireUsableDirectoryAsync(string candidatePath, CancellationToken cancellationToken)
    {
        var validation = await ValidateDirectoryCoreAsync(candidatePath, cancellationToken);
        if (!validation.IsAllowed)
        {
            throw new NativeProjectException("path_not_allowed", "That folder is outside the allowed local project locations.");
        }

        if (!validation.Exists)
        {
            throw new NativeProjectException("missing_directory", "That folder does not exist on Windows.");
        }

        if (!validation.IsDirectory)
        {
            throw new NativeProjectException("not_directory", "That path is not a folder.");
        }

        return validation;
    }

    private Task<ProjectDirectoryValidationResult> ValidateDirectoryCoreAsync(string candidatePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = NormalizeCandidatePath(candidatePath);
        var allowed = IsPathAllowed(normalized);
        if (!allowed)
        {
            return Task.FromResult(new ProjectDirectoryValidationResult(normalized, false, false, false));
        }

        var exists = Directory.Exists(normalized) || File.Exists(normalized);
        var isDirectory = Directory.Exists(normalized);
        var path = exists ? NormalizePath(normalized) : normalized;
        return Task.FromResult(new ProjectDirectoryValidationResult(path, exists, isDirectory, allowed));
    }

    private string? ParentPathWithinAllowedRoots(string candidatePath)
    {
        var parent = Directory.GetParent(candidatePath)?.FullName;
        return !string.IsNullOrWhiteSpace(parent) && IsPathAllowed(parent) ? NormalizePath(parent) : null;
    }

    private void AssertPathAllowed(string candidatePath)
    {
        if (!IsPathAllowed(candidatePath))
        {
            throw new NativeProjectException("path_not_allowed", "That folder is outside the allowed local project locations.");
        }
    }

    private bool IsPathAllowed(string candidatePath)
    {
        var normalized = NormalizePath(candidatePath);
        var home = HomeDirectory();
        return SamePathOrDescendant(normalized, home);
    }

    private static bool SamePathOrDescendant(string candidatePath, string rootPath)
    {
        var relative = Path.GetRelativePath(rootPath, candidatePath);
        return relative == "." || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }

    private string NormalizeCandidatePath(string candidatePath)
    {
        var raw = candidatePath.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new NativeProjectException("missing_path", "A folder path is required.");
        }

        if (raw == "~")
        {
            return HomeDirectory();
        }

        if (raw.StartsWith("~/", StringComparison.Ordinal) || raw.StartsWith(@"~\", StringComparison.Ordinal))
        {
            return NormalizePath(Path.Combine(HomeDirectory(), raw[2..]));
        }

        if (!Path.IsPathFullyQualified(raw))
        {
            throw new NativeProjectException("invalid_path", "Use an absolute folder path.");
        }

        return NormalizePath(raw);
    }

    private static string NormalizeNewDirectoryName(string rawName)
    {
        var name = rawName.Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\') || name.Length > 120)
        {
            throw new NativeProjectException("invalid_directory_name", "Use a valid folder name.");
        }

        return name;
    }

    private static string RootlessChatSlugFromPromptHint(string rawPromptHint)
    {
        var normalized = Regex.Replace(rawPromptHint.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "new-chat";
        }

        var slug = string.Join("-", normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(6));
        if (slug.Length > 60)
        {
            slug = slug[..60].TrimEnd('-');
        }

        return string.IsNullOrWhiteSpace(slug) ? "new-chat" : slug;
    }

    private static string ReserveUniqueRootlessChatPath(string parentDirectory, string slugBase)
    {
        for (var attempt = 0; attempt < RootlessChatDedupLimit; attempt++)
        {
            var slug = attempt == 0 ? slugBase : $"{slugBase}-{attempt + 1}";
            var candidate = Path.Combine(parentDirectory, slug);
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(parentDirectory, $"{slugBase}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
    }

    private static bool IsHiddenDirectoryName(string name)
    {
        return name.StartsWith(".", StringComparison.Ordinal) || string.Equals(name, "Library", StringComparison.OrdinalIgnoreCase);
    }

    private static int NormalizeLimit(JsonElement parameters, string name, int fallback)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty(name, out var value))
        {
            return fallback;
        }

        var parsed = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var number) => number,
            _ => fallback,
        };
        return parsed <= 0 ? fallback : Math.Min(parsed, fallback);
    }

    private static bool Bool(JsonElement parameters, string name)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.True;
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

    private string HomeDirectory()
    {
        return NormalizePath(_homeProvider());
    }

    private static string NormalizePath(string path)
    {
        return Path.GetFullPath(path.Trim());
    }
}

public sealed class NativeProjectException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record ProjectLocation(string Id, string Label, string Path);

public sealed record ProjectQuickLocationsResult(IReadOnlyList<ProjectLocation> Locations);

public sealed record ProjectlessRootsResult(
    string CodexHome,
    IReadOnlyList<string> Roots,
    string DocumentedThreadsRoot,
    string DesktopDocumentsRoot);

public sealed record ProjectDirectoryEntry(string Name, string Path, bool IsSymlink);

public sealed record ProjectDirectoryListingResult(string Path, string? ParentPath, IReadOnlyList<ProjectDirectoryEntry> Entries);

public sealed record ProjectDirectorySearchResult(string Path, IReadOnlyList<ProjectDirectoryEntry> Entries);

public sealed record ProjectDirectoryValidationResult(string Path, bool Exists, bool IsDirectory, bool IsAllowed);

public sealed record ProjectDirectoryCreatedResult(string Path, string ParentPath, string Name);

public sealed record ProjectRootlessChatRootResult(
    string Path,
    string ParentPath,
    string Name,
    string Slug,
    string DateFolder,
    string Root);
