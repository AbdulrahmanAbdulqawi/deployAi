using System.IO.Compression;
using System.Text;
using DeployAI.Core.Exceptions;

namespace DeployAI.Infrastructure.Uploads;

public static class UploadErrorCodes
{
    public const string NotConfigured = "uploads_not_configured";
    public const string NotReachable = "uploads_not_reachable";
    public const string NotFound = "upload_not_found";
    public const string InvalidArchive = "upload_invalid_archive";
    public const string TooLarge = "upload_too_large";
    public const string Empty = "upload_empty";
    public const string LimitReached = "upload_limit_reached";
    public const string ChangeConflict = "upload_change_conflict";
    public const string NotSupported = "upload_not_supported";
}

public static class UploadLimits
{
    public const long MaxArchiveBytes = 100L * 1024 * 1024;
    public const long MaxUnpackedBytes = 300L * 1024 * 1024;
    public const long MaxFileBytes = 50L * 1024 * 1024;
    public const int MaxFiles = 20_000;

    /// <summary>Entries before anything is left out: a zipped node_modules is an honest mistake, a million entries is not.</summary>
    public const int MaxArchiveEntries = 300_000;

    public const int MaxUploadsPerUser = 50;
}

/// <summary>One file an upload keeps. <paramref name="Read"/> unpacks it, enforcing the size limits.</summary>
public sealed record ArchiveFile(string Path, bool MarkedExecutable, Func<byte[]> Read);

