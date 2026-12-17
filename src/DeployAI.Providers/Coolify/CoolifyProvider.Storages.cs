using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using Microsoft.Extensions.Logging;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Persistent volumes on a Coolify application, through <c>/applications/{uuid}/storages</c>
/// (docs/research/coolify-api.md §2.5, §5 "Volume / persistent disk").
/// </summary>
/// <remarks>
/// Only <c>type: persistent</c> — a named Docker volume — is ever written. Coolify's file storages
/// also accept <c>fs_path</c>, an absolute host path bind-mounted into the container; that would
/// hand an app the server's filesystem, so it is never sent (research doc §5), and a file storage
/// someone else made is read only so its mount path is never claimed twice.
/// The GET response shape, the POST field names and the returned uuid are spec-derived and
/// unverified against a live Coolify, so both plausible list shapes are read.
/// Implemented explicitly: <c>ReadAsync</c> on a class with a dozen capabilities says nothing.
/// </remarks>
public sealed partial class CoolifyProvider : IProviderVolumes
{
    private const string StorageTypePersistent = "persistent";
    private const string StorageTypeFile = "file";

    async Task<VolumesRead> IProviderVolumes.ReadAsync(
        ProviderCredentials credentials,
        string applicationId,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            return await ReadStoragesAsync(session, applicationId, cancellationToken);
        }
        catch (DeployAIException ex)
        {
            return new VolumesRead(LiveReadState.CouldNotRead, ex.Message, []);
        }
    }

    async Task<VolumeEnsureResult> IProviderVolumes.EnsureAsync(
        ProviderCredentials credentials,
        string applicationId,
        VolumeSpec volume,
        CancellationToken cancellationToken)
    {
        // A spec Coolify would have to reject — or worse, accept — is refused before any request.
        // Mounting at "/" would shadow the container's whole filesystem.
        var requested = NormalizeMountPath(volume.MountPath);
        if (string.IsNullOrWhiteSpace(volume.Name) || !requested.StartsWith('/') || requested == "/")
        {
            return new VolumeEnsureResult(VolumeEnsureOutcome.Failed, null,
                "A volume needs a name and an absolute mount path below the root (for example /data); nothing was created.");
        }

        CoolifyApiSupport.CoolifySession session;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
        }
        catch (DeployAIException ex)
        {
            return new VolumeEnsureResult(VolumeEnsureOutcome.Failed, null, ex.Message);
        }

        // Never create blind: a read that failed is not an empty list, and creating on it would
        // stack a second mount of the same path on every deploy Coolify hiccuped through.
        var read = await ReadStoragesAsync(session, applicationId, cancellationToken);
        if (read.State != LiveReadState.Found)
        {
            return new VolumeEnsureResult(VolumeEnsureOutcome.Failed, null,
                read.Reason ?? "The app's storages could not be read; nothing was created.");
        }

        var mountPath = NormalizeMountPath(volume.MountPath);
        var atPath = read.Volumes.FirstOrDefault(v => NormalizeMountPath(v.MountPath) == mountPath);
        if (atPath is not null)
        {
            if (atPath.IsPersistent && string.Equals(atPath.Name, volume.Name, StringComparison.Ordinal))
            {
                return new VolumeEnsureResult(VolumeEnsureOutcome.AlreadyPresent, atPath.StorageId, null);
            }

            // Overwriting another volume's mount would detach its data from the app without a word.
            var holder = atPath.IsPersistent ? $"the volume \"{atPath.Name}\"" : "a file mount";
            return new VolumeEnsureResult(VolumeEnsureOutcome.MountPathTaken, atPath.StorageId,
                $"{mountPath} is already mounted on this app by {holder}; DeployAt left it as it is.");
        }

        try
        {
            // Exactly these three fields. fs_path, host_path, content and is_directory are never sent.
            var body = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["type"] = StorageTypePersistent,
                ["name"] = volume.Name,
                ["mount_path"] = mountPath
            });
            using var request = CreateRequest(HttpMethod.Post, session, $"applications/{applicationId}/storages");
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LogStorageFailure("create", applicationId, response.StatusCode, responseBody);
                return new VolumeEnsureResult(VolumeEnsureOutcome.Failed, null,
                    $"Coolify answered {(int)response.StatusCode} when asked to create the volume at {mountPath}.");
            }

            var storageId = ReadCreatedStorageId(responseBody);
            if (storageId is not null)
            {
                return new VolumeEnsureResult(VolumeEnsureOutcome.Created, storageId, null);
            }

            var again = await ReadStoragesAsync(session, applicationId, cancellationToken);
            var created = again.Volumes.FirstOrDefault(v =>
                v.IsPersistent && NormalizeMountPath(v.MountPath) == mountPath);
            return created is not null
                ? new VolumeEnsureResult(VolumeEnsureOutcome.Created, created.StorageId, null)
                : new VolumeEnsureResult(VolumeEnsureOutcome.Created, null,
                    "Coolify accepted the volume but did not say its id, and it could not be found by mount path afterwards.");
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Coolify volume create failed for {App}", applicationId);
            return new VolumeEnsureResult(VolumeEnsureOutcome.Failed, null,
                $"DeployAt could not reach Coolify to create the volume ({ex.GetType().Name}).");
        }
    }

    async Task<bool> IProviderVolumes.DeleteAsync(
        ProviderCredentials credentials,
        string applicationId,
        string storageId,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        HttpStatusCode status;
        string responseBody;
        try
        {
            using var request = CreateRequest(HttpMethod.Delete, session,
                $"applications/{applicationId}/storages/{Uri.EscapeDataString(storageId)}");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            status = response.StatusCode;
            responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Coolify volume delete failed for {App}", applicationId);
            throw new DeployAIException("coolify_api_error",
                $"DeployAt could not reach Coolify to remove the volume ({ex.GetType().Name}).");
        }

        // Already gone is the outcome the caller asked for.
        if ((int)status is >= 200 and < 300 || status == HttpStatusCode.NotFound)
        {
            return true;
        }

        LogStorageFailure("delete", applicationId, status, responseBody);
        throw new DeployAIException("coolify_api_error",
            $"Coolify answered {(int)status} when asked to remove the volume.");
    }

    /// <summary>Every storage on the app; "none" and "could not ask" stay different answers.</summary>
    private async Task<VolumesRead> ReadStoragesAsync(
        CoolifyApiSupport.CoolifySession session,
        string applicationId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = CreateRequest(HttpMethod.Get, session, $"applications/{applicationId}/storages");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new VolumesRead(LiveReadState.NotFound, "Coolify has no application with this id.", []);
            }

            if (!response.IsSuccessStatusCode)
            {
                LogStorageFailure("read", applicationId, response.StatusCode, body);
                return new VolumesRead(LiveReadState.CouldNotRead,
                    $"Coolify answered {(int)response.StatusCode} when asked for the app's storages.", []);
            }

            var volumes = ParseStorages(body);
            return volumes is null
                ? new VolumesRead(LiveReadState.CouldNotRead, "Coolify's list of the app's storages did not parse.", [])
                : new VolumesRead(LiveReadState.Found, null, volumes);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            return new VolumesRead(LiveReadState.CouldNotRead,
                $"DeployAt could not reach Coolify to read the app's storages ({ex.GetType().Name}).", []);
        }
    }

    /// <summary>
    /// A network error or an HttpClient timeout; never the caller's own cancellation, which must
    /// still cancel.
    /// </summary>
    private static bool IsTransportFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException ||
        (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    /// <summary>The body can carry configuration values, so it goes to the server log only.</summary>
    private void LogStorageFailure(string operation, string applicationId, HttpStatusCode status, string body) =>
        _logger.LogWarning("Coolify storage {Operation} for {App} answered {Status}: {Detail}",
            operation, applicationId, (int)status, CoolifyApiSupport.ParseErrorMessage(body) ?? "no detail");

    /// <summary>
    /// Either a bare array (each entry typed by <c>type</c>, or a file storage by its file fields),
    /// or an object with <c>persistent_storages</c> / <c>file_storages</c>, optionally under <c>data</c>.
    /// Null when the body is neither, or when an entry lacks its id or mount path: a list with a
    /// mount path missing cannot say whether a path is free, so it is not an answer.
    /// </summary>
    private static IReadOnlyList<LiveVolume>? ParseStorages(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "null" : body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data))
            {
                root = data;
            }

            var volumes = new List<LiveVolume>();
            if (root.ValueKind == JsonValueKind.Array)
            {
                return ReadStorageEntries(root, persistent: null, volumes) ? volumes : null;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var hasPersistent = root.TryGetProperty("persistent_storages", out var persistentList);
            var hasFile = root.TryGetProperty("file_storages", out var fileList);
            if (!hasPersistent && !hasFile)
            {
                return null;
            }

            if (hasPersistent && !ReadStorageEntries(persistentList, persistent: true, volumes))
            {
                return null;
            }

            if (hasFile && !ReadStorageEntries(fileList, persistent: false, volumes))
            {
                return null;
            }

            return volumes;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ReadStorageEntries(JsonElement list, bool? persistent, List<LiveVolume> into)
    {
        if (list.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var id = ReadStorageId(item);
            var mountPath = ReadStorageString(item, "mount_path");
            if (id is null || string.IsNullOrWhiteSpace(mountPath))
            {
                return false;
            }

            var isPersistent = persistent ?? ReadStorageString(item, "type") switch
            {
                StorageTypePersistent => true,
                StorageTypeFile => false,
                // Untyped: only a file storage carries content or a directory flag.
                _ => !item.TryGetProperty("is_directory", out _) && !item.TryGetProperty("content", out _)
            };
            var name = ReadStorageString(item, "name") ?? string.Empty;
            into.Add(new LiveVolume(id, name, mountPath, isPersistent));
        }

        return true;
    }

    private static string? ReadCreatedStorageId(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "null" : body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Object)
            {
                root = data;
            }

            return root.ValueKind == JsonValueKind.Object ? ReadStorageId(root) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The <c>uuid</c>, or the numeric <c>id</c> as a string when there is none.</summary>
    private static string? ReadStorageId(JsonElement item)
    {
        if (ReadStorageString(item, "uuid") is { Length: > 0 } uuid)
        {
            return uuid;
        }

        if (!item.TryGetProperty("id", out var id))
        {
            return null;
        }

        return id.ValueKind switch
        {
            JsonValueKind.Number when id.TryGetInt64(out var number) => number.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.String when !string.IsNullOrWhiteSpace(id.GetString()) => id.GetString(),
            _ => null
        };
    }

    private static string? ReadStorageString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary><c>/data/</c> and <c>/data</c> are the same mount.</summary>
    private static string NormalizeMountPath(string mountPath)
    {
        var trimmed = mountPath.Trim();
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }
}
