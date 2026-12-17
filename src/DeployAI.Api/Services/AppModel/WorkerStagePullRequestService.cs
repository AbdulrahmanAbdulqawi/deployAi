using System.Security.Cryptography;
using System.Text;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services.AppModel;

/// <summary>What <see cref="IWorkerStagePullRequestService.EnsureAsync"/> found or did.</summary>
public enum WorkerStagePullRequestStatus
{
    /// <summary>The file on the base branch already builds every worker stage; nothing was written.</summary>
    AlreadyHasStages,
    /// <summary>A new pull request was opened.</summary>
    Opened,
    /// <summary>DeployAt's pull request is open and already carries the stages; nothing was written.</summary>
    AlreadyOpen,
    /// <summary>DeployAt's open pull request was stale and got one commit on its own branch.</summary>
    Updated,
    /// <summary>Nothing could be done; <see cref="WorkerStagePullRequestResult.Reason"/> says why.</summary>
    CouldNot,
    /// <summary>The file already has a stage, written by the user, under the name of every worker's
    /// stage (plan item 4.11): it is theirs, so nothing is offered and no pull request is opened.
    /// <see cref="WorkerStagePullRequestResult.Reason"/> names the stages.</summary>
    UserOwnsStage
}

/// <param name="Number">The pull request's number, when there is one.</param>
/// <param name="Url">The pull request's page, when there is one.</param>
/// <param name="Reason">Why nothing was done, in words a user can read; set for <see cref="WorkerStagePullRequestStatus.CouldNot"/>
/// and <see cref="WorkerStagePullRequestStatus.UserOwnsStage"/>.</param>
public sealed record WorkerStagePullRequestResult(WorkerStagePullRequestStatus Status, int? Number, string? Url, string? Reason);

/// <summary>
/// Offers worker build stages for a Dockerfile the user wrote as a pull request (plan item 3.34).
/// </summary>
public interface IWorkerStagePullRequestService
{
    /// <summary>
    /// Ensures exactly one open pull request into <paramref name="baseBranch"/> adds
    /// <paramref name="stages"/> to <paramref name="dockerfilePath"/>, unless the file already has them.
    /// Never throws for a GitHub failure: the answer is <see cref="WorkerStagePullRequestStatus.CouldNot"/>.
    /// </summary>
    Task<WorkerStagePullRequestResult> EnsureAsync(
        string githubToken,
        string owner,
        string repo,
        string baseBranch,
        string dockerfilePath,
        IReadOnlyList<DockerfileProcessStages.ProcessStage> stages,
        CancellationToken ct);
}

