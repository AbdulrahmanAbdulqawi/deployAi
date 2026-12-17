using System.Text;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Infrastructure.Email;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Platform;

/// <summary>Tells DeployAt's operator about a platform finding that changed.</summary>
public interface IPlatformOperatorAlerts
{
    Task AlertAsync(Guid projectId, IReadOnlyList<CheckTransition> transitions, CancellationToken cancellationToken);
}

/// <summary>
/// Emails <c>Platform__OperatorEmail</c> when an operator-only check changes its mind (plan item 6.8: the
/// isolation check). The edge is decided by the same ledger every check uses, so a breach that stays
/// broken is one email, not one an hour.
/// </summary>
/// <remarks>
/// With no address configured the alert is logged at error level and the finding stays in the project's
/// check history; nobody else is emailed in the operator's place — the user whose app ran the probe can do
/// nothing about it, and the detail names another user's resource.
/// </remarks>
public sealed class PlatformOperatorAlerts : IPlatformOperatorAlerts
{
    private readonly DeployAIDbContext _db;
    private readonly IEmailSender _emailSender;
    private readonly PlatformOptions _platform;
    private readonly ILogger<PlatformOperatorAlerts> _logger;

    public PlatformOperatorAlerts(
        DeployAIDbContext db,
        IEmailSender emailSender,
        IOptions<PlatformOptions> platform,
        ILogger<PlatformOperatorAlerts> logger)
    {
        _db = db;
        _emailSender = emailSender;
        _platform = platform.Value;
        _logger = logger;
    }

    public async Task AlertAsync(
        Guid projectId,
        IReadOnlyList<CheckTransition> transitions,
        CancellationToken cancellationToken)
    {
        if (transitions.Count == 0)
        {
            return;
        }

        var projectName = await _db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.Name)
            .FirstOrDefaultAsync(cancellationToken) ?? projectId.ToString();

        var (subject, body) = Compose(projectName, projectId, transitions);

        if (string.IsNullOrWhiteSpace(_platform.OperatorEmail))
        {
            _logger.LogError(
                "Platform alert with no {Key} configured; recorded in project {ProjectId}'s check history only. {Subject}\n{Body}",
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.OperatorEmail)}", projectId, subject, body);
            return;
        }

        try
        {
            await _emailSender.SendAsync(_platform.OperatorEmail.Trim(), subject, body, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not email the platform alert for project {ProjectId}. {Subject}\n{Body}",
                projectId, subject, body);
        }
    }

    private static (string Subject, string Body) Compose(
        string projectName,
        Guid projectId,
        IReadOnlyList<CheckTransition> transitions)
    {
        var worst = transitions.Any(t => t.Notification == CheckNotification.StartedFailing)
            ? "started failing"
            : transitions.Any(t => t.Notification == CheckNotification.Recovered)
                ? "recovered"
                : "cannot be checked";

        var body = new StringBuilder();
        body.AppendLine($"DeployAt platform alert for project \"{projectName}\" ({projectId}).");
        body.AppendLine();
        foreach (var transition in transitions)
        {
            body.AppendLine($"- {transition.Label} [{transition.CheckId}]: {transition.Notification}, now {transition.Status}.");
            body.AppendLine($"  Shown to the user: {transition.Message}");
            if (!string.IsNullOrWhiteSpace(transition.OperatorDetail))
            {
                body.AppendLine($"  Detail: {transition.OperatorDetail}");
            }
        }

        return ($"DeployAt platform: {transitions[0].Label} {worst} ({projectName})", body.ToString());
    }
}
