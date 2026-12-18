using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Email;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services;

/// <summary>Emails the project owner when a deployment finishes, honoring their notification preferences (success/failure).</summary>
public interface IDeploymentNotificationService
{
    /// <summary>Sends a completion email for a deployment if the owner's preferences call for one at this outcome.</summary>
    Task NotifyDeploymentCompletedAsync(Guid deploymentId, CancellationToken cancellationToken);
}

public sealed class DeploymentNotificationService : IDeploymentNotificationService
{
    private readonly DeployAIDbContext _db;
    private readonly IEmailSender _emailSender;
    private readonly AppOptions _appOptions;

    public DeploymentNotificationService(
        DeployAIDbContext db,
        IEmailSender emailSender,
        IOptions<AppOptions> appOptions)
    {
        _db = db;
        _emailSender = emailSender;
        _appOptions = appOptions.Value;
    }

    public async Task NotifyDeploymentCompletedAsync(Guid deploymentId, CancellationToken cancellationToken)
    {
        var deployment = await _db.Deployments
            .AsNoTracking()
            .Include(d => d.Project)
            .ThenInclude(p => p.User)
            .FirstOrDefaultAsync(d => d.Id == deploymentId, cancellationToken);

        if (deployment?.Project.User is null)
        {
            return;
        }

        // A push that changed nothing any service builds from (plan item 3.46) published nothing; it would
        // otherwise fall to the failure branch and email "publish skipped" for every docs commit.
        // Plan item 4.30 (owner decision D-C): a deployment waiting on the user's merge is not a failure
        // either, and fell to the same branch ("publish waiting_for_you" as a failure email). Whether it
        // deserves an email of its own is not decided; until it is, it sends none.
        // A deployment that only needs settings the app named is not a failure either: the deploy page and
        // Settings already say which, and a failure email would send the user looking at their code.
        // Nor is a cancelled one: the person stopped it, or a newer publish took its place and sends its own.
        if (deployment.Status is DeploymentStatuses.Skipped or DeploymentStatuses.WaitingForYou
            or DeploymentStatuses.NeedsSettings or DeploymentStatuses.Cancelled)
        {
            return;
        }

        var prefs = await _db.NotificationPreferences
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == deployment.Project.UserId, cancellationToken);

        var emailOnSuccess = prefs?.EmailOnSuccess ?? true;
        var emailOnFailure = prefs?.EmailOnFailure ?? true;
        var isSuccess = deployment.Status == DeploymentStatuses.Success;

        if (isSuccess && !emailOnSuccess)
        {
            return;
        }

        if (!isSuccess && !emailOnFailure)
        {
            return;
        }

        var email = deployment.Project.User.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            return;
        }

        var name = deployment.Project.Name;
        var (subject, what, link) = deployment.Status switch
        {
            DeploymentStatuses.Success => (
                $"{name} is live",
                "Every part of it was published.",
                "See it"),
            DeploymentStatuses.Partial => (
                $"{name}: only part of it was published",
                "Some parts went live and some did not.",
                "See which part, and what to do next"),
            _ => (
                $"{name}: publishing failed",
                "The new version did not go live.",
                "See what went wrong, and what to do next")
        };

        var body =
            $"""
            {what}

            Branch: {deployment.Branch}

            {link}: {_appOptions.FrontendUrl.TrimEnd('/')}/projects/{deployment.ProjectId}/deploy/{deployment.Id}

            You can choose which emails you get: {_appOptions.FrontendUrl.TrimEnd('/')}/settings/notifications
            """;

        await _emailSender.SendAsync(email, subject, body, cancellationToken);
    }
}
