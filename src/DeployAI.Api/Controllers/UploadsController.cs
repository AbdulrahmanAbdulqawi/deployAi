using System.IO.Compression;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Uploads;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Uploads;
using DeployAI.Infrastructure.Uploads;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DeployAI.Api.Controllers;

/// <summary>Projects uploaded as a zip or a folder instead of connected from GitHub.</summary>
[ApiController]
[Authorize]
[Route("api/uploads")]
public sealed class UploadsController(UploadRepository uploads, ICurrentUserService currentUser) : ControllerBase
{
    /// <summary>Whether uploading is available, and its limits, so the page never offers what will be refused.</summary>
    [HttpGet("availability")]
    public IActionResult GetAvailability() =>
        Ok(new { available = uploads.IsConfigured, maxArchiveBytes = UploadLimits.MaxArchiveBytes });

    /// <summary>An upload's name and the changes DeployAt proposed to it that nobody has accepted yet; 404 when it is not the user's.</summary>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var upload = await uploads.FindAsync(id, cancellationToken)
            ?? throw new DeployAIException(UploadErrorCodes.NotFound, "We couldn't find that uploaded project.");
        return Ok(new
        {
            id = upload.Id,
            name = upload.Name,
            updatedAt = upload.UpdatedAt,
            openChanges = UploadRepository.Changes(upload)
                .Where(c => c.Open && c.Base == upload.DefaultBranch)
                .Select(c => new { number = c.Number, title = c.Title }),
        });
    }

    /// <summary>Applies a change DeployAt proposed, as merging its pull request would on GitHub. Does not publish it.</summary>
    [HttpPost("{id:guid}/changes/{number:int}/accept")]
    public async Task<IActionResult> AcceptChange(Guid id, int number, CancellationToken cancellationToken)
    {
        var upload = await uploads.FindAsync(id, cancellationToken)
            ?? throw new DeployAIException(UploadErrorCodes.NotFound, "We couldn't find that uploaded project.");
        var change = UploadRepository.Changes(upload).FirstOrDefault(c => c.Number == number && c.Open)
            ?? throw new DeployAIException("not_found", "That change was already accepted or replaced.");
        return await uploads.MergeAsync(id, number, change.Title, cancellationToken)
            ? NoContent()
            : throw new DeployAIException(
                UploadErrorCodes.ChangeConflict,
                "Your files changed after DeployAt prepared this, so it can't be added as it is. Publish again and DeployAt will prepare a new one.");
    }

    /// <summary>Uploads a new project. The body is the zip itself.</summary>
    /// <param name="name">What to call it: the zip's or folder's name.</param>
    [HttpPost]
    [RequestSizeLimit(UploadLimits.MaxArchiveBytes)]
    public Task<IActionResult> Create([FromQuery] string? name, CancellationToken cancellationToken) =>
        WithArchiveAsync(zip => uploads.CreateAsync(RequireUserId(), name, zip, cancellationToken), cancellationToken);

    /// <summary>Replaces an uploaded project's files with a newer copy. Does not publish it.</summary>
    [HttpPost("{id:guid}/versions")]
    [RequestSizeLimit(UploadLimits.MaxArchiveBytes)]
    public Task<IActionResult> AddVersion(Guid id, CancellationToken cancellationToken) =>
        WithArchiveAsync(zip => uploads.AddVersionAsync(RequireUserId(), id, zip, cancellationToken), cancellationToken);

    /// <summary>A zip is read from its end, so the body goes to a temporary file first, which is gone when this returns.</summary>
    private async Task<IActionResult> WithArchiveAsync(Func<Stream, Task<UploadOutcome>> use, CancellationToken cancellationToken)
    {
        await using var zip = new FileStream(
            Path.Combine(Path.GetTempPath(), $"deployat-zip-{Guid.NewGuid():N}"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            await Request.Body.CopyToAsync(zip, cancellationToken);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            throw new DeployAIException(
                UploadErrorCodes.TooLarge,
                $"That upload is larger than {UploadLimits.MaxArchiveBytes / 1024 / 1024} MB. Remove large files your app doesn't need and try again.");
        }

        zip.Position = 0;
        return Ok(await use(zip));
    }

    private Guid RequireUserId() =>
        currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
}