/// <summary>
/// A Dockerfile without <see cref="GeneratedDockerfile.Marker"/> belongs to the user and is never
/// committed to their branch (plan item 0.1); a worker built from it needs a stage the file does not
/// have (3.31), so the stage is offered as a pull request, per the standing rule that writes into a
/// user's repository prefer a PR. Runs every deploy and is idempotent: the head branch is derived
/// from the path alone, an open PR is updated in place rather than joined by a second one, and a file
/// that already builds the stages gets no write at all.
/// </summary>
public sealed class WorkerStagePullRequestService(IGitHubService gitHub) : IWorkerStagePullRequestService
{
    /// <summary>
    /// The pull request's head branch for one Dockerfile: the prefix plus the first 8 hex characters
    /// of the SHA-256 of its path. Deterministic so every deploy finds the PR the last one opened, and
    /// per path so two Dockerfiles in one repository never share (and fight over) one PR.
    /// </summary>
    public static string HeadBranch(string dockerfilePath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(dockerfilePath ?? string.Empty));
        return GeneratedDeploymentFilePathRules.WorkerStagesBranchPrefix +
               Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    public async Task<WorkerStagePullRequestResult> EnsureAsync(
        string githubToken,
        string owner,
        string repo,
        string baseBranch,
        string dockerfilePath,
        IReadOnlyList<DockerfileProcessStages.ProcessStage> stages,
        CancellationToken ct)
    {
        try
        {
            return await EnsureCoreAsync(githubToken, owner, repo, baseBranch, dockerfilePath, stages, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return CouldNot($"GitHub failed while offering worker stages for {dockerfilePath}: {ex.Message}");
        }
    }

    private async Task<WorkerStagePullRequestResult> EnsureCoreAsync(
        string token,
        string owner,
        string repo,
        string baseBranch,
        string path,
        IReadOnlyList<DockerfileProcessStages.ProcessStage> stages,
        CancellationToken ct)
    {
        if (stages.Count == 0)
        {
            // Removing a section from a user's file is not this item's business; with no worker there
            // is nothing to offer.
            return new WorkerStagePullRequestResult(WorkerStagePullRequestStatus.AlreadyHasStages, null, null, null);
        }

        var head = HeadBranch(path);
        if (!GeneratedDeploymentFilePathRules.IsAllowedPullRequestDockerfileWrite(path, head, baseBranch))
        {
            return CouldNot($"{path} is not a Dockerfile DeployAt may change by pull request into {baseBranch}");
        }

        var file = await gitHub.GetFileMetadataAsync(token, owner, repo, path, baseBranch, ct);
        if (file is null)
        {
            return CouldNot($"{path} could not be read on {baseBranch}: it is missing, or GitHub would not return it");
        }

        var content = file.Content;
        if (GeneratedDockerfile.Classify(content) != DockerfileOwnership.User)
        {
            return CouldNot("the Dockerfile is DeployAt's, so it is regenerated rather than changed by pull request");
        }

        // Plan item 4.11 (owner decision D-D): a stage the user wrote under a worker's stage name is
        // theirs. Apply leaves it out; offering it anyway would add a second stage of that name,
        // which Docker refuses. The worker it belongs to is skipped at deploy and named in the body.
        var userOwned = DockerfileProcessStages.UserOwnedWorkerStageNames(content, stages)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skipped = stages
            .Where(stage => userOwned.Contains(DockerfileProcessStages.StageNameAmong(stages, stage.ServiceName)))
            .OrderBy(stage => stage.ServiceName, StringComparer.Ordinal)
            .ToList();
        var offered = stages.Except(skipped).ToList();
        if (offered.Count == 0)
        {
            return new WorkerStagePullRequestResult(
                WorkerStagePullRequestStatus.UserOwnsStage, null, null,
                $"{path} already has its own stage(s) {string.Join(", ", userOwned.Order(StringComparer.Ordinal))}, which DeployAt leaves as they are");
        }

        var desired = DockerfileProcessStages.Apply(content, stages);
        var stageNames = WorkerStageNames(content, desired);
        if (stageNames.Count == 0)
        {
            // Apply writes no section into a file with no FROM: there is no image to build workers from.
            return CouldNot($"{path} has no FROM line, so there is no image a worker stage could build from");
        }

        // HasStage alone would call a stage with a changed command present; the file is current only
        // when applying the stages would not change it.
        if (string.Equals(desired, content, StringComparison.Ordinal) &&
            offered.All(stage => DockerfileProcessStages.OwnerOf(
                content, DockerfileProcessStages.StageNameAmong(stages, stage.ServiceName)) == DockerfileProcessStages.StageOwner.DeployAt))
        {
            return new WorkerStagePullRequestResult(WorkerStagePullRequestStatus.AlreadyHasStages, null, null, null);
        }

        var workerNames = string.Join(", ", offered.Select(s => s.ServiceName).OrderBy(n => n, StringComparer.Ordinal));
        var stageList = string.Join(", ", stageNames);
        var files = new List<(string Path, string Content)> { (path, desired) };

        // The full head name as the prefix: the lookup is a prefix match, and another Dockerfile's PR
        // shares "deployat/worker-stages-" -- matching on that alone would update the wrong PR.
        var open = await gitHub.FindOpenPullRequestAsync(token, owner, repo, baseBranch, head, ct);
        if (open is not null && string.Equals(open.Head?.Ref, head, StringComparison.Ordinal))
        {
            var onHead = await gitHub.GetFileMetadataAsync(token, owner, repo, path, head, ct);
            if (onHead is not null && string.Equals(onHead.Content, desired, StringComparison.Ordinal))
            {
                return new WorkerStagePullRequestResult(WorkerStagePullRequestStatus.AlreadyOpen, open.Number, open.HtmlUrl, null);
            }

            var updated = await gitHub.CommitChangesAsync(
                token, owner, repo, head,
                $"Update worker build stages in {path}: {stageList}",
                files, [], ct);
            return updated is null
                ? CouldNot($"GitHub refused the update to pull request #{open.Number} on {head}")
                : new WorkerStagePullRequestResult(WorkerStagePullRequestStatus.Updated, open.Number, open.HtmlUrl, null);
        }

        var baseSha = await gitHub.GetBranchHeadShaAsync(token, owner, repo, baseBranch, ct);
        if (string.IsNullOrWhiteSpace(baseSha))
        {
            return CouldNot($"the head of {baseBranch} could not be read");
        }

        // A branch left behind by a closed PR already exists; CreateBranchAsync then fails, and the
        // commit below still lands on it, since it is DeployAt's own branch.
        await gitHub.CreateBranchAsync(token, owner, repo, head, baseSha, ct);

        var commit = await gitHub.CommitChangesAsync(
            token, owner, repo, head,
            $"Add build stage(s) {stageList} to {path} for DeployAt worker(s) {workerNames}",
            files, [], ct);
        if (commit is null)
        {
            return CouldNot($"GitHub refused the commit to {head}");
        }

        var pull = await gitHub.CreatePullRequestAsync(
            token, owner, repo,
            $"Add worker build stages to {path}",
            head, baseBranch,
            Body(path, workerNames, stageList, skipped.Select(stage =>
                (stage.ServiceName, DockerfileProcessStages.StageNameAmong(stages, stage.ServiceName))).ToList()),
            ct);
        return pull is null
            ? CouldNot($"GitHub would not open the pull request from {head} into {baseBranch}")
            : new WorkerStagePullRequestResult(WorkerStagePullRequestStatus.Opened, pull.Number, pull.HtmlUrl, null);
    }

    /// <summary>The worker stage names <paramref name="desired"/> has that the file without DeployAt's
    /// section would not, in file order.</summary>
    private static IReadOnlyList<string> WorkerStageNames(string content, string desired)
    {
        var userStages = DockerfileProcessStages.StageNames(DockerfileProcessStages.Apply(content, []))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return DockerfileProcessStages.StageNames(desired)
            .Where(name => !userStages.Contains(name) &&
                           !string.Equals(name, DockerfileProcessStages.AppStageName, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static string Body(
        string path, string workerNames, string stageList, IReadOnlyList<(string Worker, string Stage)> skipped) =>
        $"""
        DeployAt runs your worker process(es) ({workerNames}) as their own applications on Coolify. Coolify builds
        each worker from its own stage of `{path}`, so this pull request adds one stage per worker: {stageList}.

        Each stage starts from your app's image and changes only the command that runs. Your web app is not
        affected: a build without a target still produces the same image, because the file still ends with a
        stage built from your app's stage.

        Until this pull request is merged, the worker is not deployed. Nothing else in `{path}` is changed,
        apart from naming your last stage when it had no name, so the worker stages can start from it.
        """ + string.Concat(skipped.Select(s =>
            $"\n\nThe worker '{s.Worker}' is not in this pull request: `{path}` already has its own stage named '{s.Stage}', "
            + "so DeployAt left it as it is and does not deploy that worker. Rename or remove that stage to let DeployAt add the worker's own."));

    private static WorkerStagePullRequestResult CouldNot(string reason) =>
        new(WorkerStagePullRequestStatus.CouldNot, null, null, reason);
}
