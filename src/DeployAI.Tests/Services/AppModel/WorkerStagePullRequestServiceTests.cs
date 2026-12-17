using System.Security.Cryptography;
using System.Text;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Infrastructure.GitHub;
using Moq;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// <see cref="WorkerStagePullRequestService"/> (plan item 3.34): a Dockerfile the user wrote gains its
/// worker stages only through one pull request on a deterministic branch -- never a commit to the
/// branch it merges into, never a second PR, and no write at all when the stages are already there.
/// The GitHub fake keeps real state (files per branch, open PRs) so running twice exercises the same
/// lookups a second deploy would.
/// </summary>
public class WorkerStagePullRequestServiceTests
{
    private const string Token = "gh-token";
    private const string Owner = "acme";
    private const string Repo = "shop";
    private const string Base = "main";
    private const string Path = "api/Dockerfile";

    private const string UserDockerfile =
        "FROM node:20\nWORKDIR /app\nCOPY . .\nCMD [\"node\", \"server.js\"]\n";

    private static readonly IReadOnlyList<DockerfileProcessStages.ProcessStage> Stages =
        [new("worker", "node worker.js")];

    private static readonly string Head = "deployat/worker-stages-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path)))[..8].ToLowerInvariant();

    [Fact]
    public void HeadBranch_IsDeterministicFromThePath()
    {
        Assert.Equal(Head, WorkerStagePullRequestService.HeadBranch(Path));
        Assert.NotEqual(Head, WorkerStagePullRequestService.HeadBranch("worker/Dockerfile"));
    }

