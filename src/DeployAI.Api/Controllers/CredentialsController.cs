using DeployAI.Api.Services;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Manages the current user's stored provider connections (Vercel/Railway/Coolify API
/// tokens/instance URLs), used as the credential a project's deploy targets authenticate with.
/// </summary>
[ApiController]
[Authorize]
[Route("api/credentials")]
public sealed class CredentialsController : ControllerBase
{
    private readonly DeployAIDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IProviderFactory _providerFactory;
    private readonly IEncryptionService _encryption;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly IPlatformConnectionService _platform;

    public CredentialsController(
        DeployAIDbContext db,
        ICurrentUserService currentUser,
        IProviderFactory providerFactory,
        IEncryptionService encryption,
        IProviderCredentialTokenService tokens,
        IPlatformConnectionService platform)
    {
        _db = db;
        _currentUser = currentUser;
        _providerFactory = providerFactory;
        _encryption = encryption;
        _tokens = tokens;
        _platform = platform;
    }

    /// <summary>
    /// Lists the current user's stored provider connections, with DeployAt's own servers among them
    /// when platform mode is on and its token has proven a write (plan item 6.1).
    /// </summary>
    /// <remarks>
    /// The platform connection comes after every Coolify the user brought, so the wizard's first-Coolify
    /// default stays the user's own and is DeployAt's servers only for a user with none. It is listed
    /// while DeployAt's servers are unavailable only if an app already uses it, then as not valid.
    /// </remarks>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var platform = await _platform.EnsureConnectionAsync(userId, cancellationToken);

        // Deployment credentials only — this list feeds deploy-target pickers, so
        // object-storage connections must not appear here (see StorageController).
        var stored = await _db.ProviderCredentials
            .Where(c => c.UserId == userId && c.Kind == CredentialKind.Deployment)
            .ToListAsync(cancellationToken);

        var platformInUse = platform is not null && !platform.IsValid &&
            await _db.DeployTargets.AnyAsync(t => t.CredentialId == platform.Id, cancellationToken);
        var listed = stored
            .Where(c => !c.IsPlatform || (platform is not null && c.Id == platform.Id && (platform.IsValid || platformInUse)))
            .OrderBy(c => c.ProviderName, StringComparer.Ordinal)
            .ThenBy(c => c.IsPlatform)
            .ToList();

        var credentials = new List<object>(listed.Count);
        foreach (var c in listed)
        {
            credentials.Add(new
            {
                id = c.Id,
                providerName = c.ProviderName,
                label = c.IsPlatform ? PlatformConnectionService.ConnectionLabel : c.Label,
                isValid = c.IsValid,
                lastValidatedAt = c.LastValidatedAt,
                // Never the operator's URL: a platform connection is DeployAt's servers, nothing more.
                instanceUrl = c.IsPlatform ? null : await TryGetCoolifyInstanceUrlAsync(c, cancellationToken),
                isPlatform = c.IsPlatform
            });
        }

