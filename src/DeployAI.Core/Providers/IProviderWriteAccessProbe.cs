namespace DeployAI.Core.Providers;

/// <summary>What a credential turned out to be able to do when asked to write.</summary>
public enum WriteAccessOutcome
{
    /// <summary>The provider could not be reached, or answered with something other than a verdict. Says nothing about the credential.</summary>
    Unreachable = 0,

    /// <summary>The provider accepted a write made with this credential.</summary>
    Writable = 1,

    /// <summary>The credential authenticates but the provider refused the write: a read-only token.</summary>
    ReadOnly = 2,

    /// <summary>The provider did not accept the credential at all (revoked, mistyped, expired).</summary>
    Rejected = 3
}

/// <summary>
/// The answer to "can this credential write", with what got in the way when it cannot.
/// </summary>
/// <param name="Outcome">What the provider said.</param>
/// <param name="Detail">A sentence for an operator log. Never carries the credential itself.</param>
/// <param name="LeftBehind">
/// The name of a probe resource the provider accepted but would not remove, when that happened. The
/// write was proven; the leftover is an operator's to clean up.
/// </param>
public sealed record WriteAccessProbeResult(WriteAccessOutcome Outcome, string Detail, string? LeftBehind = null)
{
    public bool CanWrite => Outcome is WriteAccessOutcome.Writable;
}

/// <summary>
/// Proves a credential can write, by making a harmless write and undoing it.
/// </summary>
/// <remarks>
/// A capability of its own because authenticating proves nothing about writing. On 2026-09-22 a
/// read-only Coolify token passed <c>ValidateCredentialsAsync</c> — <c>GET /health</c> and
/// <c>GET /applications</c>, both reads — the connection said CONNECTED, and the first deploy then
/// stopped at Coolify's own <c>403 Missing required permissions: write</c> on <c>POST /projects</c>
/// (docs/gaps/operator-credentials.md). The only honest check of a write is a write.
/// </remarks>
public interface IProviderWriteAccessProbe
{
    string ProviderName { get; }

    /// <summary>Makes one harmless write with <paramref name="credentials"/> and removes it again. Never throws for a provider answer.</summary>
    Task<WriteAccessProbeResult> ProveWriteAccessAsync(ProviderCredentials credentials, CancellationToken cancellationToken);
}
