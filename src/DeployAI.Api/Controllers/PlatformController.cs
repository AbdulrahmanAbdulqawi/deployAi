using DeployAI.Api.Services.Platform;
using DeployAI.Infrastructure.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Whether DeployAt's own servers can take an app right now (plan item 6.1), for the wizard and for
/// an operator checking a rotated token. Never the URL or the token.
/// </summary>
[ApiController]
[Authorize]
[Route("api/platform")]
public sealed class PlatformController : ControllerBase
{
    private readonly IPlatformStatus _status;
    private readonly PlatformOptions _options;

    public PlatformController(IPlatformStatus status, IOptions<PlatformOptions> options)
    {
        _status = status;
        _options = options.Value;
    }

    /// <summary>
    /// The last write check, re-run in the background when stale (a request never waits on Coolify): <c>Healthy</c>, <c>ReadOnly</c>, <c>Rejected</c>,
    /// <c>Unreachable</c>, <c>Unchecked</c>, <c>NotConfigured</c>, <c>GithubAppNotConfigured</c> or
    /// <c>GithubAppNotListed</c>, with the reason in a sentence. Only <c>Healthy</c> is available.
    /// </summary>
    [HttpGet]
    public IActionResult Get()
    {
        var report = _status.Snapshot();
        return Ok(new
        {
            available = report.IsAvailable,
            status = report.Health,
            // Written never to carry the URL or the token (PlatformStatusReport.Message).
            reason = report.Message,
            checkedAt = report.CheckedAt,
            domain = _options.Enabled ? _options.Domain : null,
            // Where a user installs DeployAt's GitHub App (plan item 6.7).
            githubAppInstallUrl = report.GithubAppInstallUrl,
        });
    }
}
