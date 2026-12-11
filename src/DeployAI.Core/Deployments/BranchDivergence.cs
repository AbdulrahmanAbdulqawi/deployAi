namespace DeployAI.Core.Deployments;

/// <summary>Which answer a branch comparison before a deploy gave (plan item 5.2).</summary>
public enum BranchDivergenceKind
{
    /// <summary>Nothing to say: the default branch, not behind what is live, or a branch identical to the default.</summary>
    None,

    /// <summary>The branch being deployed is not the default branch and is ahead of it, behind it, or both.</summary>
    Diverged,

    /// <summary>The default branch is being deployed but lacks commits the live version has.</summary>
    BehindLive,

    /// <summary>
    /// DeployAt tried and could not compare (GitHub refused, the branch is gone, GitHub was unreachable). Its own
    /// answer, never folded into <see cref="None"/>: "could not look" is not "up to date".
    /// </summary>
    CouldNotCompare
}

/// <summary>
/// What DeployAt says before deploying a branch, in plain words (plan item 5.2, the standing rule "detect
/// divergence before deploying"). A warning only: a deploy is never blocked by it.
/// </summary>
/// <param name="Kind">Which answer the comparison gave.</param>
/// <param name="Warning">The sentence the user reads; null only for <see cref="BranchDivergenceKind.None"/>.</param>
/// <param name="AheadBy">Commits the deployed branch has that the other side does not.</param>
/// <param name="BehindBy">Commits the other side has that the deployed branch does not.</param>
public sealed record BranchDivergence(BranchDivergenceKind Kind, string? Warning, int AheadBy = 0, int BehindBy = 0)
{
    /// <summary>Nothing worth saying.</summary>
    public static BranchDivergence None { get; } = new(BranchDivergenceKind.None, null);

    /// <summary>A branch that is not the repository's default branch, compared with it.</summary>
    public static BranchDivergence Diverged(string branch, string defaultBranch, int aheadBy, int behindBy)
    {
        var warning =
            $"The branch you're deploying, {branch}, is {Commits(aheadBy)} ahead and {Commits(behindBy)} behind {defaultBranch}, "
            + "your repository's default branch.";
        warning += behindBy > 0
            ? $" The {Commits(behindBy)} on {defaultBranch} that {(behindBy == 1 ? "is" : "are")} not on {branch} will not be in this release."
            : $" Its {Commits(aheadBy)} {(aheadBy == 1 ? "is" : "are")} not on {defaultBranch} yet.";
        return new(BranchDivergenceKind.Diverged, warning, aheadBy, behindBy);
    }

    /// <summary>The default branch, missing <paramref name="behindBy"/> commits of the version live now.</summary>
    public static BranchDivergence BehindLive(string branch, string liveCommitSha, int behindBy) =>
        new(
            BranchDivergenceKind.BehindLive,
            $"{branch} is {Commits(behindBy)} behind {LiveVersion(liveCommitSha)}: publishing it would put an older version live.",
            0,
            behindBy);

    /// <summary>The comparison could not be made; <paramref name="against"/> names what it would have been compared with.</summary>
    public static BranchDivergence CouldNotCompare(string branch, string against, string reason) =>
        new(BranchDivergenceKind.CouldNotCompare, $"DeployAt could not compare {branch} with {against}: {reason.Trim().TrimEnd('.')}.");

    /// <summary>How the version live now is named in a sentence.</summary>
    public static string LiveVersion(string liveCommitSha) =>
        $"the version that is live now ({(liveCommitSha.Length > 7 ? liveCommitSha[..7] : liveCommitSha)})";

    private static string Commits(int count) => count == 1 ? "1 commit" : $"{count} commits";

    /// <summary>How the default branch is named when GitHub would not say which branch that is.</summary>
    public const string UnknownDefaultBranch = "your repository's default branch";
}