/// <summary>
/// Read-only git access to an uploaded project, for the server that builds it. Coolify cannot build from
/// a bucket but clones any git address, so this is how an upload reaches it.
/// </summary>
/// <remarks>
/// No sign-in: the long random secret in the address is the credential, and a wrong one is answered
/// exactly like a project that does not exist.
/// </remarks>
[ApiController]
[AllowAnonymous]
[ApiExplorerSettings(IgnoreApi = true)]
[Route(UploadFetchAddress.RouteTemplate)]
public sealed class UploadGitController(UploadRepository uploads) : ControllerBase
{
    [HttpGet("info/refs")]
    public async Task<IActionResult> Refs(string secret, string id, [FromQuery] string? service, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(id, "N", out var uploadId)
            || await uploads.FindByFetchSecretAsync(uploadId, secret, cancellationToken) is not { } upload)
        {
            return NotFound();
        }

        if (service != "git-upload-pack")
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        Response.Headers.CacheControl = "no-cache";
        return File(GitUploadPack.Advertise(upload.DefaultBranch, UploadRepository.Branches(upload)), GitUploadPack.AdvertisementContentType);
    }

    [HttpPost("git-upload-pack")]
    public async Task<IActionResult> UploadPack(string secret, string id, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(id, "N", out var uploadId)
            || await uploads.FindByFetchSecretAsync(uploadId, secret, cancellationToken) is not { } upload)
        {
            return NotFound();
        }

        GitFetchRequest request;
        try
        {
            var compressed = string.Equals(Request.Headers.ContentEncoding, "gzip", StringComparison.OrdinalIgnoreCase);
            await using var body = compressed ? new GZipStream(Request.Body, CompressionMode.Decompress) : Request.Body;
            request = await GitUploadPack.ReadRequestAsync(body, cancellationToken);
        }
        catch (InvalidDataException)
        {
            return BadRequest();
        }

        // Every commit some branch reaches may be fetched by its sha: a pinned deploy asks for exactly that.
        var reachable = new Dictionary<string, UploadVersion>(StringComparer.Ordinal);
        foreach (var head in UploadRepository.Branches(upload).Values)
        {
            await foreach (var version in uploads.HistoryAsync(uploadId, head, cancellationToken))
            {
                if (!reachable.TryAdd(version.Commit, version))
                {
                    break;
                }
            }
        }

        var sent = new Dictionary<string, UploadVersion>(StringComparer.Ordinal);
        var shallow = new HashSet<string>(StringComparer.Ordinal);
        foreach (var want in request.Wants.Distinct())
        {
            if (!reachable.TryGetValue(want, out var version))
            {
                return BadRequest();
            }

            for (var depth = 1; ; depth++)
            {
                sent[version.Commit] = version;
                if (version.Parent is null)
                {
                    break;
                }

                if (request.Depth > 0 && depth >= request.Depth)
                {
                    shallow.Add(version.Commit);
                    break;
                }

                version = reachable[version.Parent];
            }
        }

        // A commit cut off for one branch can be followed further by another; then its parent is sent after all.
        shallow.RemoveWhere(commit => sent.ContainsKey(sent[commit].Parent!));
        var objects = sent.Values.SelectMany(v => v.Objects).DistinctBy(o => o.Sha).ToList();

        Response.ContentType = GitUploadPack.ResultContentType;
        Response.Headers.CacheControl = "no-cache";
        await GitUploadPack.WriteResponseAsync(
            Response.Body, request, shallow.ToList(), objects,
            (pack, offset, length, output, ct) => uploads.CopyObjectsAsync(uploadId, pack, offset, length, output, ct),
            cancellationToken);
        return new EmptyResult();
    }
}
