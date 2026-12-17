using System.Text.Json;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Previews;

/// <summary>Turns a GitHub <c>pull_request</c> delivery into a preview environment (plan item 5.4).</summary>
public interface IPullRequestPreviewHandler
{
    /// <summary>
    /// Verifies the delivery's signature, then for every project on the repository that asked for previews:
    /// opened, reopened or synchronize ensures the pull request's preview environment and queues its deploy;
    /// closed (merged or not) marks it for teardown. A pull request from a fork is refused with the reason.
    /// </summary>
    Task HandleAsync(string payload, string? signatureHeader, CancellationToken cancellationToken);
}

public sealed class PullRequestPreviewHandler(
    DeployAIDbContext db,
    IBackgroundJobClient jobs,
    IOptions<GitHubOptions> gitHubOptions,
    TimeProvider time,
    ILogger<PullRequestPreviewHandler> logger) : IPullRequestPreviewHandler
{
    /// <summary>Why a pull request from a fork gets no preview.</summary>
    public const string ForkRefusedReason =
        "Not previewed: this pull request comes from a fork. A preview runs on your server with your app's settings, "
        + "so DeployAt only builds pull requests whose branch is in this repository.";

    private static readonly string[] BuildActions = ["opened", "reopened", "synchronize"];

    public async Task HandleAsync(string payload, string? signatureHeader, CancellationToken cancellationToken)
    {
        var secret = gitHubOptions.Value.WebhookSecret;
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new DeployAIException("webhook_not_configured", "GitHub webhooks are not configured.");
        }

        if (!GitHubWebhookHandler.VerifySignature(payload, signatureHeader, secret))
        {
            throw new DeployAIException("invalid_signature", "Webhook signature verification failed.");
        }

        if (Read(payload) is not { } pullRequest)
        {
            return;
        }

        var builds = BuildActions.Contains(pullRequest.Action, StringComparer.OrdinalIgnoreCase);
        var closes = string.Equals(pullRequest.Action, "closed", StringComparison.OrdinalIgnoreCase);
        if (!builds && !closes)
        {
            return;
        }

        var repository = pullRequest.Repository.ToLowerInvariant();
        var projects = await db.Projects
            .Where(p => p.PreviewsEnabled && p.GitHubRepoFullName.ToLower() == repository)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);

        var now = time.GetUtcNow();
        var name = PreviewEnvironments.EnvironmentName(pullRequest.Number);
        var queue = new List<(Guid EnvironmentId, string HeadSha)>();
        var teardowns = new List<Guid>();
        foreach (var projectId in projects)
        {
            var environment = await db.Environments
                .SingleOrDefaultAsync(e => e.ProjectId == projectId && e.Name == name, cancellationToken);

            if (closes)
            {
                // Merged or not, the preview has nothing left to show. The teardown job removes what
                // has expired; a pull request reopened before then brings the same environment back.
                if (environment is { Kind: DeployEnvironment.PreviewKind })
                {
                    environment.ExpiresAt = now;
                    environment.UpdatedAt = now;
                    teardowns.Add(environment.Id);
                }

                continue;
            }

            if (environment is null)
            {
                environment = new DeployEnvironment
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    Name = name,
                    Kind = DeployEnvironment.PreviewKind,
                    CoolifyEnvironmentName = name,
                    PullRequestNumber = pullRequest.Number,
                    CreatedAt = now
                };
                db.Environments.Add(environment);
            }
            else if (environment.Kind != DeployEnvironment.PreviewKind)
            {
                // A user's own environment that happens to be called pr-<n> is never taken over.
                logger.LogWarning(
                    "Project {ProjectId} has a {Kind} environment named {Name}; pull request #{Number} gets no preview.",
                    projectId, environment.Kind, name, pullRequest.Number);
                continue;
            }

            environment.HeadBranch = pullRequest.HeadBranch;
            environment.HeadSha = pullRequest.HeadSha;
            environment.ExpiresAt = PreviewEnvironments.ExpiresAt(now);
            environment.RemovedAt = null;
            environment.UpdatedAt = now;

            if (pullRequest.IsFork)
            {
                // A fork's code would run on the user's server with the user's settings: refused,
                // and recorded so the environments panel can say why there is no preview.
                environment.State = DeployEnvironment.RefusedState;
                environment.StateReason = ForkRefusedReason;
                continue;
            }

            environment.State = DeployEnvironment.ActiveState;
            environment.StateReason = null;
            queue.Add((environment.Id, pullRequest.HeadSha));
        }

        await db.SaveChangesAsync(cancellationToken);

        // Queued only once the environment row is saved: the job reads it back, and drops itself when a
        // newer push has moved the head on.
        foreach (var (environmentId, headSha) in queue)
        {
            jobs.Enqueue<PreviewDeployJob>(job => job.RunAsync(environmentId, headSha, CancellationToken.None));
        }

        // A closed pull request's preview goes now rather than at the next hourly sweep (plan 5.7); the
        // sweep still retries whatever this run could not confirm gone.
        foreach (var environmentId in teardowns)
        {
            jobs.Enqueue<PreviewTeardownJob>(job => job.RunForEnvironmentAsync(environmentId));
        }
    }

    private sealed record PullRequestDelivery(
        string Action, int Number, string Repository, string HeadBranch, string HeadSha, bool IsFork);

    private static PullRequestDelivery? Read(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (!root.TryGetProperty("pull_request", out var pr) || pr.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var action = String(root, "action");
        var repository = root.TryGetProperty("repository", out var repo) ? String(repo, "full_name") : null;
        var number = root.TryGetProperty("number", out var n) && n.TryGetInt32(out var parsed)
            ? parsed
            : pr.TryGetProperty("number", out var pn) && pn.TryGetInt32(out var prParsed) ? prParsed : 0;
        if (string.IsNullOrWhiteSpace(action) || string.IsNullOrWhiteSpace(repository) || number <= 0 ||
            !pr.TryGetProperty("head", out var head) || head.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var headBranch = String(head, "ref");
        var headSha = String(head, "sha");
        if (string.IsNullOrWhiteSpace(headBranch) || string.IsNullOrWhiteSpace(headSha))
        {
            return null;
        }

        // A head repository GitHub reports as null is a fork that was deleted: still not this repository.
        var headRepository = head.TryGetProperty("repo", out var headRepo) && headRepo.ValueKind == JsonValueKind.Object
            ? String(headRepo, "full_name")
            : null;
        var isFork = !string.Equals(headRepository, repository, StringComparison.OrdinalIgnoreCase);

        return new PullRequestDelivery(action, number, repository, headBranch, headSha, isFork);
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