    [Fact]
    public async Task StagesAlreadyPresent_NoWrites()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = DockerfileProcessStages.Apply(UserDockerfile, Stages);

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.AlreadyHasStages, result.Status);
        f.AssertNoWrites();
    }

    // Plan item 4.11 (D-D): a stage the user wrote under the worker's name is theirs. It is left
    // alone and never offered a second time; Docker refuses two stages of one name.
    private const string UserDockerfileWithWorkerStage =
        "FROM node:20 AS base\nWORKDIR /app\nCOPY . .\n\nFROM base AS deployat-worker-worker\nCMD [\"node\", \"own.js\"]\n\nFROM base\nCMD [\"node\", \"server.js\"]\n";

    [Fact]
    public async Task AUserStageNamedLikeTheOnlyWorker_UserOwnsStage_NoWrites()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfileWithWorkerStage;

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.UserOwnsStage, result.Status);
        Assert.Null(result.Number);
        f.AssertNoWrites();
    }

    [Fact]
    public async Task AUserStageNamedLikeOneWorker_ThePullRequestLeavesItOut_AndItsBodySaysWhy()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfileWithWorkerStage;
        IReadOnlyList<DockerfileProcessStages.ProcessStage> stages = [new("worker", "node worker.js"), new("billing", "node billing.js")];

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.Opened, result.Status);
        var commit = Assert.Single(f.Commits);
        var content = Assert.Single(commit.Files).Content;
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(content, "AS deployat-worker-worker\\b"));
        Assert.Contains("CMD [\"node\", \"own.js\"]", content);
        Assert.DoesNotContain("node worker.js", content);
        Assert.Contains("AS deployat-worker-billing", content);
        Assert.DoesNotContain("deployat-worker-worker", commit.Message);
        var body = Assert.Single(f.CreatedPulls).Body;
        Assert.Contains("'worker'", body);
        Assert.Contains("already has its own stage named 'deployat-worker-worker'", body);
    }

    [Fact]
    public async Task NoOpenPullRequest_CreatesBranchCommitsTheAppliedFileAndOpensOne()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfile;

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.Opened, result.Status);
        Assert.Equal(101, result.Number);
        Assert.Equal("https://github.com/acme/shop/pull/101", result.Url);
        f.GitHub.Verify(g => g.CreateBranchAsync(Token, Owner, Repo, Head, "sha-main", It.IsAny<CancellationToken>()), Times.Once);

        var commit = Assert.Single(f.Commits);
        Assert.Equal(Head, commit.Branch);
        var file = Assert.Single(commit.Files);
        Assert.Equal(Path, file.Path);
        Assert.Equal(DockerfileProcessStages.Apply(UserDockerfile, Stages), file.Content);
        Assert.Contains("deployat-worker-worker", commit.Message);
        Assert.Contains(Path, commit.Message);
        Assert.StartsWith("Add build stage", commit.Message);

        var pull = Assert.Single(f.CreatedPulls);
        Assert.Equal($"Add worker build stages to {Path}", pull.Title);
        Assert.Equal(Head, pull.Head);
        Assert.Equal(Base, pull.Base);
        Assert.False(string.IsNullOrWhiteSpace(pull.Body));
        f.AssertNoCommitTo(Base);
    }

    [Fact]
    public async Task OpenPullRequestWithTheSameContent_AlreadyOpen_NoCommit()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfile;
        f.Files[(Head, Path)] = DockerfileProcessStages.Apply(UserDockerfile, Stages);
        f.OpenPulls.Add((Base, new GitHubOpenPullRequest(7, "https://github.com/acme/shop/pull/7", new GitHubPullRequestRef(Head))));

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.AlreadyOpen, result.Status);
        Assert.Equal(7, result.Number);
        Assert.Equal("https://github.com/acme/shop/pull/7", result.Url);
        f.AssertNoWrites();
    }

    [Fact]
    public async Task OpenPullRequestWithStaleContent_OneCommitOnTheHeadBranch_Updated()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfile;
        f.Files[(Head, Path)] = DockerfileProcessStages.Apply(UserDockerfile, [new("worker", "node old-worker.js")]);
        f.OpenPulls.Add((Base, new GitHubOpenPullRequest(7, "https://github.com/acme/shop/pull/7", new GitHubPullRequestRef(Head))));

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.Updated, result.Status);
        Assert.Equal(7, result.Number);
        var commit = Assert.Single(f.Commits);
        Assert.Equal(Head, commit.Branch);
        Assert.StartsWith($"Update worker build stages in {Path}: ", commit.Message);
        Assert.Equal(DockerfileProcessStages.Apply(UserDockerfile, Stages), Assert.Single(commit.Files).Content);
        Assert.Empty(f.CreatedPulls);
        f.GitHub.Verify(g => g.CreateBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnOpenPullRequestForAnotherDockerfile_IsNotThisOne()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfile;
        var other = WorkerStagePullRequestService.HeadBranch("worker/Dockerfile");
        f.OpenPulls.Add((Base, new GitHubOpenPullRequest(7, "https://github.com/acme/shop/pull/7", new GitHubPullRequestRef(other))));

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.Opened, result.Status);
        Assert.Equal(Head, Assert.Single(f.Commits).Branch);
    }

    [Fact]
    public async Task AMarkedFile_CouldNot_NoWrites()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = GeneratedDockerfile.WithMarker(UserDockerfile);

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.CouldNot, result.Status);
        Assert.Contains("regenerated rather than changed by pull request", result.Reason);
        f.AssertNoWrites();
    }

    [Fact]
    public async Task AMissingFile_CouldNot_WithTheReason()
    {
        var f = new Fake();

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.CouldNot, result.Status);
        Assert.Contains(Path, result.Reason);
        f.AssertNoWrites();
    }

    [Fact]
    public async Task CreatePullRequestReturnsNull_CouldNot()
    {
        var f = new Fake { PullRequestFails = true };
        f.Files[(Base, Path)] = UserDockerfile;

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.CouldNot, result.Status);
        Assert.Contains(Head, result.Reason);
        // The branch and commit did happen, on DeployAt's own branch and never on the base.
        f.GitHub.Verify(g => g.CreateBranchAsync(Token, Owner, Repo, Head, "sha-main", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(Head, Assert.Single(f.Commits).Branch);
        Assert.Empty(f.CreatedPulls);
        f.AssertNoCommitTo(Base);
    }

    [Fact]
    public async Task ALeftOverHeadBranchFromAClosedPullRequest_StillReceivesTheCommitAndANewPullRequest()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfile;
        f.GitHub.Setup(g => g.CreateBranchAsync(Token, Owner, Repo, Head, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.Opened, result.Status);
        Assert.Equal(Head, Assert.Single(f.Commits).Branch);
        Assert.Equal(Head, Assert.Single(f.CreatedPulls).Head);
        f.AssertNoCommitTo(Base);
    }

    [Fact]
    public async Task AFileWithNoFrom_CouldNot_NoWrites()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = "# nothing to build from\nCOPY . .\n";

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.CouldNot, result.Status);
        Assert.Contains("no FROM", result.Reason);
        f.AssertNoWrites();
    }

    [Fact]
    public async Task NoStages_AlreadyHasStages_NoWrites()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfile;

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, [], CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.AlreadyHasStages, result.Status);
        f.AssertNoWrites();
    }

    [Fact]
    public async Task ANonDockerfilePath_CouldNot_NoWrites()
    {
        var f = new Fake();
        f.Files[(Base, "src/app.py")] = UserDockerfile;

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, "src/app.py", Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.CouldNot, result.Status);
        Assert.Contains("not a Dockerfile", result.Reason);
        f.AssertNoWrites();
    }

    [Fact]
    public async Task Cancellation_IsRethrown_NotReportedAsCouldNot()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfile;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        f.GitHub.Setup(g => g.GetFileMetadataAsync(Token, Owner, Repo, Path, Base, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, cts.Token));
    }

    [Fact]
    public async Task AGitHubException_CouldNot_NeverThrows()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfile;
        f.GitHub.Setup(g => g.FindOpenPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("GitHub said 502"));

        var result = await f.Service().EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.CouldNot, result.Status);
        Assert.Contains("GitHub said 502", result.Reason);
        f.AssertNoWrites();
    }

    [Fact]
    public async Task RunningTwice_OpensExactlyOnePullRequest()
    {
        var f = new Fake();
        f.Files[(Base, Path)] = UserDockerfile;
        var service = f.Service();

        var first = await service.EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);
        var second = await service.EnsureAsync(Token, Owner, Repo, Base, Path, Stages, CancellationToken.None);

        Assert.Equal(WorkerStagePullRequestStatus.Opened, first.Status);
        Assert.Equal(WorkerStagePullRequestStatus.AlreadyOpen, second.Status);
        Assert.Equal(first.Number, second.Number);
        Assert.Single(f.CreatedPulls);
        Assert.Single(f.Commits);
        f.AssertNoCommitTo(Base);
    }

    private sealed class Fake
    {
        public Mock<IGitHubService> GitHub { get; } = new(MockBehavior.Strict);
        public Dictionary<(string Branch, string Path), string> Files { get; } = new();
        public List<(string Base, GitHubOpenPullRequest Pull)> OpenPulls { get; } = [];
        public List<(string Branch, string Message, IReadOnlyList<(string Path, string Content)> Files)> Commits { get; } = [];
        public List<(string Title, string Head, string Base, string Body)> CreatedPulls { get; } = [];
        public bool PullRequestFails { get; init; }

        public Fake()
        {
            GitHub.Setup(g => g.GetFileMetadataAsync(Token, Owner, Repo, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, string _, string path, string? gitRef, CancellationToken _) =>
                    Files.TryGetValue((gitRef ?? Base, path), out var content) ? new GitHubFileMetadata(content, "blob") : null);

            GitHub.Setup(g => g.FindOpenPullRequestAsync(Token, Owner, Repo, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, string _, string baseBranch, string prefix, CancellationToken _) =>
                    OpenPulls.Where(p => p.Base == baseBranch && p.Pull.Head.Ref.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        .Select(p => p.Pull).LastOrDefault());

            GitHub.Setup(g => g.GetBranchHeadShaAsync(Token, Owner, Repo, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, string _, string branch, CancellationToken _) => "sha-" + branch);

            GitHub.Setup(g => g.CreateBranchAsync(Token, Owner, Repo, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, string _, string name, string baseSha, CancellationToken _) =>
                {
                    var from = baseSha["sha-".Length..];
                    foreach (var entry in Files.Where(e => e.Key.Branch == from).ToList())
                    {
                        Files[(name, entry.Key.Path)] = entry.Value;
                    }

                    return "refs/heads/" + name;
                });

            GitHub.Setup(g => g.CommitChangesAsync(Token, Owner, Repo, It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<IReadOnlyList<(string Path, string Content)>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, string _, string branch, string message,
                    IReadOnlyList<(string Path, string Content)> files, IReadOnlyList<string> _, CancellationToken _) =>
                {
                    Commits.Add((branch, message, files));
                    foreach (var (path, content) in files)
                    {
                        Files[(branch, path)] = content;
                    }

                    return "commit-" + Commits.Count;
                });

            GitHub.Setup(g => g.CreatePullRequestAsync(Token, Owner, Repo, It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, string _, string title, string head, string baseBranch, string body, CancellationToken _) =>
                {
                    if (PullRequestFails)
                    {
                        return null;
                    }

                    CreatedPulls.Add((title, head, baseBranch, body));
                    var number = 100 + CreatedPulls.Count;
                    var url = $"https://github.com/acme/shop/pull/{number}";
                    OpenPulls.Add((baseBranch, new GitHubOpenPullRequest(number, url, new GitHubPullRequestRef(head))));
                    return new GitHubPullRequestResponse(number, url);
                });
        }

        public WorkerStagePullRequestService Service() => new(GitHub.Object);

        public void AssertNoWrites()
        {
            Assert.Empty(Commits);
            Assert.Empty(CreatedPulls);
            GitHub.Verify(g => g.CreateBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        public void AssertNoCommitTo(string branch)
        {
            GitHub.Verify(g => g.CommitChangesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), branch,
                It.IsAny<string>(), It.IsAny<IReadOnlyList<(string Path, string Content)>>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<CancellationToken>()), Times.Never);
            Assert.All(Commits, c => Assert.NotEqual(branch, c.Branch));
        }
    }
}
