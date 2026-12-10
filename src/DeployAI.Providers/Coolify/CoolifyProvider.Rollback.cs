using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

public sealed partial class CoolifyProvider : IProviderReleaseRollback
{
    /// <summary>
    /// <c>GET applications/{uuid}/rollback-images</c> (Coolify v4.3+): the commit images Docker cleanup
    /// has kept (<c>docker_images_to_keep</c>, default 2) or the registry still lists.
    /// </summary>
    /// <remarks>
    /// An empty list is a real answer only when Coolify gave it. A non-2xx, an unreachable instance or
    /// a body without an <c>images</c> array is <see cref="RetainedImagesStatus.CouldNotCheck"/>:
    /// reporting "nothing retained" there would send every rollback down the slower rebuild path on a
    /// guess, and hide that the instance did not answer.
    /// </remarks>
    public async Task<RetainedReleaseImages> ListRetainedImagesAsync(
        ProviderCredentials credentials,
        string providerApplicationId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerApplicationId))
        {
            return new RetainedReleaseImages(RetainedImagesStatus.CouldNotCheck, null, [],
                "This app has no Coolify application recorded against it yet.");
        }

        var (session, version, gate) = await OpenRollbackSessionAsync(credentials, "list the release images it kept", ct);
        if (gate is not null)
        {
            return new RetainedReleaseImages(
                gate.Value.Status == ReleaseRollbackStatus.Unsupported
                    ? RetainedImagesStatus.Unsupported
                    : RetainedImagesStatus.CouldNotCheck,
                version, [], gate.Value.Reason);
        }

        string body;
        try
        {
            using var request = CreateRequest(HttpMethod.Get, session!, $"applications/{providerApplicationId.Trim()}/rollback-images");
            using var response = await _httpClient.SendAsync(request, ct);
            body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return new RetainedReleaseImages(RetainedImagesStatus.CouldNotCheck, version, [],
                    $"Coolify answered {(int)response.StatusCode} when asked which release images it kept.");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new RetainedReleaseImages(RetainedImagesStatus.CouldNotCheck, version, [],
                $"Coolify could not be reached when asked which release images it kept ({ex.GetType().Name}).");
        }

        var images = ParseRetainedImages(body);
        return images is null
            ? new RetainedReleaseImages(RetainedImagesStatus.CouldNotCheck, version, [],
                "Coolify's list of kept release images could not be read.")
            : new RetainedReleaseImages(RetainedImagesStatus.Read, version, images, null);
    }

    /// <summary>
    /// <c>POST applications/{uuid}/rollback</c> with <c>{"commit": sha}</c> only (Coolify v4.3+). Coolify
    /// queues a <c>rollback=true</c> deployment of the kept <c>:sha</c> image with no build, and leaves the
    /// application's own commit setting alone.
    /// </summary>
    /// <remarks>
    /// Coolify accepts a commit only if its image is kept or it was a successful non-preview, non-rollback
    /// deployment, and answers 422 otherwise; that is <see cref="ReleaseRollbackStatus.Rejected"/> so the
    /// caller can fall back to a rebuild pinned to the commit, distinct from a request that failed.
    /// </remarks>
    public async Task<ReleaseRollbackResult> RollbackToCommitAsync(
        ProviderCredentials credentials,
        string providerApplicationId,
        string commitSha,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerApplicationId))
        {
            return new ReleaseRollbackResult(ReleaseRollbackStatus.Failed, null,
                "This app has no Coolify application recorded against it yet.");
        }

        if (string.IsNullOrWhiteSpace(commitSha))
        {
            return new ReleaseRollbackResult(ReleaseRollbackStatus.Failed, null,
                "No commit was given to roll back to.");
        }

        var (session, _, gate) = await OpenRollbackSessionAsync(credentials, "roll back to an earlier release", ct);
        if (gate is not null)
        {
            return new ReleaseRollbackResult(gate.Value.Status, null, gate.Value.Reason);
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Post, session!, $"applications/{providerApplicationId.Trim()}/rollback");
            request.Content = new StringContent(
                JsonSerializer.Serialize(new Dictionary<string, string> { ["commit"] = commitSha.Trim() }),
                Encoding.UTF8,
                "application/json");
            using var response = await _httpClient.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (response.IsSuccessStatusCode)
            {
                var deploymentId = ReadRollbackDeploymentId(body);
                return deploymentId is null
                    ? new ReleaseRollbackResult(ReleaseRollbackStatus.Queued, null,
                        "Coolify queued the rollback but did not say which deployment it is, so DeployAt cannot watch it finish.")
                    : new ReleaseRollbackResult(ReleaseRollbackStatus.Queued, deploymentId, null);
            }

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                return new ReleaseRollbackResult(ReleaseRollbackStatus.Rejected, null,
                    CoolifyApiSupport.ParseErrorMessage(body)
                    ?? "Coolify will not roll back to that commit: it has no kept image of it.");
            }

            var message = CoolifyApiSupport.ParseErrorMessage(body);
            return new ReleaseRollbackResult(ReleaseRollbackStatus.Failed, null,
                $"Coolify answered {(int)response.StatusCode} when asked to roll back" +
                (message is null ? "." : $": {message}"));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new ReleaseRollbackResult(ReleaseRollbackStatus.Failed, null,
                $"DeployAt could not reach Coolify to roll back ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Parses the connection and reads the instance version. A non-null gate means stop: Unsupported
    /// below v4.3, CouldNotCheck when the version could not be read (never guessed).
    /// </summary>
    private async Task<(CoolifyApiSupport.CoolifySession? Session, string? Version, (ReleaseRollbackStatus Status, string Reason)? Gate)>
        OpenRollbackSessionAsync(ProviderCredentials credentials, string action, CancellationToken ct)
    {
        CoolifyApiSupport.CoolifySession session;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, null, (ReleaseRollbackStatus.CouldNotCheck,
                $"The Coolify connection could not be read ({ex.GetType().Name})."));
        }

        var (version, versionReason) = await ReadInstanceVersionAsync(session, ct);
        if (version is null)
        {
            return (session, null, (ReleaseRollbackStatus.CouldNotCheck,
                $"DeployAt could not tell which Coolify version this is ({versionReason}), so it did not ask Coolify to {action}."));
        }

        var shown = version.ToString(3);
        if (version < CoolifyVersion.Rollback)
        {
            return (session, shown, (ReleaseRollbackStatus.Unsupported,
                $"Coolify {shown} cannot {action} (that arrived in v4.3), so DeployAt did not ask it to; update Coolify to roll back without a rebuild."));
        }

        return (session, shown, null);
    }

    /// <summary>
    /// Reads <c>{current, images:[{tag, created_at, is_current, source}]}</c>. Null when the body has no
    /// <c>images</c> array. A tag is the commit; a <c>repository:sha</c> tag gives the part after the last
    /// <c>:</c>. An entry with no tag is skipped rather than invented.
    /// </summary>
    private static IReadOnlyList<RetainedReleaseImage>? ParseRetainedImages(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("images", out var images) ||
                images.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var current = root.TryGetProperty("current", out var currentElement) &&
                          currentElement.ValueKind == JsonValueKind.String
                ? CommitFromTag(currentElement.GetString())
                : null;

            var result = new List<RetainedReleaseImage>();
            foreach (var image in images.EnumerateArray())
            {
                if (image.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var sha = CommitFromTag(ReadString(image, "tag"));
                if (sha is null)
                {
                    continue;
                }

                var isCurrent = (image.TryGetProperty("is_current", out var flag) && flag.ValueKind == JsonValueKind.True)
                    || (current is not null && string.Equals(current, sha, StringComparison.OrdinalIgnoreCase));

                DateTimeOffset? createdAt = DateTimeOffset.TryParse(ReadString(image, "created_at"),
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                    ? parsed
                    : null;

                result.Add(new RetainedReleaseImage(sha, createdAt, isCurrent, ReadString(image, "source") ?? string.Empty));
            }

            return result;
        }
        catch (JsonException)
        {
            return null;
        }

        static string? ReadString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    private static string? CommitFromTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        var trimmed = tag.Trim();
        var sha = trimmed[(trimmed.LastIndexOf(':') + 1)..];
        return sha.Length == 0 ? null : sha;
    }

    /// <summary>
    /// The queued deployment's id: top-level <c>deployment_uuid</c>, or <c>deployments[0].deployment_uuid</c>
    /// (the shape <c>/deploy</c> answers with). Null when neither is present; the response shape of
    /// <c>/rollback</c> is not confirmed against a live instance.
    /// </summary>
    private static string? ReadRollbackDeploymentId(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("deployment_uuid", out var top) && top.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(top.GetString()))
            {
                return top.GetString();
            }

            if (root.TryGetProperty("deployments", out var deployments) &&
                deployments.ValueKind == JsonValueKind.Array &&
                deployments.GetArrayLength() > 0 &&
                deployments[0].ValueKind == JsonValueKind.Object &&
                deployments[0].TryGetProperty("deployment_uuid", out var nested) &&
                nested.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(nested.GetString()))
            {
                return nested.GetString();
            }
        }
        catch (JsonException)
        {
            // A 2xx with an unreadable body still queued; it just cannot be watched.
        }

        return null;
    }
}
