using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 5.2, the standing rule "detect divergence before deploying": a deploy of a branch that is not the
/// repository's default branch says how far apart the two are, in plain words, before it runs. A silent deploy
/// of a stale ref is how two lineages drift until the same feature is built twice. "Could not compare" is its
/// own answer — never silence, never "up to date".
/// </summary>
public class BranchDivergenceCheckTests
{
    private const string LiveSha = "abc1234def5678abc1234def5678abc1234def56";

    private readonly Mock<IGitHubService> _gitHub = new();
    private Guid _projectId;
    private Guid _userId;

    [Fact]
    public void TheDivergedSentence_SaysAheadAndBehind_InPlainWords()
    {
        var divergence = BranchDivergence.Diverged("feature-x", "main", 5, 22);

        Assert.Equal(BranchDivergenceKind.Diverged, divergence.Kind);
        Assert.Equal(
            "The branch you're deploying, feature-x, is 5 commits ahead and 22 commits behind main, your repository's "
            + "default branch. The 22 commits on main that are not on feature-x will not be in this release.",
            divergence.Warning);
    }

    [Fact]
    public void TheDivergedSentence_CountsOneCommitInTheSingular_AndSaysNothingIsMissingWhenOnlyAhead()
    {
        var divergence = BranchDivergence.Diverged("feature-x", "main", 1, 0);

        Assert.Equal(
            "The branch you're deploying, feature-x, is 1 commit ahead and 0 commits behind main, your repository's "
            + "default branch. Its 1 commit is not on main yet.",
            divergence.Warning);
    }

    [Fact]
    public void TheCouldNotCompareSentence_NamesBothSides_AndTheReason()
    {
        var divergence = BranchDivergence.CouldNotCompare("feature-x", "main", "GitHub refused DeployAt access to this repository");

        Assert.Equal(BranchDivergenceKind.CouldNotCompare, divergence.Kind);
        Assert.Equal(
            "DeployAt could not compare feature-x with main: GitHub refused DeployAt access to this repository.",
            divergence.Warning);
    }

    [Fact]
    public void TheBehindLiveSentence_SaysPublishingPutsAnOlderVersionLive()
    {
        var divergence = BranchDivergence.BehindLive("main", LiveSha, 2);

        Assert.Equal(BranchDivergenceKind.BehindLive, divergence.Kind);
        Assert.Equal(
            "main is 2 commits behind the version that is live now (abc1234): publishing it would put an older version live.",
            divergence.Warning);
    }

