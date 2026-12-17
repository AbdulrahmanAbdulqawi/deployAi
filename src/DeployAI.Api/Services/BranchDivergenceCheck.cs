using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services;

/// <summary>
/// Compares the branch about to be deployed with the repository's default branch, and the default branch with
/// the version live now (plan item 5.2; standing rule "detect divergence before deploying").
/// </summary>
public interface IBranchDivergenceCheck
{
    /// <summary>
    /// The comparison for <paramref name="branch"/> of <paramref name="owner"/>/<paramref name="repo"/>. Never
    /// throws for a GitHub failure: that is <see cref="BranchDivergenceKind.CouldNotCompare"/>.
    /// </summary>
    Task<BranchDivergence> CheckAsync(
        Guid projectId, string accessToken, string owner, string repo, string branch, CancellationToken cancellationToken);

    /// <summary>The same comparison for the branch a project publishes from, with its owner's GitHub token.</summary>
    Task<BranchDivergence> CheckProjectAsync(Guid projectId, Guid userId, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IBranchDivergenceCheck"/>
/// <remarks>
/// Two questions, each one GitHub compare. A branch that is not the default branch: how far is it from the
/// default branch — a deploy of it silently leaves out what was merged there, and lets two lineages drift until
/// the same feature is built twice. The default branch: is it behind the commit DeployAt last put live — a
/// force-push or a reset would otherwise quietly publish an older version. Every failure to answer either is
/// <see cref="BranchDivergenceKind.CouldNotCompare"/> with its reason, so a blind check never reads as clean.
/// </remarks>
internal sealed class BranchDivergenceCheck(DeployAIDbContext db, IGitHubService gitHub, IEncryptionService encryption)
    : IBranchDivergenceCheck
{
    public async Task<BranchDivergence> CheckAsync(
        Guid projectId, string accessToken, string owner, string repo, string branch, CancellationToken cancellationToken)
    {
        GitHubRepo? repository;
        try
        {
            repository = await gitHub.GetRepositoryAsync(accessToken, owner, repo, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            repository = null;
        }

        if (repository is null || string.IsNullOrWhiteSpace(repository.DefaultBranch))
        {
            return BranchDivergence.CouldNotCompare(branch, BranchDivergence.UnknownDefaultBranch, "GitHub would not describe the repository");
        }

        var defaultBranch = repository.DefaultBranch;
        if (!string.Equals(branch, defaultBranch, StringComparison.Ordinal))
        {
            var compared = await gitHub.CompareCommitsAsync(accessToken, owner, repo, defaultBranch, branch, cancellationToken);
            if (!compared.Compared)
            {
                return BranchDivergence.CouldNotCompare(branch, defaultBranch, compared.FailureReason ?? "GitHub did not say why");
            }

            return compared.AheadBy == 0 && compared.BehindBy == 0
                ? BranchDivergence.None
                : BranchDivergence.Diverged(branch, defaultBranch, compared.AheadBy, compared.BehindBy);
        }

        var liveSha = await db.Deployments
            .Where(d => d.ProjectId == projectId && d.Status == DeploymentStatuses.Success && d.GitCommitSha != null)
            .OrderByDescending(d => d.CompletedAt ?? d.CreatedAt)
            .Select(d => d.GitCommitSha)
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(liveSha))
        {
            return BranchDivergence.None;
        }

        var againstLive = await gitHub.CompareCommitsAsync(accessToken, owner, repo, liveSha, branch, cancellationToken);
        if (!againstLive.Compared)
        {
            return BranchDivergence.CouldNotCompare(
                branch, BranchDivergence.LiveVersion(liveSha), againstLive.FailureReason ?? "GitHub did not say why");
        }

        return againstLive.BehindBy > 0 ? BranchDivergence.BehindLive(branch, liveSha, againstLive.BehindBy) : BranchDivergence.None;
    }

    public async Task<BranchDivergence> CheckProjectAsync(Guid projectId, Guid userId, CancellationToken cancellationToken)
    {
        var project = await db.Projects
            .Include(p => p.User)
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken)
            ?? throw new DeployAIException("project_not_found", "We couldn't find that app.");
        var branch = string.IsNullOrWhiteSpace(project.DefaultBranch) ? "main" : project.DefaultBranch;
        var repo = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (repo.Length != 2)
        {
            return BranchDivergence.CouldNotCompare(branch, BranchDivergence.UnknownDefaultBranch, "this app is not linked to a GitHub repository");
        }

        string token;
        try
        {
            token = encryption.Decrypt(project.User.GitHubTokenEncrypted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BranchDivergence.CouldNotCompare(branch, BranchDivergence.UnknownDefaultBranch, "DeployAt could not read your GitHub connection");
        }

        return await CheckAsync(projectId, token, repo[0], repo[1], branch, cancellationToken);
    }
}
