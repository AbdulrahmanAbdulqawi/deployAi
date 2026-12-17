using DeployAI.Core.Exceptions;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services;

/// <summary>Creates/removes the actual GitHub webhook on a repo when a project's auto-deploy or preview setting is toggled.</summary>
public interface IGitHubWebhookRegistrationService
{
    /// <summary>Registers or deregisters the repo's GitHub webhook to match the desired auto-deploy state.</summary>
    Task SetAutoDeployAsync(Project project, bool enabled, CancellationToken cancellationToken);

    /// <summary>
    /// Turns pull-request previews on or off for the project (plan item 5.4), making sure the repository webhook
    /// delivers pull requests while they are on: one is created when there is none, and an existing one made for
    /// pushes alone is updated. The webhook is removed only when neither previews nor auto-deploy need it.
    /// </summary>
    Task SetPreviewsAsync(Project project, bool enabled, CancellationToken cancellationToken);
}

public sealed class GitHubWebhookRegistrationService : IGitHubWebhookRegistrationService
{
    /// <summary>What every webhook DeployAt keeps on a repository delivers: pushes for auto-deploy, pull requests for previews.</summary>
    internal static readonly IReadOnlyList<string> WebhookEvents = ["push", "pull_request"];

    private readonly DeployAIDbContext _db;
    private readonly IGitHubService _gitHubService;
    private readonly IEncryptionService _encryption;
    private readonly AppOptions _appOptions;
    private readonly GitHubOptions _gitHubOptions;

    public GitHubWebhookRegistrationService(
        DeployAIDbContext db,
        IGitHubService gitHubService,
        IEncryptionService encryption,
        IOptions<AppOptions> appOptions,
        IOptions<GitHubOptions> gitHubOptions)
    {
        _db = db;
        _gitHubService = gitHubService;
        _encryption = encryption;
        _appOptions = appOptions.Value;
        _gitHubOptions = gitHubOptions.Value;
    }

    public async Task SetPreviewsAsync(Project project, bool enabled, CancellationToken cancellationToken)
    {
        if (enabled == project.PreviewsEnabled)
        {
            return;
        }

        var (owner, repo) = SplitRepository(project);
        RequireWebhookSecret("Pull request previews");
        var token = await ReadTokenAsync(project, cancellationToken);

        if (enabled)
        {
            if (project.GitHubWebhookId is long existing)
            {
                // A hook auto-deploy made before previews existed delivers pushes alone; GitHub would
                // never send it a pull request, so it is widened in place rather than trusted as it is.
                await _gitHubService.UpdateRepoWebhookEventsAsync(token, owner, repo, existing, WebhookEvents, cancellationToken);
            }
            else
            {
                project.GitHubWebhookId = await CreateWebhookAsync(token, owner, repo, cancellationToken);
            }

            project.PreviewsEnabled = true;
            return;
        }

        if (!project.AutoDeployEnabled)
        {
            await DeleteWebhookAsync(project, token, owner, repo, cancellationToken);
        }

        project.PreviewsEnabled = false;
    }

    public async Task SetAutoDeployAsync(Project project, bool enabled, CancellationToken cancellationToken)
    {
        if (enabled == project.AutoDeployEnabled)
        {
            return;
        }

        var (owner, repo) = SplitRepository(project);
        RequireWebhookSecret("Auto-deploy");
        var token = await ReadTokenAsync(project, cancellationToken);

        if (enabled)
        {
            project.GitHubWebhookId ??= await CreateWebhookAsync(token, owner, repo, cancellationToken);
            project.AutoDeployEnabled = true;
            return;
        }

        // Previews read pull requests off the same hook; turning auto-deploy off must not silence them.
        if (!project.PreviewsEnabled)
        {
            await DeleteWebhookAsync(project, token, owner, repo, cancellationToken);
        }

        project.AutoDeployEnabled = false;
    }

    private static (string Owner, string Repo) SplitRepository(Project project)
    {
        var repoParts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (repoParts.Length != 2)
        {
            throw new DeployAIException("invalid_repository", "Invalid GitHub repository name.");
        }

        return (repoParts[0], repoParts[1]);
    }

    private void RequireWebhookSecret(string feature)
    {
        if (string.IsNullOrWhiteSpace(_gitHubOptions.WebhookSecret))
        {
            throw new DeployAIException(
                "webhook_not_configured",
                $"{feature} is not available until GitHub:WebhookSecret is configured on the API.");
        }
    }

    private async Task<string> ReadTokenAsync(Project project, CancellationToken cancellationToken)
    {
        var user = await _db.Users.FirstAsync(u => u.Id == project.UserId, cancellationToken);
        return _encryption.Decrypt(user.GitHubTokenEncrypted);
    }

    private Task<long> CreateWebhookAsync(string token, string owner, string repo, CancellationToken cancellationToken) =>
        _gitHubService.CreateRepoWebhookAsync(
            token,
            owner,
            repo,
            $"{_appOptions.ApiUrl.TrimEnd('/')}/api/webhooks/github",
            _gitHubOptions.WebhookSecret,
            cancellationToken);

    private async Task DeleteWebhookAsync(Project project, string token, string owner, string repo, CancellationToken cancellationToken)
    {
        if (project.GitHubWebhookId is long hookId)
        {
            await _gitHubService.DeleteRepoWebhookAsync(token, owner, repo, hookId, cancellationToken);
            project.GitHubWebhookId = null;
        }
    }
}
