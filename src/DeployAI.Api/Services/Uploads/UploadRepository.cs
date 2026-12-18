using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Security;
using DeployAI.Core.Uploads;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using DeployAI.Infrastructure.Uploads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Uploads;

/// <summary>What an upload did, for the user to read.</summary>
/// <param name="Changed">False when the files were exactly the ones already there: nothing was stored.</param>
/// <param name="SecretFiles">Files with secrets that were left out; their values belong in Settings.</param>
/// <param name="SkippedCount">Files left out as installed packages, build output or ignored by the project.</param>
/// <param name="ReplacedChanges">Files DeployAt had changed and this upload changed too: the upload won.</param>
public sealed record UploadOutcome(
    Guid Id,
    string Name,
    string RepositoryFullName,
    string DefaultBranch,
    string CommitSha,
    bool Changed,
    int FileCount,
    IReadOnlyList<string> SecretFiles,
    int SkippedCount,
    IReadOnlyList<string> ReplacedChanges);

/// <summary>A set of changes DeployAt proposed on a branch of its own.</summary>
public sealed record UploadChangeSet(int Number, string Title, string Head, string Base, bool Open);

/// <summary>
/// Uploaded projects as repositories: versions are commits, branches are names for them, and DeployAt's
/// own file changes are commits beside the user's.
/// </summary>
/// <remarks>
/// Every read and write checks the owner when a request is being served: an id in a URL is not proof of
/// ownership. A background job has no user; it only ever reaches an upload through a project's own row.
/// <para>
/// Opens its own database scope per operation, so a commit made in the middle of a deploy never saves, or
/// trips over, whatever else that deploy is tracking.
/// </para>
/// </remarks>
public sealed class UploadRepository
{
    private const int MaxWriteAttempts = 5;

    private readonly IServiceScopeFactory _scopes;
    private readonly IUploadBlobStore _store;
    private readonly IEncryptionService _encryption;
    private readonly IHttpContextAccessor _http;
    private readonly AppOptions _app;

    /// <summary>Versions never change once written, so they are cached by commit; sized in files.</summary>
    private readonly MemoryCache _versions = new(new MemoryCacheOptions { SizeLimit = 200_000 });

    public UploadRepository(
        IServiceScopeFactory scopes,
        IUploadBlobStore store,
        IEncryptionService encryption,
        IHttpContextAccessor http,
        IOptions<AppOptions> app)
    {
        _scopes = scopes;
        _store = store;
        _encryption = encryption;
        _http = http;
        _app = app.Value;
    }

    public bool IsConfigured => _store.IsConfigured;

    // ---- the user's uploads ------------------------------------------------------------------

    public async Task<UploadOutcome> CreateAsync(Guid userId, string? name, Stream zip, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        if (await db.SourceUploads.CountAsync(u => u.UserId == userId, cancellationToken) >= UploadLimits.MaxUploadsPerUser)
        {
            throw new DeployAIException(
                UploadErrorCodes.LimitReached,
                $"You already have {UploadLimits.MaxUploadsPerUser} uploaded projects. Delete an app you no longer need, then upload again.");
        }

        using var archive = UploadArchive.Open(zip);
        var now = DateTimeOffset.UtcNow;
        var upload = new SourceUpload
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = CleanName(name),
            FetchSecretEncrypted = _encryption.Encrypt(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()),
            CreatedAt = now,
            UpdatedAt = now,
        };

        await using var writer = new VersionWriter(_store, upload.Id, parent: null);
        var files = await ReadFilesAsync(writer, archive, cancellationToken);
        var version = await writer.SaveAsync(files, $"Upload {upload.Name}", files.ToDictionary(f => f.Path, f => f.Sha), cancellationToken);
        upload.BranchesJson = JsonSerializer.Serialize(new Dictionary<string, string> { [upload.DefaultBranch] = version.Commit });