/// <summary>Reads an uploaded zip: what to keep, under which path, and what was left out and why.</summary>
/// <remarks>
/// The archive is untrusted. Paths are refused rather than cleaned up, nothing is unpacked to disk under
/// a name the archive chose, and sizes are counted from the bytes that come out, because the sizes a zip
/// declares are whatever its author wrote.
/// </remarks>
public sealed class UploadArchive : IDisposable
{
    /// <summary>Folders that are never source: installed packages, caches and history, all rebuilt on the server.</summary>
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".next", ".nuxt", ".svelte-kit", ".angular", ".turbo", ".parcel-cache",
        "__pycache__", ".venv", "venv", ".pytest_cache", ".gradle", ".vs", ".idea", "__MACOSX",
    };

    private static readonly HashSet<string> SkippedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store", "Thumbs.db", "desktop.ini",
    };

    private static readonly string[] ExampleSuffixes = [".example", ".sample", ".template", ".dist", ".defaults"];

    private static readonly string[] DotnetProjects = [".csproj", ".fsproj", ".vbproj"];

    private readonly ZipArchive _zip;
    private long _unpacked;

    private UploadArchive(ZipArchive zip) => _zip = zip;

    public IReadOnlyList<ArchiveFile> Files { get; private set; } = [];

    /// <summary>
    /// Files holding secrets (<c>.env</c> and its variants), left out: they would otherwise be stored with
    /// the code and baked into the image. Told to the user, who sets the values in Settings.
    /// </summary>
    public IReadOnlyList<string> SecretFiles { get; private set; } = [];

    /// <summary>How many files were left out as installed packages, build output or ignored by the project.</summary>
    public int SkippedCount { get; private set; }

    public static UploadArchive Open(Stream stream)
    {
        ZipArchive? zip = null;
        try
        {
            zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > UploadLimits.MaxArchiveEntries)
            {
                throw new DeployAIException(UploadErrorCodes.TooLarge, "This zip has too many files. Zip only your project's own folder.");
            }

            var archive = new UploadArchive(zip);
            archive.Select();
            return archive;
        }
        catch (InvalidDataException)
        {
            zip?.Dispose();
            throw Invalid("We couldn't open that file as a zip. Zip your project's folder and try again.");
        }
        catch
        {
            zip?.Dispose();
            throw;
        }
    }

    public void Dispose() => _zip.Dispose();

    /// <summary>A <c>.env</c> file with real values, as opposed to the example a project documents itself with.</summary>
    internal static bool IsSecretFile(string path)
    {
        var name = NameOf(path);
        return (name.Equals(".env", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
            && !ExampleSuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string FolderOf(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : string.Empty;

    private void Select()
    {
        var candidates = new List<(string Path, ZipArchiveEntry Entry)>();
        var skipped = 0;
        foreach (var entry in _zip.Entries)
        {
            // Zips made by older Windows tools separate folders with a backslash.
            var path = entry.FullName.Replace('\\', '/');
            if (path.EndsWith('/'))
            {
                continue;
            }

            if (path.StartsWith("./", StringComparison.Ordinal))
            {
                path = path[2..];
            }

            // A symbolic link in a zip is a file whose text is a path, possibly outside the project.
            var isLink = ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;
            if (isLink || path.Split('/').SkipLast(1).Any(SkippedFolders.Contains) || SkippedFiles.Contains(NameOf(path)))
            {
                skipped++;
                continue;
            }

            EnsureSafe(path);
            candidates.Add((path, entry));
        }

        // Zipping a folder, and picking one in the browser, both put everything inside that folder.
        var top = candidates.Count > 0 && candidates[0].Path.Contains('/') ? candidates[0].Path.Split('/')[0] + "/" : null;
        if (top is not null && candidates.All(c => c.Path.StartsWith(top, StringComparison.Ordinal)))
        {
            candidates = candidates.Select(c => (c.Path[top.Length..], c.Entry)).ToList();
        }

        var ignore = new GitIgnoreRules();
        foreach (var (path, entry) in candidates.Where(c => NameOf(c.Path) == ".gitignore").OrderBy(c => c.Path.Count(ch => ch == '/')))
        {
            ignore.Add(FolderOf(path), Encoding.UTF8.GetString(Read(entry, countTowardsTotal: false)));
        }

        var dotnetFolders = candidates
            .Where(c => DotnetProjects.Any(p => c.Path.EndsWith(p, StringComparison.OrdinalIgnoreCase)))
            .Select(c => FolderOf(c.Path))
            .ToHashSet(StringComparer.Ordinal);

        var files = new List<ArchiveFile>();
        var secrets = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, entry) in candidates)
        {
            if (IsSecretFile(path))
            {
                secrets.Add(path);
                continue;
            }

            if (ignore.IsIgnored(path) || IsDotnetBuildOutput(path, dotnetFolders))
            {
                skipped++;
                continue;
            }

            if (!seen.Add(path))
            {
                throw Invalid($"This zip contains \"{path}\" twice.");
            }

            files.Add(new ArchiveFile(path, ((entry.ExternalAttributes >> 16) & 0x49) != 0, () => Read(entry, countTowardsTotal: true)));
        }

        foreach (var path in seen)
        {
            for (var folder = FolderOf(path); folder.Length > 0; folder = FolderOf(folder))
            {
                if (seen.Contains(folder))
                {
                    throw Invalid($"This zip has both a file and a folder named \"{folder}\".");
                }
            }
        }

        if (files.Count == 0)
        {
            throw new DeployAIException(UploadErrorCodes.Empty, "We found no project files in that upload. Choose the folder that holds your app's code.");
        }

        if (files.Count > UploadLimits.MaxFiles)
        {
            throw new DeployAIException(
                UploadErrorCodes.TooLarge,
                $"This project has {files.Count:N0} files; DeployAt takes up to {UploadLimits.MaxFiles:N0}. Choose only the folder that holds your app's code.");
        }

        Files = files;
        SecretFiles = secrets;
        SkippedCount = skipped;
    }

    /// <summary><c>bin</c> and <c>obj</c> are build output beside a .NET project and source elsewhere: Rails keeps its commands in <c>bin</c>.</summary>
    private static bool IsDotnetBuildOutput(string path, IReadOnlySet<string> dotnetFolders)
    {
        for (var folder = FolderOf(path); folder.Length > 0; folder = FolderOf(folder))
        {
            if (NameOf(folder).ToLowerInvariant() is "bin" or "obj" && dotnetFolders.Contains(FolderOf(folder)))
            {
                return true;
            }
        }

        return false;
    }

    private static void EnsureSafe(string path)
    {
        var segments = path.Split('/');
        if (path.Length > 1000
            || path.Any(char.IsControl)
            || segments.Any(s => s.Length == 0 || s is "." or ".." || s.Equals(".git", StringComparison.OrdinalIgnoreCase))
            || (path.Length > 1 && path[1] == ':'))
        {
            throw Invalid("This zip contains a file path DeployAt can't accept. Zip your project's folder again and try once more.");
        }
    }

    private byte[] Read(ZipArchiveEntry entry, bool countTowardsTotal)
    {
        try
        {
            using var source = entry.Open();
            using var content = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = source.Read(buffer)) > 0)
            {
                content.Write(buffer, 0, read);
                if (content.Length > UploadLimits.MaxFileBytes)
                {
                    throw new DeployAIException(
                        UploadErrorCodes.TooLarge,
                        $"\"{entry.FullName}\" is larger than {UploadLimits.MaxFileBytes / 1024 / 1024} MB. Remove it from the project and upload again.");
                }

                if (countTowardsTotal && (_unpacked += read) > UploadLimits.MaxUnpackedBytes)
                {
                    throw new DeployAIException(
                        UploadErrorCodes.TooLarge,
                        $"This project is larger than {UploadLimits.MaxUnpackedBytes / 1024 / 1024} MB unpacked. Remove large files it doesn't need and upload again.");
                }
            }

            return content.ToArray();
        }
        catch (InvalidDataException)
        {
            throw Invalid("This zip is damaged. Zip your project's folder again and try once more.");
        }
    }

    private static DeployAIException Invalid(string message) => new(UploadErrorCodes.InvalidArchive, message);
}
