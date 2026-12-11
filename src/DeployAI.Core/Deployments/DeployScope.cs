namespace DeployAI.Core.Deployments;

/// <summary>
/// Which of a project's deploy targets one run deploys, and why each other one sits it out (plan item 3.46,
/// doc 14 §3.2 watch paths). A push that changed only <c>client/</c> rebuilds the website and leaves the API
/// running the image it already has.
/// </summary>
/// <param name="DeployTargetIds">The deploy targets the push affected.</param>
/// <param name="SkipReasons">
/// The deploy targets this run does not deploy, each with the plain reason the user reads in its log
/// ("nothing under api/ changed"). Only a target named here is skipped: a target in neither set — one the
/// app-model reconcile creates during the trigger — has never been deployed, so it is deployed.
/// </param>
/// <param name="Notes">Lines written at the top of the run's first log, e.g. why every target was deployed.</param>
public sealed record DeployScope(
    IReadOnlyCollection<Guid> DeployTargetIds,
    IReadOnlyDictionary<Guid, string> SkipReasons,
    IReadOnlyList<string> Notes)
{
    /// <summary>
    /// Plan item 5.3: hold the run until GitHub's checks for its commit have finished, instead of starting it.
    /// Set only for a push to a project that asked to wait for its checks; a deploy from the UI never waits.
    /// </summary>
    public bool WaitForChecks { get; init; }

    /// <summary>Every target deploys; <paramref name="note"/> says why nothing was skipped.</summary>
    public static DeployScope All(string note) =>
        new([], new Dictionary<Guid, string>(), [note]);

    /// <summary>Whether this run leaves <paramref name="deployTargetId"/> out.</summary>
    public bool Skips(Guid deployTargetId) =>
        SkipReasons.ContainsKey(deployTargetId) && !DeployTargetIds.Contains(deployTargetId);
}
