using System.Net;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>Environments of a Coolify project, and copies of an application into one (plan item 5.4).</summary>
public sealed partial class CoolifyProvider : IProviderEnvironments
{
    public async Task<IReadOnlyList<ProviderEnvironment>> ListEnvironmentsAsync(
        ProviderCredentials credentials, string providerProjectId, CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var environments = await ListCoolifyEnvironmentsAsync(session, providerProjectId, cancellationToken);
        return environments.Select(env => new ProviderEnvironment(env.Uuid, env.Name)).ToList();
    }

    public async Task<ProviderEnvironment> EnsureEnvironmentAsync(
        ProviderCredentials credentials, string providerProjectId, string name, CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var wanted = name.Trim().ToLowerInvariant();
        var environment = await EnsureCoolifyEnvironmentAsync(session, providerProjectId, wanted, cancellationToken);
        return new ProviderEnvironment(environment.Uuid, environment.Name);
    }

    public async Task<EnvironmentApplicationCopy> EnsureApplicationCopyAsync(
        ProviderCredentials credentials,
        string sourceApplicationId,
        EnvironmentApplicationCopyRequest request,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);

        HttpStatusCode status;
        string body;
        using (var sourceRequest = CreateRequest(HttpMethod.Get, session, $"applications/{sourceApplicationId}"))
        using (var sourceResponse = await _httpClient.SendAsync(sourceRequest, cancellationToken))
        {
            status = sourceResponse.StatusCode;
            body = await sourceResponse.Content.ReadAsStringAsync(cancellationToken);
        }

        if (status == HttpStatusCode.NotFound)
        {
            throw new DeployAIException(
                "coolify_application_missing",
                "This app's Coolify application no longer exists, so DeployAt has nothing to copy into the preview.");
        }

        if ((int)status is < 200 or > 299)
        {
            throw new DeployAIException(
                "coolify_api_error",
                $"Coolify answered {(int)status} when DeployAt read this app's application, so it did not create the preview's copy.");
        }

        using var parsed = ParseApplicationJson(body);
        var root = parsed?.RootElement ?? default;
        var repository = root.ValueKind == JsonValueKind.Object ? LiveApplicationPayload.ReadString(root, "git_repository") : null;
        var name = root.ValueKind == JsonValueKind.Object ? LiveApplicationPayload.ReadString(root, "name") : null;
        if (string.IsNullOrWhiteSpace(repository) || string.IsNullOrWhiteSpace(name))
        {
            throw new DeployAIException(
                "coolify_api_error",
                "Coolify did not say which repository or name this app's application has, so DeployAt did not create the preview's copy.");
        }

        var source = LiveApplicationPayload.From(root);

        // The copy lives in the production application's own Coolify project. A caller that has it
        // recorded skips the walk over every project's environments.
        var projectUuid = string.IsNullOrWhiteSpace(request.ProviderProjectId) ? null : request.ProviderProjectId.Trim();
        if (projectUuid is null)
        {
            if (source.EnvironmentId is not int environmentId)
            {
                throw new DeployAIException(
                    "coolify_api_error",
                    "Coolify did not say which environment this app's application lives in, so DeployAt did not create the preview's copy.");
            }

            var (placement, unreadProjects) = await WalkProjectsForEnvironmentAsync(session, environmentId, cancellationToken);
            projectUuid = placement?.ProjectUuid ?? throw new DeployAIException(
                "coolify_api_error",
                unreadProjects > 0
                    ? $"DeployAt could not list the environments of {unreadProjects} Coolify project(s), so it does not know where to create the preview."
                    : "No Coolify project lists the environment this app's application lives in, so DeployAt did not create the preview.");
        }

        var environment = await EnsureCoolifyEnvironmentAsync(
            session, projectUuid, request.EnvironmentName.Trim().ToLowerInvariant(), cancellationToken);
        var (isPrivate, githubAppUuid) = await ReadGithubAppSourceAsync(session, root, cancellationToken);
        var serverUuid = source.ServerUuid ?? LiveApplicationPayload.ReadString(root, "server_uuid");
        var destination = await DestinationBesideAsync(
            session, source.DestinationUuid, source.DestinationId, serverUuid, "the preview's copy", cancellationToken);

        var buildPack = LiveApplicationPayload.ReadString(root, "build_pack");
        var baseDirectory = LiveApplicationPayload.ReadString(root, "base_directory");
        var created = await CreateOrReuseApplicationAsync(
            session,
            new CreateProviderProjectRequest(
                Name: $"{name.Trim()}-{environment.Name}",
                GitHubRepoFullName: repository,
                Framework: null,
                RootDirectory: string.IsNullOrWhiteSpace(baseDirectory) || baseDirectory.Trim() == "/" ? null : baseDirectory.Trim(),
                OutputDirectory: LiveApplicationPayload.ReadString(root, "publish_directory"),
                BuildCommand: LiveApplicationPayload.ReadString(root, "build_command"),
                InstallCommand: LiveApplicationPayload.ReadString(root, "install_command"),
                DockerfilePath: LiveApplicationPayload.ReadString(root, "dockerfile_location"),
                StartCommand: LiveApplicationPayload.ReadString(root, "start_command"),
                GitBranch: request.GitBranch,
                IsPrivateRepository: isPrivate,
                CoolifyProjectUuid: projectUuid,
                CoolifyServerUuid: serverUuid,
                // ResolveEnvironmentAsync matches a uuid as well as a name; the uuid cannot collide.
                CoolifyEnvironmentName: environment.Uuid,
                CoolifyGithubAppUuid: githubAppUuid,
                CoolifyBuildPack: buildPack,
                ComposeFileLocation: LiveApplicationPayload.ReadString(root, "docker_compose_location"),
                ExposedPort: LiveApplicationPayload.ReadString(root, "ports_exposes"),
                // DeployAt deploys a preview itself, pinned to the pull request's head commit; a
                // copy that also deployed on every push would build the branch twice.
                AutoDeployEnabled: false,
                // The preview's address is its own pr-<n>-<app> name, assigned by DeployAt before the
                // deploy; a generated sslip.io hostname would be a second, unannounced address.
                WithoutDomain: true,
                CoolifyDestinationUuid: destination),
            cancellationToken,
            strictReuseCheck: true);

        return new EnvironmentApplicationCopy(
            created.Project.Id,
            created.Reused,
            !string.IsNullOrWhiteSpace(buildPack) && CoolifyApiSupport.IsComposeBuildPack(buildPack),
            created.ProjectUuid,
            created.EnvironmentUuid,
            serverUuid,
            destination);
    }

    /// <summary>
    /// The named environment of a project, created only when the project has none of that name.
    /// Coolify's create is not idempotent by itself, so the list always comes first.
    /// </summary>
    private async Task<CoolifyEnvironmentOption> EnsureCoolifyEnvironmentAsync(
        CoolifyApiSupport.CoolifySession session, string projectUuid, string name, CancellationToken cancellationToken)
    {
        var environments = await ListCoolifyEnvironmentsAsync(session, projectUuid, cancellationToken);
        return environments.FirstOrDefault(env => string.Equals(env.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? await CreateEnvironmentAsync(session, projectUuid, name, cancellationToken);
    }
}
