using System.Text.Json;
using System.Text.Json.Nodes;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services;

/// <summary>Implements deployment setup file generation/PR/merge/branch-adoption, delegating actual file generation to <see cref="IDeploymentFileGeneratorSelector"/>.</summary>
public sealed class DeploymentSetupService : IDeploymentSetupService
{
    private readonly DeployAIDbContext _db;
    private readonly IGitHubService _gitHubService;
    private readonly IDeploymentReadinessService _readinessService;
    private readonly IDeploymentFileGeneratorSelector _generatorSelector;
    private readonly IFrontendEnvironmentWiringService _environmentWiring;
    private readonly IEncryptionService _encryption;
    private readonly IProjectBranchDeployService _branchDeployService;

    public DeploymentSetupService(
        DeployAIDbContext db,
        IGitHubService gitHubService,
        IDeploymentReadinessService readinessService,
        IDeploymentFileGeneratorSelector generatorSelector,
        IFrontendEnvironmentWiringService environmentWiring,
        IEncryptionService encryption,
        IProjectBranchDeployService branchDeployService)
    {
        _db = db;
        _gitHubService = gitHubService;
        _readinessService = readinessService;
        _generatorSelector = generatorSelector;
        _environmentWiring = environmentWiring;
        _encryption = encryption;
        _branchDeployService = branchDeployService;
    }

    /// <summary>
    /// Every branch this service opens starts with this. Shared rather than written twice, because
    /// finding the pull request again is a search for exactly what creating it produced.
    /// </summary>
    internal const string SetupBranchPrefix = "deployai/setup-";

    /// <summary>
    /// The setup pull request this repository already has open, if any.
    /// </summary>
    /// <remarks>
    /// DeployAI opens the pull request and then offered to merge it only while the page that
    /// opened it stayed loaded. After a refresh the state was gone and the only way to merge was
    /// GitHub — which is the manual step the whole flow exists to remove, reached by pressing F5.
    /// Regenerating instead of merging is worse: it opens a second pull request for the same work.
    /// </remarks>
    public async Task<PendingDeploymentSetup?> FindPendingSetupAsync(
        Guid userId,
        string owner,
        string repo,
        string baseBranch,
        CancellationToken cancellationToken)
    {
        var token = await GetGitHubTokenAsync(userId, cancellationToken);
        var pull = await _gitHubService.FindOpenPullRequestAsync(
            token, owner, repo, baseBranch, SetupBranchPrefix, cancellationToken);

        return pull is null
            ? null
            : new PendingDeploymentSetup(pull.Head.Ref, pull.Number, pull.HtmlUrl);
    }

