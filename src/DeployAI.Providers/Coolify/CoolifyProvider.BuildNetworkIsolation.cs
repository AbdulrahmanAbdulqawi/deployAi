using System.Net.Http.Json;
using DeployAI.Core.Providers;
using Microsoft.Extensions.Logging;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Builds on DeployAt's shared Coolify kept from the other tenants' containers (plan item 6.4, doc 14 DD-12).
/// </summary>
/// <remarks>
/// <para>
/// What the setting does, from docs/research/coolify-api.md §5.4: Coolify gives every build an
/// <c>--add-host</c> entry for each container on the application's destination network unless
/// <c>include_network_hosts_in_build</c> is off, and it is on by default. On a server several DeployAt users
/// share, that hands a list of other users' apps, by name and address, to whatever a Dockerfile's
/// <c>RUN</c> lines do.
/// </para>
/// <para>
/// What it does not do, and must not be read as doing: Coolify runs the build itself with
/// <c>docker build --network host</c> whatever this field says (same section). Turning it off removes the
/// directory of neighbours, not the route to them; a build that already knows an address can still reach
/// it. Assumed, not verified against a live v4.7: that "off" removes every <c>--add-host</c> entry for the
/// destination network's containers, and that a compose application's build honours it the same way (the
/// field is on every application, so it is sent for compose too).
/// </para>
/// <para>
/// Only on a shared connection (<see cref="CoolifyApiSupport.CoolifySession.Shared"/>). A Coolify the user
/// connected is theirs; whether their builds see their own containers is their choice, and DeployAt does not
/// even read the version for it there.
/// </para>
/// </remarks>
public sealed partial class CoolifyProvider : IProviderBuildNetworkIsolation
{
    private const string BuildNetworkHostsField = "include_network_hosts_in_build";

    /// <summary>
    /// Turns <c>include_network_hosts_in_build</c> off on a shared Coolify of v4.7 or later, in a PATCH that
    /// carries only that field. Never throws for a Coolify answer.
    /// </summary>
    public async Task<BuildNetworkIsolationResult> EnsureBuildNetworkIsolationAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken ct)
    {
        CoolifyApiSupport.CoolifySession session;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BuildNetworkIsolationResult(BuildNetworkIsolationStatus.Failed, null,
                $"the Coolify connection could not be read ({ex.GetType().Name})");
        }

        if (!session.Shared)
        {
            return new BuildNetworkIsolationResult(BuildNetworkIsolationStatus.NotApplicable, null, null);
        }

        if (string.IsNullOrWhiteSpace(providerProjectId))
        {
            return new BuildNetworkIsolationResult(BuildNetworkIsolationStatus.Failed, null,
                "this app has no Coolify application recorded against it yet");
        }

        var (version, versionReason) = await ReadInstanceVersionAsync(session, ct);
        if (version is null)
        {
            return new BuildNetworkIsolationResult(BuildNetworkIsolationStatus.CouldNotCheck, null, versionReason);
        }

        var shown = version.ToString(3);
        if (version < CoolifyVersion.BuildNetworkHostsSetting)
        {
            return new BuildNetworkIsolationResult(BuildNetworkIsolationStatus.Unsupported, shown,
                $"Coolify {shown} has no setting for it (that arrived in v4.7)");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Patch, session, $"applications/{providerProjectId.Trim()}");
            request.Content = JsonContent.Create(new Dictionary<string, object?> { [BuildNetworkHostsField] = false });
            using var response = await _httpClient.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                return new BuildNetworkIsolationResult(BuildNetworkIsolationStatus.Applied, shown, null);
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            return new BuildNetworkIsolationResult(BuildNetworkIsolationStatus.Failed, shown,
                CoolifyApiSupport.ParseErrorMessage(body) ?? $"Coolify answered {(int)response.StatusCode}");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new BuildNetworkIsolationResult(BuildNetworkIsolationStatus.Failed, shown,
                $"Coolify could not be reached ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// Adds the setting, off, to an application create on a shared Coolify of v4.7 or later, so the app's
    /// very first build is isolated. An older or unreadable instance gets nothing: the field would turn the
    /// whole create into a 422, and the deploy that follows says in its log what was not done.
    /// </summary>
    private async Task AddBuildNetworkIsolationToCreateAsync(
        CoolifyApiSupport.CoolifySession session,
        Dictionary<string, object?> body,
        CancellationToken ct)
    {
        if (!session.Shared)
        {
            return;
        }

        var (version, reason) = await ReadInstanceVersionAsync(session, ct);
        if (version is not null && version >= CoolifyVersion.BuildNetworkHostsSetting)
        {
            body[BuildNetworkHostsField] = false;
            return;
        }

        _logger.LogWarning(
            "DeployAt's shared Coolify is {Version}: a new application there is created without {Field}=false, so its builds are handed other tenants' container addresses ({Reason}).",
            version?.ToString(3) ?? "of an unknown version",
            BuildNetworkHostsField,
            reason ?? "the setting arrived in v4.7");
    }
}
