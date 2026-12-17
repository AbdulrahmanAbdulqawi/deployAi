namespace DeployAI.Core.Deployments;

/// <summary>
/// What a preflight finding does to the deploy (owner decision D-I, plan item 4.33): stop it, or say so
/// and carry on.
/// </summary>
/// <remarks>
/// The default is <see cref="Warning"/>, and a finding earns <see cref="CertainFailure"/> only when the
/// build or start cannot succeed whatever the provider does — two migrations with one id, a Dockerfile
/// the build names that is not in the repository. "Likely", "could not check" and "worth knowing" stay
/// warnings: blocking on a guess would refuse deploys that work, and every one of those used to deploy.
/// </remarks>
public enum PreflightSeverity
{
    /// <summary>Written to the deploy log; the deploy goes on.</summary>
    Warning,

    /// <summary>
    /// The deploy is certain to fail: it is stopped before the provider builds, unless the user chose
    /// "Deploy anyway" for it.
    /// </summary>
    CertainFailure,
}
