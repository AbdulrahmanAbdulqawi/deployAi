using DeployAI.Api.Services;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Manages the current user's deployment email notification preferences.
/// </summary>
[ApiController]
[Authorize]
[Route("api/notifications")]
public sealed class NotificationsController : ControllerBase
{
    private readonly DeployAIDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly EmailOptions _email;

    public NotificationsController(
        DeployAIDbContext db,
        ICurrentUserService currentUser,
        IOptions<EmailOptions> email)
    {
        _db = db;
        _currentUser = currentUser;
        _email = email.Value;
    }

    /// <summary>
    /// Gets the current user's notification preferences, creating a default (notify on both
    /// success and failure) record on first request.
    /// </summary>
    /// <returns>The user's current email notification preferences.</returns>
    [HttpGet("preferences")]
    public async Task<IActionResult> GetPreferences(CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var prefs = await GetOrCreatePreferencesAsync(userId, cancellationToken);
        return Ok(await MapPreferencesAsync(prefs, cancellationToken));
    }

    /// <summary>
    /// Updates the current user's notification preferences.
    /// </summary>
    /// <param name="request">Whether to email on successful and/or failed deployments.</param>
    /// <returns>The updated preferences.</returns>
    [HttpPut("preferences")]
    public async Task<IActionResult> UpdatePreferences(
        [FromBody] UpdateNotificationPreferencesRequest request,
        CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var prefs = await GetOrCreatePreferencesAsync(userId, cancellationToken);
        prefs.EmailOnSuccess = request.EmailOnSuccess;
        prefs.EmailOnFailure = request.EmailOnFailure;
        prefs.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(await MapPreferencesAsync(prefs, cancellationToken));
    }

    private async Task<NotificationPreference> GetOrCreatePreferencesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var prefs = await _db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken);
        if (prefs is not null)
        {
            return prefs;
        }

        prefs = new NotificationPreference
        {
            UserId = userId,
            EmailOnSuccess = true,
            EmailOnFailure = true,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.NotificationPreferences.Add(prefs);
        await _db.SaveChangesAsync(cancellationToken);
        return prefs;
    }

    /// <summary>
    /// The choices, with what decides whether any email leaves at all. GitHub gives an address only when the
    /// person shows one on their profile, and most do not, so a switch that was on sent nothing and the page
    /// still said where it went.
    /// </summary>
    private async Task<object> MapPreferencesAsync(NotificationPreference prefs, CancellationToken cancellationToken)
    {
        var address = await _db.Users
            .Where(u => u.Id == prefs.UserId)
            .Select(u => u.Email)
            .FirstOrDefaultAsync(cancellationToken);

        return new
        {
            emailOnSuccess = prefs.EmailOnSuccess,
            emailOnFailure = prefs.EmailOnFailure,
            emailOnComplete = prefs.EmailOnSuccess,
            emailAddress = string.IsNullOrWhiteSpace(address) ? null : address,
            canSendEmail = _email.CanSend
        };
    }

    private Guid RequireUserId() =>
        _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");

    public sealed record UpdateNotificationPreferencesRequest(bool EmailOnSuccess, bool EmailOnFailure);
}
