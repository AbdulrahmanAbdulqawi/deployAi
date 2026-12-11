namespace DeployAI.Core.Deployments;

/// <summary>What pressing Publish led to.</summary>
public enum PublishStatus
{
    /// <summary>A deployment started; <see cref="PublishResult.DeploymentId"/> names it.</summary>
    Started,

    /// <summary>DeployAt has to add files to the repository first and is waiting for the user's one approval.</summary>
    NeedsApproval,

    /// <summary>Something DeployAt cannot write itself stops the deploy; <see cref="PublishResult.FilesToFix"/> says what.</summary>
    Blocked
}

/// <summary>The answer to one Publish (plan item 4.21).</summary>
/// <param name="Status">What happened.</param>
/// <param name="DeploymentId">The deployment started, when <paramref name="Status"/> is <see cref="PublishStatus.Started"/>.</param>
/// <param name="FilesToAdd">The files DeployAt will add (or added) through its setup pull request.</param>
/// <param name="FilesToFix">What stops the deploy that DeployAt cannot write itself.</param>
/// <param name="Message">A plain sentence for the user, when there is something to say.</param>
/// <param name="PullRequestUrl">The setup pull request DeployAt opened and merged, when it did.</param>
/// <param name="BranchWarning">
/// What the branch comparison before the deploy said (plan item 5.2): the branch is not the default branch and
/// differs from it, is behind what is live, or could not be compared. Null when there is nothing to say.
/// </param>
public sealed record PublishResult(
    PublishStatus Status,
    Guid? DeploymentId,
    IReadOnlyList<string> FilesToAdd,
    IReadOnlyList<MissingDeploymentFile> FilesToFix,
    string? Message = null,
    string? PullRequestUrl = null,
    string? BranchWarning = null);
