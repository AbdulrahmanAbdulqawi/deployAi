using System.Net;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Creates an application beside an existing one (plan item 4.17): the API's own application when a
/// compose app becomes a site and an API on two applications.
/// </summary>
public sealed partial class CoolifyProvider : IProviderApplicationBeside
{
    /// <inheritdoc />
    /// <remarks>
    /// Placement and source come from the existing application, as for a worker's sibling
    /// (<see cref="CreateSiblingApplicationAsync"/>); the build does not. The existing application is a
    /// compose app, and the API is one build of its own with an address of its own, so neither its build
    /// pack nor its compose location nor "no domain" is copied. The create itself is the one the wizard
    /// uses, with the strict reuse check, so switching twice reuses the application the first switch made.
    /// </remarks>
    public async Task<BesideApplication> CreateBesideAsync(
        ProviderCredentials credentials,
        string existingApplicationId,
        BesideApplicationRequest request,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);

        HttpStatusCode status;
        string body;
        using (var existingRequest = CreateRequest(HttpMethod.Get, session, $"applications/{existingApplicationId}"))
        using (var existingResponse = await _httpClient.SendAsync(existingRequest, cancellationToken))
        {
            status = existingResponse.StatusCode;
            body = await existingResponse.Content.ReadAsStringAsync(cancellationToken);
        }

        if (status == HttpStatusCode.NotFound)
        {
            throw new DeployAIException(
                "coolify_application_missing",
                "This app's Coolify application no longer exists, so DeployAt has nowhere to put the API beside it.");
        }

        if ((int)status is < 200 or > 299)
        {
            throw new DeployAIException(
                "coolify_api_error",
                $"Coolify answered {(int)status} when DeployAt asked where this app lives, so it did not create the API's application.");
        }

        using var parsed = ParseApplicationJson(body);
        var root = parsed?.RootElement ?? default;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new DeployAIException(
                "coolify_api_error",
                "Coolify described this app's application in a form DeployAt could not read, so it did not create the API's application.");
        }

        var existing = LiveApplicationPayload.From(root);
        var repository = LiveApplicationPayload.ReadString(root, "git_repository");
        var name = LiveApplicationPayload.ReadString(root, "name");
        if (string.IsNullOrWhiteSpace(repository) || string.IsNullOrWhiteSpace(name))
        {
            throw new DeployAIException(
                "coolify_api_error",
                "Coolify did not say which repository or name this app's application has, so DeployAt did not create the API's application.");
        }

        if (existing.EnvironmentId is not int environmentId)
        {
            throw new DeployAIException(
                "coolify_api_error",
                "Coolify did not say which environment this app's application lives in, so DeployAt did not create the API's application.");
        }

        var (placement, unreadProjects) = await WalkProjectsForEnvironmentAsync(session, environmentId, cancellationToken);
        if (placement is not { } found)
        {
            throw new DeployAIException(
                "coolify_api_error",
                unreadProjects > 0
                    ? $"DeployAt could not list the environments of {unreadProjects} Coolify project(s), so it does not know where to create the API's application."
                    : "No Coolify project lists the environment this app's application lives in, so DeployAt did not create the API's application.");
        }

        var (isPrivate, githubAppUuid) = await ReadGithubAppSourceAsync(session, root, cancellationToken);
        var serverUuid = existing.ServerUuid ?? LiveApplicationPayload.ReadString(root, "server_uuid");
        var destination = await DestinationBesideAsync(
            session, existing.DestinationUuid, existing.DestinationId, serverUuid, "the API's application", cancellationToken);

        var created = await CreateOrReuseApplicationAsync(
            session,
            new CreateProviderProjectRequest(
                Name: $"{name.Trim()}-{request.ServiceName.Trim()}",
                GitHubRepoFullName: repository,
                Framework: request.Framework,
                RootDirectory: string.IsNullOrWhiteSpace(request.RootDirectory) ? null : request.RootDirectory.Trim(),
                DockerfilePath: string.IsNullOrWhiteSpace(request.DockerfilePath) ? null : request.DockerfilePath.Trim(),
                GitBranch: LiveApplicationPayload.ReadString(root, "git_branch"),
                IsPrivateRepository: isPrivate,
                CoolifyProjectUuid: found.ProjectUuid,
                CoolifyServerUuid: serverUuid,
                // ResolveEnvironmentAsync matches a uuid as well as a name; the uuid cannot collide.
                CoolifyEnvironmentName: found.EnvironmentUuid,
                CoolifyGithubAppUuid: githubAppUuid,
                AutoDeployEnabled: ReadBool(root, "is_auto_deploy_enabled") ?? false,
                CoolifyDestinationUuid: destination),
            cancellationToken,
            strictReuseCheck: true);

        return new BesideApplication(
            created.Project.Id,
            created.Reused,
            created.ProjectUuid,
            created.EnvironmentUuid,
            serverUuid,
            destination);
    }

    private static JsonDocument? ParseApplicationJson(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
