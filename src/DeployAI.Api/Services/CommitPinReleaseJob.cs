using DeployAI.Core.Providers;
using DeployAI.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DeployAI.Api.Services;

/// <summary>
/// Takes a commit pin off an application once the deployment that needed it is over, for callers
/// that queue a pinned deploy and return before it finishes — today, restore.
/// </summary>
/// <remarks>
/// A pin is application state on the provider (<see cref="IProviderCommitPinning"/>). The deploy
/// job releases its own pin in a finally because it watches its deploy to the end; restore does
/// not, and a restore that pinned and walked away would leave the app building that old commit on
/// every redeploy started from the hosting dashboard, indefinitely. This waits for a terminal
/// status and releases whatever it was — finished, failed, unreadable, or still running past
/// <see cref="MaxWait"/>.
/// </remarks>
public sealed class CommitPinReleaseJob
{
    private readonly DeployAIDbContext _db;
    private readonly IProviderFactory _providerFactory;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly ILogger<CommitPinReleaseJob> _logger;

    public CommitPinReleaseJob(
        DeployAIDbContext db,
        IProviderFactory providerFactory,
        IProviderCredentialTokenService tokens,
        ILogger<CommitPinReleaseJob> logger)
    {
        _db = db;
        _providerFactory = providerFactory;
        _tokens = tokens;
        _logger = logger;
    }

    /// <summary>How long to wait between status reads.</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a deploy may run before the pin is released anyway. Coolify reads the pinned commit
    /// when it queues the deployment (docs/research/coolify-api.md §2.3), so a release after that
    /// cannot change what an already-running build builds; the wait is caution, not correctness.
    /// </summary>
    internal TimeSpan MaxWait { get; init; } = TimeSpan.FromMinutes(45);

    /// <summary>Entry point invoked by Hangfire.</summary>
    /// <param name="deployTargetId">The DeployAI target whose provider application was pinned.</param>
    /// <param name="providerDeploymentId">The provider's id for the deploy the pin was set for.</param>
    public async Task RunAsync(Guid deployTargetId, string providerDeploymentId, CancellationToken cancellationToken)
    {
        var deployTarget = await _db.DeployTargets
            .Include(t => t.Credential)
            .FirstOrDefaultAsync(t => t.Id == deployTargetId, cancellationToken);
        if (deployTarget?.Credential is null || string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId))
        {
            // Nothing left to release through; say so, because a pin that silently stays is the
            // frozen app this job exists to prevent.
            _logger.LogWarning(
                "Cannot release the commit pin for deploy target {DeployTargetId}: the target, its credential or its provider application is gone.",
                deployTargetId);
            return;
        }

        var provider = _providerFactory.GetProvider(deployTarget.ProviderName);
        if (provider is not IProviderCommitPinning pinning)
        {
            return;
        }

        var credentials = new ProviderCredentials(await _tokens.GetTokenAsync(deployTarget.Credential, cancellationToken));

        try
        {
            await WaitForTerminalStatusAsync(provider, credentials, providerDeploymentId, cancellationToken);
        }
        finally
        {
            await pinning.ReleaseCommitPinAsync(credentials, deployTarget.ProviderProjectId, CancellationToken.None);
        }
    }

    private async Task WaitForTerminalStatusAsync(
        IDeploymentProvider provider,
        ProviderCredentials credentials,
        string providerDeploymentId,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + MaxWait;
        while (true)
        {
            try
            {
                var status = await provider.GetStatusAsync(credentials, providerDeploymentId, cancellationToken);
                if (status.Status is not (DeploymentStatusKind.Pending or DeploymentStatusKind.InProgress))
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unreadable is not "still running": waiting out the whole window on a status that
                // can never be read leaves the app pinned for nothing.
                _logger.LogWarning(ex, "Could not read deployment {DeploymentId}; releasing its commit pin.", providerDeploymentId);
                return;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                _logger.LogWarning(
                    "Deployment {DeploymentId} was still running after {MaxWait}; releasing its commit pin anyway.",
                    providerDeploymentId,
                    MaxWait);
                return;
            }

            await Task.Delay(PollInterval, cancellationToken);
        }
    }
}
