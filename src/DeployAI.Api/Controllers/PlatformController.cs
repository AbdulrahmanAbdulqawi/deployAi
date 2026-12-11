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
    /// <c>Unreachable</c>, <c>Unchecked</c> or <c>NotConfigured</c>. Only <c>Healthy</c> is available.
    /// </summary>
    [HttpGet]
    public IActionResult Get()
    {
        var report = _status.Snapshot();
        return Ok(new
        {
            available = report.IsAvailable,
            status = report.Health,
            checkedAt = report.CheckedAt,
            domain = _options.Enabled ? _options.Domain : null,
        });
    }
}
