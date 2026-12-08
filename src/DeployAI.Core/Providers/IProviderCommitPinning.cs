namespace DeployAI.Core.Providers;

/// <summary>
/// Optional capability for providers whose deploy call cannot name a commit, so building an exact
/// commit means setting it on the application first and taking it off again afterwards.
/// Implemented by Coolify: <c>POST /deploy</c> has no commit parameter, and the commit it builds is
/// the application's own <c>git_commit_sha</c> (default <c>HEAD</c>) — persistent state, not a
/// per-deploy argument (docs/research/coolify-api.md §2.3 and §7).
/// </summary>
/// <remarks>
/// Without this, every Coolify deploy built HEAD of whichever branch the application was created
/// on: "deploy this branch" deployed the creation branch, and restoring a previous deployment
/// rebuilt today's HEAD while reporting the old version as restored.
/// <para>
/// A pin is application state that outlives the deploy that set it. Every caller that pins must
/// release once the deployment it queued has reached a terminal state — including when it failed
/// or when watching it threw — or every later deploy started from the provider itself (a manual
/// redeploy, a restart) keeps building the pinned commit.
/// </para>
/// </remarks>
public interface IProviderCommitPinning
{
    /// <summary>
    /// Points the application at <paramref name="branch"/> and pins it to
    /// <paramref name="commitSha"/>, so the next deploy builds exactly that commit.
    /// </summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerProjectId">The provider-side application id.</param>
    /// <param name="branch">The branch the commit belongs to; the application tracks it from now on.</param>
    /// <param name="commitSha">The commit to build. Null builds the head of <paramref name="branch"/>,
    /// and also clears any pin a previous deploy failed to release.</param>
    Task PinCommitAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string branch,
        string? commitSha,
        CancellationToken cancellationToken);

    /// <summary>
    /// Takes the pin off, so deploys the provider starts on its own build the branch head again.
    /// Leaves the branch where <see cref="PinCommitAsync"/> put it. Idempotent.
    /// </summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerProjectId">The provider-side application id.</param>
    Task ReleaseCommitPinAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken);
}