    [Fact]
    public async Task ANonDefaultBranch_IsComparedWithTheDefaultBranch_AndWarned()
    {
        await using var db = await SeedAsync("feature-x");
        Repository("main");
        _gitHub.Setup(g => g.CompareCommitsAsync("token", "owner", "app", "main", "feature-x", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubCompareResult(true, 5, 22, "diverged", null));

        var result = await Check(db).CheckProjectAsync(_projectId, _userId, CancellationToken.None);

        Assert.Equal(BranchDivergenceKind.Diverged, result.Kind);
        Assert.Equal(5, result.AheadBy);
        Assert.Equal(22, result.BehindBy);
        Assert.StartsWith("The branch you're deploying, feature-x, is 5 commits ahead and 22 commits behind main", result.Warning);
    }

    [Fact]
    public async Task ANonDefaultBranchIdenticalToTheDefault_SaysNothing()
    {
        await using var db = await SeedAsync("feature-x");
        Repository("main");
        _gitHub.Setup(g => g.CompareCommitsAsync("token", "owner", "app", "main", "feature-x", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubCompareResult(true, 0, 0, "identical", null));

        var result = await Check(db).CheckProjectAsync(_projectId, _userId, CancellationToken.None);

        Assert.Equal(BranchDivergence.None, result);
    }

    [Fact]
    public async Task TheDefaultBranch_WithNothingLive_IsNotWarned_AndNotCompared()
    {
        await using var db = await SeedAsync("main");
        Repository("main");

        var result = await Check(db).CheckProjectAsync(_projectId, _userId, CancellationToken.None);

        Assert.Equal(BranchDivergenceKind.None, result.Kind);
        Assert.Null(result.Warning);
        _gitHub.Verify(g => g.CompareCommitsAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheDefaultBranch_AheadOfWhatIsLive_IsNotWarned()
    {
        await using var db = await SeedAsync("main", LiveSha);
        Repository("main");
        _gitHub.Setup(g => g.CompareCommitsAsync("token", "owner", "app", LiveSha, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubCompareResult(true, 3, 0, "ahead", null));

        var result = await Check(db).CheckProjectAsync(_projectId, _userId, CancellationToken.None);

        Assert.Equal(BranchDivergence.None, result);
    }

    [Fact]
    public async Task TheDefaultBranch_BehindWhatIsLive_IsWarned()
    {
        await using var db = await SeedAsync("main", LiveSha);
        Repository("main");
        _gitHub.Setup(g => g.CompareCommitsAsync("token", "owner", "app", LiveSha, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubCompareResult(true, 0, 2, "behind", null));

        var result = await Check(db).CheckProjectAsync(_projectId, _userId, CancellationToken.None);

        Assert.Equal(BranchDivergenceKind.BehindLive, result.Kind);
        Assert.Equal(
            "main is 2 commits behind the version that is live now (abc1234): publishing it would put an older version live.",
            result.Warning);
    }

    [Fact]
    public async Task ACompareGitHubRefuses_IsCouldNotCompare_NeverSilence()
    {
        await using var db = await SeedAsync("feature-x");
        Repository("main");
        _gitHub.Setup(g => g.CompareCommitsAsync("token", "owner", "app", "main", "feature-x", It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitHubCompareResult.Failed("GitHub could not find one of them (the branch may have been deleted)"));

        var result = await Check(db).CheckProjectAsync(_projectId, _userId, CancellationToken.None);

        Assert.Equal(BranchDivergenceKind.CouldNotCompare, result.Kind);
        Assert.Equal(
            "DeployAt could not compare feature-x with main: GitHub could not find one of them (the branch may have been deleted).",
            result.Warning);
    }

    [Fact]
    public async Task ARepositoryGitHubWillNotDescribe_IsCouldNotCompare_AgainstTheUnnamedDefaultBranch()
    {
        await using var db = await SeedAsync("feature-x");
        _gitHub.Setup(g => g.GetRepositoryAsync("token", "owner", "app", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var result = await Check(db).CheckProjectAsync(_projectId, _userId, CancellationToken.None);

        Assert.Equal(BranchDivergenceKind.CouldNotCompare, result.Kind);
        Assert.Equal(
            "DeployAt could not compare feature-x with your repository's default branch: GitHub would not describe the repository.",
            result.Warning);
    }

    private void Repository(string defaultBranch) =>
        _gitHub.Setup(g => g.GetRepositoryAsync("token", "owner", "app", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubRepo("owner/app", defaultBranch, false));

    private BranchDivergenceCheck Check(DeployAIDbContext db)
    {
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");
        return new BranchDivergenceCheck(db, _gitHub.Object, encryption.Object);
    }

    private async Task<DeployAIDbContext> SeedAsync(string publishBranch, string? liveSha = null)
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _userId = Guid.NewGuid();
        _projectId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.Users.Add(new User { Id = _userId, GitHubId = 1, GitHubLogin = "owner", GitHubTokenEncrypted = [1], CreatedAt = now, UpdatedAt = now });
        db.Projects.Add(new Project
        {
            Id = _projectId, UserId = _userId, Name = "app", GitHubRepoFullName = "owner/app", DefaultBranch = publishBranch,
            CreatedAt = now, UpdatedAt = now
        });
        if (liveSha is not null)
        {
            // An older failed deploy of another commit must not be mistaken for what is live.
            db.Deployments.Add(new Deployment
            {
                Id = Guid.NewGuid(), ProjectId = _projectId, Branch = "main", Status = DeploymentStatuses.Success,
                GitCommitSha = liveSha, CreatedAt = now.AddHours(-2), CompletedAt = now.AddHours(-2)
            });
            db.Deployments.Add(new Deployment
            {
                Id = Guid.NewGuid(), ProjectId = _projectId, Branch = "main", Status = DeploymentStatuses.Failed,
                GitCommitSha = "fffffff0000000", CreatedAt = now.AddHours(-1), CompletedAt = now.AddHours(-1)
            });
        }

        await db.SaveChangesAsync();
        return db;
    }
}