        return Ok(new { credentials });
    }

    /// <summary>
    /// Validates and stores a new provider connection (or, for Railway, updates the user's single
    /// existing Railway connection; for Coolify, updates an existing connection with the same
    /// label instead of creating a duplicate). Fails with <c>provider_token_invalid</c> if the
    /// provider rejects the token.
    /// </summary>
    /// <param name="request">Provider name, token, optional label, and (Coolify only) instance URL.</param>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateCredentialRequest request, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var provider = _providerFactory.GetProvider(request.ProviderName);
        var tokenToStore = BuildCredentialToken(provider.ProviderName, request);
        var isValid = await ConnectionProbe.AskAsync(
            () => provider.ValidateCredentialsAsync(new ProviderCredentials(tokenToStore), cancellationToken),
            request.InstanceUrl is { Length: > 0 } address
                ? $"Nothing answered at {address.Trim()}. Check the address for a typing mistake, and that the server is on. Nothing was saved."
                : $"We could not reach {provider.DisplayName} to check that token. Nothing was saved. Try again in a moment.",
            cancellationToken);
        if (!isValid)
        {
            throw new DeployAIException("provider_token_invalid", $"{provider.DisplayName} did not accept that token. Copy it again, all of it, and check that it has not expired. Nothing was saved.");
        }

        var label = string.IsNullOrWhiteSpace(request.Label) ? "Default" : request.Label;
        if (string.Equals(provider.ProviderName, "railway", StringComparison.OrdinalIgnoreCase))
        {
            var existingRailway = await _db.ProviderCredentials
                .FirstOrDefaultAsync(
                    c => c.UserId == userId && c.ProviderName == "railway",
                    cancellationToken);
            if (existingRailway is not null)
            {
                existingRailway.Label = label;
                existingRailway.TokenEncrypted = _encryption.Encrypt(tokenToStore);
                existingRailway.IsValid = true;
                existingRailway.LastValidatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
                return Ok(new
                {
                    id = existingRailway.Id,
                    providerName = existingRailway.ProviderName,
                    label = existingRailway.Label,
                    isValid = existingRailway.IsValid,
                    lastValidatedAt = existingRailway.LastValidatedAt
                });
            }
        }

        if (string.Equals(provider.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase))
        {
            // The platform connection's label: a token saved under it would overwrite nothing (that row
            // stores no token) and then be shown as DeployAt's servers.
            if (PlatformConnectionService.IsReservedLabel(label))
            {
                throw new DeployAIException("label_reserved", $"\"{PlatformConnectionService.ConnectionLabel}\" is DeployAt's own connection. Pick another name.");
            }

            var existingCoolify = await _db.ProviderCredentials
                .FirstOrDefaultAsync(
                    c => c.UserId == userId &&
                         c.ProviderName == ProviderNameValues.Coolify &&
                         !c.IsPlatform &&
                         c.Label == label,
                    cancellationToken);
            if (existingCoolify is not null)
            {
                existingCoolify.TokenEncrypted = _encryption.Encrypt(tokenToStore);
                existingCoolify.IsValid = true;
                existingCoolify.LastValidatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
                return Ok(new
                {
                    id = existingCoolify.Id,
                    providerName = existingCoolify.ProviderName,
                    label = existingCoolify.Label,
                    isValid = existingCoolify.IsValid,
                    lastValidatedAt = existingCoolify.LastValidatedAt,
                    instanceUrl = await TryGetCoolifyInstanceUrlAsync(existingCoolify, cancellationToken)
                });
            }
        }

        var credential = new ProviderCredential
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ProviderName = provider.ProviderName,
            Label = string.IsNullOrWhiteSpace(request.Label) ? "Default" : request.Label,
            TokenEncrypted = _encryption.Encrypt(tokenToStore),
            IsValid = true,
            LastValidatedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow
        };

        _db.ProviderCredentials.Add(credential);
        await _db.SaveChangesAsync(cancellationToken);

        return Created($"/api/credentials/{credential.Id}", new
        {
            id = credential.Id,
            providerName = credential.ProviderName,
            label = credential.Label,
            isValid = credential.IsValid,
            lastValidatedAt = credential.LastValidatedAt,
            instanceUrl = await TryGetCoolifyInstanceUrlAsync(credential, cancellationToken)
        });
    }

    /// <summary>
    /// Deletes a stored connection. Fails with <c>credential_in_use</c> if any deploy target still
    /// references it - the target must be updated to a different connection first.
    /// </summary>
    /// <param name="id">The connection to delete.</param>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var credential = await _db.ProviderCredentials.FirstOrDefaultAsync(c => c.Id == id && c.UserId == userId, cancellationToken);
        if (credential is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that connection." } });
        }

        // Named, because "one of your apps" leaves someone with ten of them to guess which.
        var apps = await _db.DeployTargets
            .Where(t => t.CredentialId == id)
            .Select(t => t.Project.Name)
            .Distinct()
            .OrderBy(name => name)
            .ToListAsync(cancellationToken);
        if (apps.Count > 0)
        {
            var named = apps.Count switch
            {
                1 => apps[0],
                2 => $"{apps[0]} and {apps[1]}",
                _ => $"{apps[0]}, {apps[1]} and {apps.Count - 2} more"
            };
            throw new DeployAIException(
                "credential_in_use",
                $"{named} still {(apps.Count == 1 ? "uses" : "use")} this connection, so it was not removed. "
                + $"Delete {(apps.Count == 1 ? "that app" : "those apps")} first. If you only have a new token, change the token instead.");
        }

        _db.ProviderCredentials.Remove(credential);
        await _db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>Lists the provider-side projects/applications visible to a stored connection.</summary>
    /// <param name="id">The connection to query through.</param>
    [HttpGet("{id:guid}/projects")]
    public async Task<IActionResult> ListProviderProjects(Guid id, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var credential = await _db.ProviderCredentials.FirstOrDefaultAsync(c => c.Id == id && c.UserId == userId, cancellationToken);
        if (credential is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that connection." } });
        }

        var provider = _providerFactory.GetProvider(credential.ProviderName);
        var token = await _tokens.GetTokenAsync(credential, cancellationToken);
        var projects = await provider.ListProjectsAsync(new ProviderCredentials(token), cancellationToken);
        if (credential.IsPlatform)
        {
            // The operator token lists every tenant's applications; this user sees the ones DeployAt
            // created for them.
            var owned = await _platform.OwnedApplicationsAsync(userId, cancellationToken);
            projects = projects.Where(p => owned.Contains(p.Id)).ToList();
        }

        return Ok(new { projects });
    }

    private static string BuildCredentialToken(string providerName, CreateCredentialRequest request)
    {
        if (!string.Equals(providerName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase))
        {
            return request.Token;
        }

        if (string.IsNullOrWhiteSpace(request.InstanceUrl))
        {
            throw new DeployAIException("coolify_instance_url_required", "Enter the address of your Coolify, for example https://coolify.example.com.");
        }

        try
        {
            return CoolifyCredentialStorage.Serialize(request.InstanceUrl, request.Token);
        }
        catch (ArgumentException)
        {
            // Not guessed: a Coolify on a bare IP answers on http and one with a domain on https, and
            // the token is about to be sent to whichever is picked.
            throw new DeployAIException(
                "coolify_instance_url_invalid",
                "That address is not complete. Open Coolify in your browser and copy the whole address from the top, starting with http:// or https://.");
        }
    }

    private async Task<string?> TryGetCoolifyInstanceUrlAsync(ProviderCredential credential, CancellationToken cancellationToken)
    {
        if (credential.IsPlatform ||
            !string.Equals(credential.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var token = await _tokens.GetTokenAsync(credential, cancellationToken);
            return CoolifyCredentialStorage.TryParse(token ?? string.Empty)?.InstanceUrl;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private Guid RequireUserId()
    {
        return _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
    }

    public sealed record CreateCredentialRequest(string ProviderName, string Token, string? Label, string? InstanceUrl);
}
