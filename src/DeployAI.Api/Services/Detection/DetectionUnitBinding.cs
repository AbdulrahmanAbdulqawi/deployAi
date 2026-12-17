using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// Decides which detected <see cref="DeployableUnit"/> a deploy target deploys (plan item 1.14).
/// Pure: the same config and result always give the same answer.
/// </summary>
/// <remarks>
/// <para>
/// Compatibility is by role, never by provider: a website and a server can share one Coolify
/// instance and still be different things, and a folder pick once set the root of every target on the
/// same provider, so both halves of an app can carry the same root. A <c>website</c> target takes a
/// <see cref="UnitRole.Website"/>; a <c>server</c> target takes a <see cref="UnitRole.Server"/>,
/// <see cref="UnitRole.Worker"/> or <see cref="UnitRole.Job"/>. A compose target is one resource
/// hosting both halves, so it takes either.
/// </para>
/// <para>Rules, first match wins:</para>
/// <list type="number">
/// <item>(a) the stored <see cref="DeployTargetConfig.DetectionUnitPath"/>, when a compatible deployable is still there;</item>
/// <item>(b) the deployable at <see cref="DeployTargetConfig.ServiceDirectory"/>, else at
/// <see cref="DeployTargetConfig.RootDirectory"/>; on a compose target,
/// <see cref="DeployTargetConfig.ComposeServerDirectory"/> then counts for the server half;</item>
/// <item>(c) the only compatible deployable under the root directory;</item>
/// <item>(d) the only compatible deployable in the whole result.</item>
/// </list>
/// <para>
/// An inconclusive result binds by (a) and (b) only: detection could not see the whole repository,
/// so "the only one" is only the only one it saw, and guessing would bind to whatever was visible.
/// </para>
/// </remarks>
public static class DetectionUnitBinding
{
    private static readonly UnitRole[] WebsiteRoles = [UnitRole.Website];
    private static readonly UnitRole[] ServerRoles = [UnitRole.Server, UnitRole.Worker, UnitRole.Job];

    /// <summary>
    /// The deployable <paramref name="config"/>'s target deploys, or <c>null</c> with a reason a user
    /// can read that names what detection found.
    /// </summary>
    public static (DeployableUnit? Unit, string? Reason) Bind(DeployTargetConfig config, DetectionResult result)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(result);

        var own = OwnRoles(config);
        if (own.Length == 0)
            return (null, $"A {RoleName(config)} target does not deploy an app from the repository, so it has no detected unit.");

        var accepted = config.IsComposeTarget ? own.Concat(ServerRoles).Distinct().ToArray() : own;
        var deployables = result.Deployables ?? [];

        // (a) the reference a previous deploy stored.
        if (config.DetectionUnitPath is not null && At(deployables, config.DetectionUnitPath, accepted) is { } stored)
            return (stored, null);

        // (b) the directory the user configured.
        var service = string.IsNullOrWhiteSpace(config.ServiceDirectory) ? null : At(deployables, config.ServiceDirectory, own);
        if (service is not null)
            return (service, null);
        if (At(deployables, config.RootDirectory, own) is { } root)
            return (root, null);
        if (config.IsComposeTarget && !string.IsNullOrWhiteSpace(config.ComposeServerDirectory) &&
            At(deployables, config.ComposeServerDirectory, ServerRoles) is { } composeServer)
            return (composeServer, null);

        var compatible = deployables.Where(d => own.Contains(d.Role)).ToList();
        if (result.IsInconclusive)
        {
            var why = result.InconclusiveReasons is { Count: > 0 } reasons ? string.Join("; ", reasons) : "it could not see the whole repository";
            return (null,
                $"No detected {RoleName(config)} app is at '{Display(config.RootDirectory)}', and detection could not see the whole "
                + $"repository ({why}), so it will not guess which app this target is. {Found(deployables)}");
        }

        // (c) the only compatible deployable under the configured root.
        var rootPath = RepositoryPath.Normalize(config.RootDirectory);
        if (rootPath is not null)
        {
            var under = compatible.Where(d => RepositoryPath.IsUnder(d.AppRoot, rootPath)).ToList();
            if (under.Count == 1)
                return (under[0], null);
            if (under.Count > 1)
                return (null, Ambiguous(config, under, $"under '{Display(rootPath)}'"));
        }

        // (d) the only compatible deployable anywhere.
        return compatible.Count switch
        {
            1 => (compatible[0], null),
            0 => (null, $"Detection found no {RoleName(config)} app in the repository. {Found(deployables)}"),
            _ => (null, Ambiguous(config, compatible, "in the repository")),
        };
    }

    private static UnitRole[] OwnRoles(DeployTargetConfig config)
    {
        if (DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Website))
            return WebsiteRoles;
        if (DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Server))
            return ServerRoles;
        return [];
    }

    /// <summary>The deployable whose app root is <paramref name="directory"/> and whose role is one of <paramref name="roles"/>.</summary>
    private static DeployableUnit? At(IReadOnlyList<DeployableUnit> deployables, string? directory, UnitRole[] roles)
    {
        var path = RepositoryPath.Normalize(directory);
        if (path is null)
            return null;
        return deployables.FirstOrDefault(d =>
            roles.Contains(d.Role) && string.Equals(RepositoryPath.Normalize(d.AppRoot), path, StringComparison.Ordinal));
    }

    private static string Ambiguous(DeployTargetConfig config, IReadOnlyList<DeployableUnit> candidates, string where) =>
        $"{candidates.Count} detected apps could be this {RoleName(config)} target {where}: "
        + string.Join(", ", candidates.Select(Describe))
        + ". Choose which one it deploys.";

    private static string Found(IReadOnlyList<DeployableUnit> deployables) =>
        deployables.Count == 0
            ? "It found no deployable apps."
            : "It found: " + string.Join(", ", deployables.Select(Describe)) + ".";

    private static string Describe(DeployableUnit d) => $"'{Display(d.AppRoot)}' ({d.Role.ToString().ToLowerInvariant()})";

    private static string Display(string? path)
    {
        var normalized = RepositoryPath.Normalize(path);
        return string.IsNullOrEmpty(normalized) ? "/" : normalized;
    }

    private static string RoleName(DeployTargetConfig config) =>
        string.IsNullOrWhiteSpace(config.Role) ? "role-less" : config.Role.Trim().ToLowerInvariant();
}
