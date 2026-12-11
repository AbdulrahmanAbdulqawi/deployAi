using DeployAI.Api.Services;
using DeployAI.Api.Services.Platform;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Controllers;

/// <summary>
/// The operator's switch for a user's dedicated server (plan item 6.5, owner decision D-Q: built, and
/// switched on per user by hand; no billing).
/// </summary>
/// <remarks>
/// DeployAt has no admin role. Until it does, an operator is a user id listed in
/// <c>Platform__OperatorUserIds</c>, read from configuration and never from a request. Everyone else is
/// answered "not found", so the endpoint is not even confirmed to exist.
/// </remarks>
[ApiController]
[Authorize]
[Route("api/platform/operator/dedicated-servers")]
public sealed class PlatformOperatorController : ControllerBase
{
    private readonly DeployAIDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IDedicatedServerService _servers;
    private readonly IBackgroundJobClient _jobs;
    private readonly PlatformOptions _options;

    public PlatformOperatorController(
        DeployAIDbContext db,
        ICurrentUserService currentUser,
        IDedicatedServerService servers,
        IBackgroundJobClient jobs,
        IOptions<PlatformOptions> options)
    {
        _db = db;
        _currentUser = currentUser;
        _servers = servers;
        _jobs = jobs;
        _options = options.Value;
    }

    /// <summary>Every dedicated server switched on, with where it has got and why it stopped.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        if (!_options.IsOperator(_currentUser.UserId))
        {
            return NotFound();
        }

        var servers = await _servers.ListAsync(cancellationToken);
        return Ok(new { servers = servers.Select(View) });
    }

    /// <summary>
    /// Switches a user's dedicated server on. Idempotent: one already wanted, building or ready is left as
    /// it is, and a failed one resumes. The build runs in the background; this answers at once.
    /// </summary>
    [HttpPost("{userId:guid}")]
    public async Task<IActionResult> SwitchOn(Guid userId, CancellationToken cancellationToken)
    {
        var operatorId = _currentUser.UserId;
        if (!_options.IsOperator(operatorId))
        {
            return NotFound();
        }

        if (!_options.DedicatedEnabled)
        {
            return Conflict(new
            {
                error = "dedicated_servers_not_configured",
                message = "Dedicated servers are not configured. Set " + string.Join(", ", _options.DedicatedKeyNames()) +
                          (_options.Enabled ? "." : ", and DeployAt's own servers (Platform__CoolifyUrl, Platform__CoolifyToken, Platform__ServerUuid)."),
            });
        }

        if (!await _db.Users.AnyAsync(u => u.Id == userId, cancellationToken))
        {
            return NotFound(new { error = "user_not_found", message = "No DeployAt user has that id." });
        }

        var server = await _servers.SwitchOnAsync(userId, operatorId!.Value, cancellationToken);
        if (server.State is DedicatedServerState.Requested or DedicatedServerState.Provisioning)
        {
            // The same method the schedule runs, so the two never overlap (DisableConcurrentExecution).
            _jobs.Enqueue<DedicatedServerProvisioningJob>(job => job.RunAsync(CancellationToken.None));
        }

        return Accepted(View(server));
    }

    private static object View(DedicatedServer s) => new
    {
        s.UserId,
        state = s.State.ToString(),
        s.ServerName,
        s.ServerUuid,
        s.FailureReason,
        s.LastNote,
        s.RequestedAt,
        s.RequestedBy,
        s.ProvisioningStartedAt,
        s.ReadyAt,
        s.LastCheckedAt,
    };
}