        db.SourceUploads.Add(upload);
        await db.SaveChangesAsync(cancellationToken);
        return Outcome(upload, version, changed: true, archive, []);
    }

    /// <summary>
    /// Replaces the project's files with a new upload, keeping what DeployAt added. A file both sides
    /// changed is the user's: what they uploaded is what they expect to see running.
    /// </summary>
    public async Task<UploadOutcome> AddVersionAsync(Guid userId, Guid uploadId, Stream zip, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        if (await FindAsync(uploadId, cancellationToken) is not { } owned || owned.UserId != userId)
        {
            throw NotFound();
        }

        using var archive = UploadArchive.Open(zip);
        IReadOnlyList<string> replaced = [];
        var (upload, version, changed) = await WriteAsync(uploadId, owned.DefaultBranch, async (tip, writer) =>
        {
            var incoming = await ReadFilesAsync(writer, archive, cancellationToken);
            var lastUploaded = await LastUploadedAsync(uploadId, tip, cancellationToken);
            (var merged, replaced) = Merge(lastUploaded, tip.Files, incoming);
            return new PendingVersion(merged, $"Upload {owned.Name}", incoming.ToDictionary(f => f.Path, f => f.Sha));
        }, cancellationToken) ?? throw NotFound();

        return Outcome(upload, version, changed, archive, replaced);
    }

    /// <summary>The address Coolify clones the upload from. Its secret is the credential, so it is never logged or shown.</summary>
    public async Task<string> GetFetchUrlAsync(Guid uploadId, CancellationToken cancellationToken)
    {
        var upload = await FindAsync(uploadId, cancellationToken) ?? throw NotFound();
        if (!Uri.TryCreate(_app.ApiUrl, UriKind.Absolute, out var api) || api.IsLoopback)
        {
            // Coolify refuses a local address too, with a validation error that explains nothing.
            throw new DeployAIException(
                UploadErrorCodes.NotReachable,
                "Your server can't fetch uploaded files from this copy of DeployAt, because it has no public address (App__ApiUrl).");
        }

        return UploadFetchAddress.For(_app.ApiUrl, _encryption.Decrypt(upload.FetchSecretEncrypted), upload.Id);
    }

    /// <summary>The upload a fetch address names, or null when the id or its secret is wrong.</summary>
    public async Task<SourceUpload?> FindByFetchSecretAsync(Guid uploadId, string secret, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var upload = await scope.ServiceProvider.GetRequiredService<DeployAIDbContext>().SourceUploads
            .AsNoTracking().FirstOrDefaultAsync(u => u.Id == uploadId, cancellationToken);
        return upload is not null && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(_encryption.Decrypt(upload.FetchSecretEncrypted)), Encoding.UTF8.GetBytes(secret))
            ? upload
            : null;
    }

    // ---- reading -----------------------------------------------------------------------------

    /// <summary>The upload, or null when it does not exist or is not the current user's.</summary>
    public async Task<SourceUpload?> FindAsync(Guid uploadId, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var upload = await scope.ServiceProvider.GetRequiredService<DeployAIDbContext>().SourceUploads
            .AsNoTracking().FirstOrDefaultAsync(u => u.Id == uploadId, cancellationToken);
        return upload is not null && MayAccess(upload) ? upload : null;
    }

    public static Dictionary<string, string> Branches(SourceUpload upload) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(upload.BranchesJson) ?? [];

    public static List<UploadChangeSet> Changes(SourceUpload upload) =>
        JsonSerializer.Deserialize<List<UploadChangeSet>>(upload.ChangesJson) ?? [];

    /// <summary>The version a branch name or commit names; the default branch when <paramref name="gitRef"/> is empty.</summary>
    public async Task<UploadVersion?> ResolveAsync(Guid uploadId, string? gitRef, CancellationToken cancellationToken)
    {
        if (await FindAsync(uploadId, cancellationToken) is not { } upload)
        {
            return null;
        }

        var name = string.IsNullOrWhiteSpace(gitRef) || gitRef == "HEAD" ? upload.DefaultBranch : gitRef.Trim();
        const string heads = "refs/heads/";
        if (name.StartsWith(heads, StringComparison.Ordinal))
        {
            name = name[heads.Length..];
        }

        var branches = Branches(upload);
        if (branches.TryGetValue(name, out var tip))
        {
            return await LoadVersionAsync(uploadId, tip, cancellationToken);
        }

        // Only a commit some branch still reaches: the index of any other may be half written.
        if (name.Length == 40 && name.All(char.IsAsciiHexDigit))
        {
            foreach (var head in branches.Values.Distinct())
            {
                await foreach (var version in HistoryAsync(uploadId, head, cancellationToken))
                {
                    if (string.Equals(version.Commit, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return version;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>A commit and everything before it, newest first.</summary>
    public async IAsyncEnumerable<UploadVersion> HistoryAsync(
        Guid uploadId, string commit, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var next = commit; next is not null;)
        {
            var version = await LoadVersionAsync(uploadId, next, cancellationToken);
            yield return version;
            next = version.Parent;
        }
    }

    public async Task<byte[]> ReadBlobAsync(Guid uploadId, UploadVersion version, string sha, CancellationToken cancellationToken)
    {
        var item = version.Objects.First(o => o.Sha == sha);
        using var entry = new MemoryStream();
        await CopyObjectsAsync(uploadId, item.Pack, item.Offset, item.Length, entry, cancellationToken);
        return GitObjects.ReadPackEntry(entry.ToArray());
    }

    public async Task CopyObjectsAsync(Guid uploadId, string pack, long offset, long length, Stream output, CancellationToken cancellationToken)
    {
        await using var source = await _store.OpenAsync(UploadVersion.ObjectsKey(uploadId, pack), offset, length, cancellationToken);
        await source.CopyToAsync(output, cancellationToken);
    }

    // ---- DeployAt's own changes ----------------------------------------------------------------

    /// <summary>One commit on <paramref name="branch"/>; its sha, the branch's own when nothing changed, or null when there is no such branch.</summary>
    public async Task<string?> CommitAsync(
        Guid uploadId,
        string branch,
        string message,
        IReadOnlyList<(string Path, string Content)> files,
        IReadOnlyList<string> deletions,
        CancellationToken cancellationToken)
    {
        var written = await WriteAsync(uploadId, branch, async (tip, writer) =>
        {
            var result = tip.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            foreach (var deletion in deletions)
            {
                result.Remove(Normalize(deletion));
            }

            foreach (var (path, content) in files)
            {
                var normalized = Normalize(path);
                var file = await writer.AddFileAsync(
                    normalized, Encoding.UTF8.GetBytes(content), result.GetValueOrDefault(normalized)?.Executable ?? false, cancellationToken);
                result[normalized] = file;
            }

            return new PendingVersion(result.Values.ToList(), message, Uploaded: null);
        }, cancellationToken);
        return written?.Version.Commit;
    }

    /// <summary>False when the branch already exists or the commit does not.</summary>
    public async Task<bool> CreateBranchAsync(Guid uploadId, string branch, string commit, CancellationToken cancellationToken)
    {
        if (await ResolveAsync(uploadId, commit, cancellationToken) is not { } version)
        {
            return false;
        }

        return await UpdateAsync(uploadId, upload =>
        {
            var branches = Branches(upload);
            if (!branches.TryAdd(branch, version.Commit))
            {
                return false;
            }

            upload.BranchesJson = JsonSerializer.Serialize(branches);
            return true;
        }, cancellationToken);
    }

    public async Task<UploadChangeSet?> ProposeAsync(Guid uploadId, string title, string head, string @base, CancellationToken cancellationToken)
    {
        UploadChangeSet? proposed = null;
        await UpdateAsync(uploadId, upload =>
        {
            var branches = Branches(upload);
            if (!branches.ContainsKey(head) || !branches.ContainsKey(@base))
            {
                return false;
            }

            var changes = Changes(upload);
            proposed = new UploadChangeSet(changes.Count + 1, title, head, @base, Open: true);
            upload.ChangesJson = JsonSerializer.Serialize(changes.Append(proposed));
            return true;
        }, cancellationToken);
        return proposed;
    }

    /// <summary>
    /// Applies what a proposed change set did since it branched off. False when there is no such open set,
    /// or when its base changed one of the same files since: applying it would undo that change.
    /// </summary>
    public async Task<bool> MergeAsync(Guid uploadId, int number, string message, CancellationToken cancellationToken)
    {
        if (await FindAsync(uploadId, cancellationToken) is not { } upload
            || Changes(upload).FirstOrDefault(c => c.Number == number && c.Open) is not { } change
            || await ResolveAsync(uploadId, change.Head, cancellationToken) is not { } head)
        {
            return false;
        }

        var conflict = false;
        var merged = await WriteAsync(uploadId, change.Base, async (tip, writer) =>
        {
            var onBase = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var version in HistoryAsync(uploadId, tip.Commit, cancellationToken))
            {
                onBase.Add(version.Commit);
            }

            UploadVersion? fork = null;
            await foreach (var version in HistoryAsync(uploadId, head.Commit, cancellationToken))
            {
                if (onBase.Contains(version.Commit))
                {
                    fork = version;
                    break;
                }
            }

            var before = (fork?.Files ?? []).ToDictionary(f => f.Path, StringComparer.Ordinal);
            var after = head.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            var result = tip.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            conflict = false;
            foreach (var path in before.Keys.Union(after.Keys))
            {
                var (was, wanted, now) = (before.GetValueOrDefault(path), after.GetValueOrDefault(path), result.GetValueOrDefault(path));
                if (was?.Sha == wanted?.Sha || now?.Sha == wanted?.Sha)
                {
                    continue;
                }

                conflict |= now?.Sha != was?.Sha;
                if (wanted is null)
                {
                    result.Remove(path);
                }
                else
                {
                    result[path] = wanted;
                    writer.Reuse(head, wanted.Sha);
                }
            }

            return new PendingVersion(conflict ? tip.Files : result.Values.ToList(), message, Uploaded: null);
        }, cancellationToken);

        return merged is not null && !conflict && await UpdateAsync(uploadId, row =>
        {
            row.ChangesJson = JsonSerializer.Serialize(Changes(row).Select(c => c.Number == number ? c with { Open = false } : c));
            return true;
        }, cancellationToken);
    }

    /// <summary>
    /// The app's own page, where an uploaded project's proposed changes are shown and accepted: the place
    /// a pull request's page is for a GitHub repository. Empty until the app exists.
    /// </summary>
    public async Task<string> GetChangesUrlAsync(Guid uploadId, CancellationToken cancellationToken)
    {
        var repository = UploadRepositoryName.For(uploadId);
        using var scope = _scopes.CreateScope();
        var projectId = await scope.ServiceProvider.GetRequiredService<DeployAIDbContext>().Projects
            .Where(p => p.GitHubRepoFullName == repository).Select(p => (Guid?)p.Id).FirstOrDefaultAsync(cancellationToken);
        return projectId is { } id ? $"{_app.FrontendUrl.TrimEnd('/')}/projects/{id}/overview" : string.Empty;
    }

    // ---- deleting ------------------------------------------------------------------------------

    /// <summary>
    /// Deletes uploads no project uses and nobody touched for <paramref name="grace"/>: a wizard left
    /// half way, or an app that has been deleted. Files go first, so a failure leaves the row to retry.
    /// </summary>
    public async Task<int> DeleteUnusedAsync(TimeSpan grace, CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            return 0;
        }

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var before = DateTimeOffset.UtcNow - grace;
        var prefix = UploadRepositoryName.Owner + "/";
        var used = (await db.Projects.Where(p => p.GitHubRepoFullName.StartsWith(prefix)).Select(p => p.GitHubRepoFullName).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var deleted = 0;
        foreach (var upload in await db.SourceUploads.Where(u => u.UpdatedAt < before).ToListAsync(cancellationToken))
        {
            if (used.Contains(UploadRepositoryName.For(upload.Id)))
            {
                continue;
            }

            await _store.DeletePrefixAsync(UploadVersion.Prefix(upload.Id), cancellationToken);
            db.SourceUploads.Remove(upload);
            await db.SaveChangesAsync(cancellationToken);
            deleted++;
        }

        return deleted;
    }

    // ---- internals -----------------------------------------------------------------------------

    /// <summary>
    /// Three-way merge of a new upload over what DeployAt did since the last one: a file the user did not
    /// touch keeps DeployAt's version, a file DeployAt added stays, and the user's own edits always win.
    /// </summary>
    internal static (IReadOnlyList<UploadFile> Files, IReadOnlyList<string> Replaced) Merge(
        IReadOnlyDictionary<string, string> lastUploaded, IReadOnlyList<UploadFile> current, IReadOnlyList<UploadFile> incoming)
    {
        var now = current.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var result = new Dictionary<string, UploadFile>(StringComparer.Ordinal);
        var replaced = new List<string>();
        foreach (var file in incoming)
        {
            var last = lastUploaded.GetValueOrDefault(file.Path);
            var existing = now.GetValueOrDefault(file.Path);
            if (last == file.Sha)
            {
                // Not edited since the last upload, so whatever DeployAt made of it stands, deletion included.
                if (existing is not null)
                {
                    result[file.Path] = existing;
                }

                continue;
            }

            if (existing is not null && existing.Sha != last && existing.Sha != file.Sha)
            {
                replaced.Add(file.Path);
            }

            result[file.Path] = file;
        }

        // Anything else on the branch is either DeployAt's own file, which stays, or one the user deleted.
        // A folder the user turned into a file, or the reverse, leaves no room for DeployAt's file.
        var folders = result.Keys.SelectMany(Parents).ToHashSet(StringComparer.Ordinal);
        foreach (var file in current.Where(f => !result.ContainsKey(f.Path) && !lastUploaded.ContainsKey(f.Path)))
        {
            if (!folders.Contains(file.Path) && !Parents(file.Path).Any(result.ContainsKey))
            {
                result[file.Path] = file;
            }
        }

        return (result.Values.ToList(), replaced);
    }

    private static IEnumerable<string> Parents(string path)
    {
        for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
        {
            yield return path[..slash];
        }
    }

    private sealed record PendingVersion(IReadOnlyList<UploadFile> Files, string Message, IReadOnlyDictionary<string, string>? Uploaded);

    /// <summary>Builds a version on a branch's tip and moves the branch to it; starts over when someone else moved it first.</summary>
    private async Task<(SourceUpload Upload, UploadVersion Version, bool Changed)?> WriteAsync(
        Guid uploadId, string branch, Func<UploadVersion, VersionWriter, Task<PendingVersion>> build, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var upload = await db.SourceUploads.FirstOrDefaultAsync(u => u.Id == uploadId, cancellationToken);
            if (upload is null || !MayAccess(upload) || !Branches(upload).TryGetValue(branch, out var tipSha))
            {
                return null;
            }

            var tip = await LoadVersionAsync(uploadId, tipSha, cancellationToken);
            await using var writer = new VersionWriter(_store, uploadId, tip);
            var pending = await build(tip, writer);
            if (SameFiles(tip.Files, pending.Files) && (pending.Uploaded is null || tip.Uploaded is not null))
            {
                return (upload, tip, false);
            }

            var version = await writer.SaveAsync(pending.Files, pending.Message, pending.Uploaded, cancellationToken);
            var branches = Branches(upload);
            branches[branch] = version.Commit;
            upload.BranchesJson = JsonSerializer.Serialize(branches);
            upload.Revision++;
            upload.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return (upload, version, !SameFiles(tip.Files, pending.Files));
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxWriteAttempts)
            {
                // Someone else's commit landed first; build again on top of it rather than over it.
            }
        }
    }

    private async Task<bool> UpdateAsync(Guid uploadId, Func<SourceUpload, bool> change, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var upload = await db.SourceUploads.FirstOrDefaultAsync(u => u.Id == uploadId, cancellationToken);
            if (upload is null || !MayAccess(upload) || !change(upload))
            {
                return false;
            }

            upload.Revision++;
            upload.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxWriteAttempts)
            {
                // Read again and apply the change to what is there now.
            }
        }
    }

    private static bool SameFiles(IReadOnlyList<UploadFile> a, IReadOnlyList<UploadFile> b) =>
        a.Count == b.Count && a.ToHashSet().SetEquals(b);

    private async Task<UploadVersion> LoadVersionAsync(Guid uploadId, string commit, CancellationToken cancellationToken)
    {
        var key = UploadVersion.IndexKey(uploadId, commit);
        if (_versions.TryGetValue(key, out UploadVersion? cached) && cached is not null)
        {
            return cached;
        }

        await using var stream = await _store.OpenAsync(key, 0, null, cancellationToken);
        var version = await UploadVersion.DeserializeAsync(stream, cancellationToken);
        _versions.Set(key, version, new MemoryCacheEntryOptions { Size = version.Files.Count + 1, SlidingExpiration = TimeSpan.FromMinutes(10) });
        return version;
    }

    private async Task<IReadOnlyDictionary<string, string>> LastUploadedAsync(Guid uploadId, UploadVersion tip, CancellationToken cancellationToken)
    {
        await foreach (var version in HistoryAsync(uploadId, tip.Commit, cancellationToken))
        {
            if (version.Uploaded is not null)
            {
                return version.Uploaded;
            }
        }

        return new Dictionary<string, string>();
    }

    private static async Task<IReadOnlyList<UploadFile>> ReadFilesAsync(VersionWriter writer, UploadArchive archive, CancellationToken cancellationToken)
    {
        var files = new List<UploadFile>(archive.Files.Count);
        foreach (var file in archive.Files)
        {
            var content = file.Read();
            // A zip made on Windows carries no executable bit, and "./gradlew" without one fails the build.
            var executable = file.MarkedExecutable || content.AsSpan().StartsWith("#!"u8);
            files.Add(await writer.AddFileAsync(file.Path, content, executable, cancellationToken));
        }

        return files;
    }

    private bool MayAccess(SourceUpload upload)
    {
        if (_http.HttpContext is not { } context)
        {
            return true;
        }

        return Guid.TryParse(context.User.FindFirst("sub")?.Value, out var userId) && userId == upload.UserId;
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured)
        {
            throw new DeployAIException(UploadErrorCodes.NotConfigured, "Uploading a project isn't available right now. Connect a GitHub repository instead.");
        }
    }

    private static DeployAIException NotFound() => new(UploadErrorCodes.NotFound, "We couldn't find that uploaded project.");

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');

    private static string CleanName(string? name)
    {
        var cleaned = new string((name ?? string.Empty).Where(c => !char.IsControl(c) && c is not ('/' or '\\')).ToArray()).Trim();
        if (cleaned.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^4].Trim();
        }

        return cleaned.Length == 0 ? "my-app" : cleaned[..Math.Min(cleaned.Length, 100)];
    }

    private static UploadOutcome Outcome(
        SourceUpload upload, UploadVersion version, bool changed, UploadArchive archive, IReadOnlyList<string> replaced) =>
        new(upload.Id, upload.Name, UploadRepositoryName.For(upload.Id), upload.DefaultBranch, version.Commit, changed,
            version.Files.Count, archive.SecretFiles, archive.SkippedCount, replaced);

    /// <summary>Collects one version's new objects in a temporary file, then stores them and the index.</summary>
    private sealed class VersionWriter : IAsyncDisposable
    {
        private readonly IUploadBlobStore _store;
        private readonly Guid _uploadId;
        private readonly UploadVersion? _parent;
        private readonly Dictionary<string, UploadObject> _known;
        private readonly Dictionary<string, (long Offset, long Length)> _added = new(StringComparer.Ordinal);
        private readonly FileStream _objects = new(
            Path.Combine(Path.GetTempPath(), $"deployat-upload-{Guid.NewGuid():N}"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);

        public VersionWriter(IUploadBlobStore store, Guid uploadId, UploadVersion? parent)
        {
            _store = store;
            _uploadId = uploadId;
            _parent = parent;
            _known = (parent?.Objects ?? []).ToDictionary(o => o.Sha, StringComparer.Ordinal);
        }

        public async Task<UploadFile> AddFileAsync(string path, byte[] content, bool executable, CancellationToken cancellationToken)
        {
            var sha = GitObjects.Hash(GitObjectType.Blob, content);
            await AddAsync(sha, GitObjectType.Blob, content, cancellationToken);
            return new UploadFile(path, sha, content.Length, executable);
        }

        /// <summary>Makes an object another version already stored available to this one.</summary>
        public void Reuse(UploadVersion from, string sha) => _known.TryAdd(sha, from.Objects.First(o => o.Sha == sha));

        public async Task<UploadVersion> SaveAsync(
            IReadOnlyList<UploadFile> files, string message, IReadOnlyDictionary<string, string>? uploaded, CancellationToken cancellationToken)
        {
            var trees = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var root = GitObjects.BuildTrees(files, (sha, content) => trees[sha] = content);
            foreach (var (sha, content) in trees)
            {
                await AddAsync(sha, GitObjectType.Tree, content, cancellationToken);
            }

            var now = DateTimeOffset.UtcNow;
            var commitContent = GitObjects.Commit(root, _parent?.Commit, message, now);
            var commit = GitObjects.Hash(GitObjectType.Commit, commitContent);
            await AddAsync(commit, GitObjectType.Commit, commitContent, cancellationToken);

            var objects = files.Select(f => f.Sha).Concat(trees.Keys).Append(commit).Distinct()
                .Select(sha => _added.TryGetValue(sha, out var at) ? new UploadObject(sha, commit, at.Offset, at.Length) : _known[sha])
                .ToList();
            var version = new UploadVersion(commit, _parent?.Commit, root, message, now, files, objects, uploaded);

            // The index last: a version whose index exists always has its objects.
            await _objects.FlushAsync(cancellationToken);
            _objects.Position = 0;
            await _store.WriteAsync(UploadVersion.ObjectsKey(_uploadId, commit), _objects, cancellationToken);
            await using var index = await version.SerializeAsync(cancellationToken);
            await _store.WriteAsync(UploadVersion.IndexKey(_uploadId, commit), index, cancellationToken);
            return version;
        }

        public ValueTask DisposeAsync() => _objects.DisposeAsync();

        private async Task AddAsync(string sha, GitObjectType type, byte[] content, CancellationToken cancellationToken)
        {
            if (_known.ContainsKey(sha) || _added.ContainsKey(sha))
            {
                return;
            }

            var entry = GitObjects.PackEntry(type, content);
            _added[sha] = (_objects.Position, entry.Length);
            await _objects.WriteAsync(entry, cancellationToken);
        }
    }
}
