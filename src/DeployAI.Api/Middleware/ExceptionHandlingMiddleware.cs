using DeployAI.Core.Domains;
using DeployAI.Core.Exceptions;
using System.Net;
using System.Text.Json;

namespace DeployAI.Api.Middleware;

public sealed class ExceptionHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;

    public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (DeployAIException ex)
        {
            context.Response.StatusCode = ex.ErrorCode switch
            {
                "unauthorized" or GitHubErrorCodes.AuthExpired => (int)HttpStatusCode.Unauthorized,
                "project_not_found" or "not_found" => (int)HttpStatusCode.NotFound,
                GitHubErrorCodes.RepositoryNotFound or GitHubErrorCodes.TreeNotFound or GitHubErrorCodes.RefNotFound
                    => (int)HttpStatusCode.NotFound,
                "provider_token_invalid" or "invalid_credential" => (int)HttpStatusCode.BadRequest,
                "credential_in_use" => (int)HttpStatusCode.Conflict,
                // DeployAt's own servers (plan item 6.1). Another tenant's application is answered as
                // not found, so its existence is not confirmed either.
                Services.Platform.PlatformErrorCodes.NotFound => (int)HttpStatusCode.NotFound,
                Services.Platform.PlatformErrorCodes.Unavailable => (int)HttpStatusCode.ServiceUnavailable,
                Services.Platform.PlatformErrorCodes.NotSupported => (int)HttpStatusCode.BadRequest,
                // Not 403: a repository the user cannot read must not be confirmed to exist.
                Services.Platform.PlatformErrorCodes.RepositoryNotReadable => (int)HttpStatusCode.NotFound,
                // The user can fix it by installing DeployAt's GitHub App (plan item 6.7).
                Services.Platform.PlatformErrorCodes.GithubAppNotInstalled => (int)HttpStatusCode.Conflict,
                DeployAI.Infrastructure.Uploads.UploadErrorCodes.NotFound => (int)HttpStatusCode.NotFound,
                DeployAI.Infrastructure.Uploads.UploadErrorCodes.ChangeConflict => (int)HttpStatusCode.Conflict,
                DeployAI.Infrastructure.Uploads.UploadErrorCodes.NotConfigured => (int)HttpStatusCode.ServiceUnavailable,
                DeployAI.Infrastructure.Uploads.UploadErrorCodes.TooLarge => (int)HttpStatusCode.RequestEntityTooLarge,
                // Spec overrides (plan item 1.24). A choice the repository could not be read for is
                // not the caller's mistake; it is refused because its fingerprint would be of nothing.
                "unit_not_found" or "override_not_found" => (int)HttpStatusCode.NotFound,
                "detection_unavailable" => (int)HttpStatusCode.Conflict,
                // Neither of these says the caller did anything wrong, and the default 400 claims
                // they did. A rate-limit answered as 400 also invites an immediate retry straight
                // back into a longer lockout. Shared across every DNS and registrar provider so a
                // new one cannot quietly fall through to 400 by spelling its code differently.
                DnsErrorCodes.RateLimited => (int)HttpStatusCode.TooManyRequests,
                DnsErrorCodes.Unreachable => (int)HttpStatusCode.ServiceUnavailable,
                // The same reasoning for GitHub: once a throttled 403 stopped reading as access
                // denied it started arriving here as github_rate_limited, and fell through to 400.
                GitHubErrorCodes.RateLimited => (int)HttpStatusCode.TooManyRequests,
                GitHubErrorCodes.Unavailable => (int)HttpStatusCode.ServiceUnavailable,
                _ => (int)HttpStatusCode.BadRequest
            };

            await WriteErrorAsync(context, ex.ErrorCode, ex.Message);
        }
        catch (KeyNotFoundException ex)
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            await WriteErrorAsync(context, "provider_not_found", ex.Message);
        }
        catch (OperationCanceledException)
        {
            if (context.Response.HasStarted)
            {
                throw;
            }

            _logger.LogWarning("Request canceled while processing {Method} {Path}", context.Request.Method, context.Request.Path);
            context.Response.StatusCode = (int)HttpStatusCode.RequestTimeout;
            await WriteErrorAsync(
                context,
                "claude_request_timeout",
                "The request was canceled or timed out. Try again — large repositories can take several minutes.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception");
            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            await WriteErrorAsync(context, "internal_error", "Something went wrong on our side. Try again in a moment.");
        }
    }

    private static Task WriteErrorAsync(HttpContext context, string code, string message)
    {
        context.Response.ContentType = "application/json";
        var payload = JsonSerializer.Serialize(new
        {
            error = new { code, message }
        });
        return context.Response.WriteAsync(payload);
    }
}
