using DeployAI.Api.Services;
using DeployAI.Api.Services.Previews;
using DeployAI.Infrastructure.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Receives inbound webhook callbacks from external services. Unauthenticated by user token -
/// each handler validates its own payload signature instead.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/webhooks")]
public sealed class WebhooksController : ControllerBase
{
    private readonly IGitHubWebhookHandler _handler;
    private readonly IPullRequestPreviewHandler _previews;
    private readonly GitHubOptions _gitHubOptions;

    public WebhooksController(
        IGitHubWebhookHandler handler,
        IPullRequestPreviewHandler previews,
        IOptions<GitHubOptions> gitHubOptions)
    {
        _handler = handler;
        _previews = previews;
        _gitHubOptions = gitHubOptions.Value;
    }

    /// <summary>
    /// Handles a GitHub webhook delivery. Validates the <c>X-Hub-Signature-256</c> header against
    /// the configured webhook secret. A <c>push</c> triggers auto-deploy for any project tracking
    /// the pushed branch; a <c>pull_request</c> creates, renews or retires that pull request's
    /// preview. Other events, and deliveries received before a webhook secret is configured, are
    /// acknowledged without action.
    /// </summary>
    [HttpPost("github")]
    public async Task<IActionResult> GitHub(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_gitHubOptions.WebhookSecret))
        {
            return NotFound();
        }

        using var reader = new StreamReader(Request.Body);
        var payload = await reader.ReadToEndAsync(cancellationToken);
        var signature = Request.Headers["X-Hub-Signature-256"].ToString();
        var eventName = Request.Headers["X-GitHub-Event"].ToString();

        // pull_request feeds previews (plan 5.4); the handler ignores projects that did not ask for them.
        if (string.Equals(eventName, "pull_request", StringComparison.OrdinalIgnoreCase))
        {
            await _previews.HandleAsync(payload, signature, cancellationToken);
            return Ok();
        }

        if (!string.Equals(eventName, "push", StringComparison.OrdinalIgnoreCase))
        {
            return Ok();
        }

        await _handler.HandlePushAsync(payload, signature, cancellationToken);
        return Ok();
    }
}