    public async Task<DeploymentSetupResult> GenerateSetupBranchAsync(
        Guid userId,
        string owner,
        string repo,
        DeploymentSetupRequest request,
        Func<string, Task>? reportActivity,
        CancellationToken cancellationToken)
    {
        var token = await GetGitHubTokenAsync(userId, cancellationToken);
        var singleOriginCompose = SplitOriginDetection.PlanUsesSingleOriginCompose(request.Parts);
        await ReportActivityAsync(
            reportActivity,
            singleOriginCompose
                ? "Scanning repository for single-origin compose readiness…"
                : "Scanning repository for split-origin readiness…");
        var readiness = await _readinessService.ScanRepositoryAsync(
            token,
            owner,
            repo,
            request.GitRef,
            request.Parts,
            cancellationToken);

        var missing = readiness.MissingFiles
            .Where(file => file.Severity == DeploymentFileSeverity.Blocking ||
                           file.Severity == DeploymentFileSeverity.Recommended)
            .ToArray();
        if (missing.Length == 0 && request.ForceRegenerate)
        {
            missing = singleOriginCompose
                ? SingleOriginComposeReadinessEvaluator.BuildRegenerationTargets(request.Parts).ToArray()
                : SplitOriginReadinessEvaluator.BuildRegenerationTargets(request.Parts).ToArray();
        }

        if (missing.Length == 0)
        {
            throw new DeployAIException(
                "setup_not_needed",
                singleOriginCompose
                    ? "Repository already has the compose, Dockerfile, and nginx files this deployment needs."
                    : "Repository already has required split-origin deployment files.");
        }

        var selection = await _generatorSelector.SelectAsync(request.Parts, request.UseAi, reportActivity);
        await PersistAiPreferenceAsync(userId, request, selection.Mode, cancellationToken);

        await ReportActivityAsync(
            reportActivity,
            selection.Mode switch
            {
                DeploymentFileGeneratorSelector.AiMode =>
                    $"Found {missing.Length} deployment target(s) for Claude to generate or fix.",
                DeploymentFileGeneratorSelector.GraphMode =>
                    $"Found {missing.Length} deployment target(s) to generate from the repository's structure.",
                _ => $"Found {missing.Length} deployment target(s) to generate from built-in templates."
            });

        // A file readiness already corrected is committed as it wrote it (Applyat, 2026-12-10: a Dockerfile
        // DeployAt generated on .NET 8 while global.json pinned 10). A template would hand back its own file
        // and lose what the original generator put there; Claude would cost a call for a known answer.
        var corrected = missing
            .Where(file => file.Replacement is not null)
            .Select(file => new GeneratedDeploymentFile(file.Path, file.Replacement!))
            .ToList();
        var toGenerate = missing.Where(file => file.Replacement is null).ToArray();
        var generated = toGenerate.Length == 0
            ? []
            : await selection.Generator.GenerateMissingFilesAsync(
                owner,
                repo,
                request.GitRef,
                token,
                request.Parts,
                toGenerate,
                reportActivity,
                cancellationToken);
        generated = [.. corrected, .. generated];
        if (generated.Count == 0)
        {
            throw new DeployAIException("setup_generation_failed", "Could not generate deployment files.");
        }

        // "Found 5 targets" then committing 3 is a report of success that is missing two files, and
        // both places that drop one do it with a bare `continue`. Mirqab's run lost exactly the file
        // the deployment could not proceed without, and the only trace was a count nobody compared.
        var unsatisfied = missing
            .Select(file => file.Path)
            .Except(generated.Select(file => file.Path), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (unsatisfied.Length > 0)
        {
            await ReportActivityAsync(
                reportActivity,
                $"No template could produce {string.Join(", ", unsatisfied)} — not included.");
        }

        var baseSha = readiness.CommitSha ??
            await _gitHubService.GetBranchHeadShaAsync(token, owner, repo, request.GitRef, cancellationToken);
        if (string.IsNullOrWhiteSpace(baseSha))
        {
            throw new DeployAIException("github_ref_unavailable", "Could not resolve the Git reference for setup.");
        }

        var branchName = $"{SetupBranchPrefix}{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}";
        await ReportActivityAsync(reportActivity, "Creating setup branch on GitHub…");
        string? createdBranch = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var candidate = attempt == 0 ? branchName : $"{branchName}-{attempt}";
            createdBranch = await _gitHubService.CreateBranchAsync(token, owner, repo, candidate, baseSha, cancellationToken);
            if (!string.IsNullOrWhiteSpace(createdBranch))
            {
                branchName = candidate;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(createdBranch))
        {
            throw new DeployAIException("setup_branch_failed", "Could not create a setup branch.");
        }

        await ReportActivityAsync(reportActivity, $"Committing {generated.Count} file(s) to {branchName}…");
        var setupMessaging = BuildSetupMessaging(request.Parts);
        var commitSha = await _gitHubService.CommitFilesAsync(
            token,
            owner,
            repo,
            branchName,
            setupMessaging.CommitMessage,
            generated.Select(file => (file.Path, file.Content)).ToArray(),
            cancellationToken);

        if (string.IsNullOrWhiteSpace(commitSha))
        {
            throw new DeployAIException("setup_commit_failed", "Could not commit generated deployment files.");
        }

        var defaultBranch = await ResolveDefaultBranchAsync(token, owner, repo, request.GitRef, cancellationToken);
        await ReportActivityAsync(reportActivity, "Opening pull request…");
        var pullRequest = await _gitHubService.CreatePullRequestAsync(
            token,
            owner,
            repo,
            setupMessaging.PullRequestTitle,
            branchName,
            defaultBranch,
            setupMessaging.PullRequestBody,
            cancellationToken);

        if (pullRequest is null)
        {
            throw new DeployAIException("setup_pr_failed", "Could not open a pull request for the setup branch.");
        }

        return new DeploymentSetupResult(
            branchName,
            pullRequest.Number,
            pullRequest.HtmlUrl,
            generated.Select(file => file.Path).ToArray());
    }

    private static Task ReportActivityAsync(Func<string, Task>? reportActivity, string message) =>
        reportActivity is null ? Task.CompletedTask : reportActivity(message);

    private static SetupPullRequestMessaging BuildSetupMessaging(IReadOnlyList<DeploymentPlanPart> parts)
    {
        var website = SplitOriginDetection.FindWebsitePart(parts);
        var server = SplitOriginDetection.FindServerPart(parts);
        if (SplitOriginDetection.IsCoolifyFullStack(website?.ProviderName, server?.ProviderName))
        {
            return new SetupPullRequestMessaging(
                "DeployAt: add Coolify full-stack deployment files",
                "DeployAt: Coolify full-stack deployment setup",
                "Adds write-api-env.mjs, api-base interceptor, CORS (FRONTEND_URL / AllowedOrigins), health endpoint, and deployment docs for Coolify website + API apps.");
        }

        return new SetupPullRequestMessaging(
            "DeployAt: add split-origin deployment files for Vercel + Railway",
            "DeployAt: split-origin deployment setup",
            "Adds SPA-only vercel.json, write-api-env.mjs, api-base interceptor, CORS, and health endpoint for Vercel + Railway split-origin deployment.");
    }

    private sealed record SetupPullRequestMessaging(
        string CommitMessage,
        string PullRequestTitle,
        string PullRequestBody);

    public async Task<DeploymentSetupMergeResult> MergeSetupPullRequestAsync(
        Guid userId,
        string owner,
        string repo,
        int pullRequestNumber,
        Guid? projectId,
        CancellationToken cancellationToken)
    {
        var token = await GetGitHubTokenAsync(userId, cancellationToken);
        var merged = await _gitHubService.MergePullRequestAsync(
            token,
            owner,
            repo,
            pullRequestNumber,
            "DeployAt: merge split-origin deployment setup",
            cancellationToken);

        if (!merged)
        {
            throw new DeployAIException("setup_merge_failed", "Could not merge the setup pull request.");
        }

        if (projectId is null)
        {
            return new DeploymentSetupMergeResult(
                true,
                "skipped",
                "No project context was provided for environment sync.",
                [],
                []);
        }

        var projectExists = await _db.Projects.AnyAsync(
            p => p.Id == projectId.Value && p.UserId == userId,
            cancellationToken);
        if (!projectExists)
        {
            return new DeploymentSetupMergeResult(
                true,
                "skipped",
                "Project not found for environment sync.",
                [],
                []);
        }

        var syncResult = await _environmentWiring.SyncCrossProviderEnvironmentAsync(
            projectId.Value,
            new EnvironmentSyncOptions(
                RedeployRailwayAfterUpdate: false,
                RedeployVercelAfterUpdate: false,
                EnsureWebsiteWiring: false,
                ApplyVercelEnv: true,
                ApplyRailwayEnv: true,
                RunVerification: false,
                Source: "deployment-setup"),
            cancellationToken);

        if (syncResult.Skipped)
        {
            return new DeploymentSetupMergeResult(
                true,
                "pending",
                syncResult.SkipReason ?? "Deploy URLs are not available yet. Environment variables will sync after the first successful deploy.",
                [],
                []);
        }

        return new DeploymentSetupMergeResult(
            true,
            syncResult.Success ? "completed" : "pending",
            syncResult.Success ? null : "Environment sync did not complete successfully.",
            syncResult.RailwayKeysApplied,
            syncResult.VercelKeysApplied);
    }

    public Task UseSetupBranchAsync(
        Guid userId,
        Guid projectId,
        string branch,
        CancellationToken cancellationToken) =>
        _branchDeployService.UseBranchAndDeployAsync(
            userId,
            projectId,
            branch,
            triggerFullDeploy: false,
            cancellationToken);

    public async Task<bool?> GetAiSetupPreferenceAsync(
        Guid userId,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var project = await _db.Projects.FirstOrDefaultAsync(
            p => p.Id == projectId && p.UserId == userId,
            cancellationToken);
        if (project is null)
        {
            throw new DeployAIException("project_not_found", "We couldn't find that app.");
        }

        var state = ParseSetupState(project.DeploymentSetupJson);
        return state["aiSetupEnabled"]?.GetValue<bool>();
    }

    public async Task SetAiSetupPreferenceAsync(
        Guid userId,
        Guid projectId,
        bool enabled,
        CancellationToken cancellationToken)
    {
        var project = await _db.Projects.FirstOrDefaultAsync(
            p => p.Id == projectId && p.UserId == userId,
            cancellationToken);
        if (project is null)
        {
            throw new DeployAIException("project_not_found", "We couldn't find that app.");
        }

        var state = ParseSetupState(project.DeploymentSetupJson);
        state["aiSetupEnabled"] = enabled;
        project.DeploymentSetupJson = state.ToJsonString();
        project.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task PersistAiPreferenceAsync(
        Guid userId,
        DeploymentSetupRequest request,
        string mode,
        CancellationToken cancellationToken)
    {
        // Only remember an explicit user choice, not a fallback outcome.
        if (request.ProjectId is not { } projectId || request.UseAi is not { } useAi)
        {
            return;
        }

        _ = mode;
        await SetAiSetupPreferenceAsync(userId, projectId, useAi, cancellationToken);
    }

    private static JsonObject ParseSetupState(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(json)?.AsObject() ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private async Task<string> GetGitHubTokenAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await _db.Users.FirstAsync(u => u.Id == userId, cancellationToken);
        return _encryption.Decrypt(user.GitHubTokenEncrypted);
    }

    private async Task<string> ResolveDefaultBranchAsync(
        string token,
        string owner,
        string repo,
        string gitRef,
        CancellationToken cancellationToken)
    {
        if (!gitRef.Contains('/', StringComparison.Ordinal))
        {
            return gitRef;
        }

        var repository = await _gitHubService.GetRepositoryAsync(token, owner, repo, cancellationToken);
        return string.IsNullOrWhiteSpace(repository?.DefaultBranch) ? "main" : repository.DefaultBranch;
    }
}
