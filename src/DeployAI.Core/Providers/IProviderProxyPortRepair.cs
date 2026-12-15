namespace DeployAI.Core.Providers;

/// <summary>What the proxy-port check found before a deploy.</summary>
public enum ProxyPortRepairOutcome
{
    /// <summary>The saved proxy labels already send visitors to the port the app listens on.</summary>
    Matched,

    /// <summary>The saved labels named another port; only that port was corrected.</summary>
    Repaired,

    /// <summary>The provider saves no labels for the app and generates them from its port on every deploy.</summary>
    NoSavedLabels,

    /// <summary>The labels or the app's port could not be read, or the correction was refused.</summary>
    CouldNotCheck,
}

/// <param name="FromPort">The port the saved labels named, when one was corrected.</param>
/// <param name="ToPort">The port the app listens on.</param>
/// <param name="Reason">Why nothing could be checked or written, for <see cref="ProxyPortRepairOutcome.CouldNotCheck"/>.</param>
public sealed record ProxyPortRepairResult(
    ProxyPortRepairOutcome Outcome,
    string? FromPort = null,
    string? ToPort = null,
    string? Reason = null);

/// <summary>
/// Puts right the port a provider's saved proxy labels send visitors to, when it no longer matches the port
/// the app listens on.
/// </summary>
/// <remarks>
/// The notes test app (2026-12-15): Coolify saved a site's proxy labels when it was created on the static
/// pack's port 80, kept them when its first deploy moved it onto a Dockerfile serving on 3000, and the
/// healthy site answered 502 to every visitor. Only the port is ever changed: an earlier cure that wrote an
/// empty label set, to make Coolify regenerate it, left two apps routed by nothing. Asked before every
/// non-compose deploy, so an app already frozen is put right by its next one. Resolved by cast, like
/// <see cref="IProviderComposeNetwork"/>.
/// </remarks>
public interface IProviderProxyPortRepair
{
    /// <summary>Checks, and where needed corrects, the port in the app's saved proxy labels. Never throws for a provider answer.</summary>
    Task<ProxyPortRepairResult> RepairProxyPortAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken ct);
}
