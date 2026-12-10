using DeployAI.Core.Providers;
using DeployAI.Providers.Railway.GraphQL;

namespace DeployAI.Providers.Railway;

public sealed partial class RailwayProvider
{
    /// <summary>Lists env vars, hiding values that look like secrets (per <see cref="RailwayApiSupport.LooksLikeSecret"/>) rather than returning them in plain text.</summary>
    public async Task<IReadOnlyList<ProviderEnvVar>> ListEnvVarsAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken)
    {
        var (serviceId, environmentId) = RailwayApiSupport.ParseProviderProjectId(providerProjectId);
        var projectId = await GetProjectIdForServiceAsync(credentials, serviceId, cancellationToken);

        await using var gql = _graphQl.CreateSession(credentials);
        var result = await gql.Client.GetVariables.ExecuteAsync(projectId, environmentId, serviceId, cancellationToken);
        var data = RailwayApiSupport.EnsureData(result);
        var variables = RailwayGraphQlMapping.ParseVariablesJson(data.Variables);

        var envVars = new List<ProviderEnvVar>();
        foreach (var (name, value) in variables)
        {
            var isSecret = RailwayApiSupport.LooksLikeSecret(name, value);
            envVars.Add(new ProviderEnvVar(
                name,
                name,
                isSecret ? null : value,
                "plain",
                [],
                isSecret));
        }

        return envVars.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<ProviderEnvVar> UpsertEnvVarAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        UpsertProviderEnvVarRequest request,
        CancellationToken cancellationToken)
    {
        var (serviceId, environmentId) = RailwayApiSupport.ParseProviderProjectId(providerProjectId);
        var projectId = await GetProjectIdForServiceAsync(credentials, serviceId, cancellationToken);

        await using var gql = _graphQl.CreateSession(credentials);
        var result = await gql.Client.VariableUpsert.ExecuteAsync(
            new VariableUpsertInput
            {
                ProjectId = projectId,
                EnvironmentId = environmentId,
                ServiceId = serviceId,
                Name = request.Key,
                Value = request.Value,
                SkipDeploys = true
            },
            cancellationToken);
        RailwayApiSupport.EnsureSuccess(result);

        return new ProviderEnvVar(
            request.Key,
            request.Key,
            null,
            request.Type,
            request.Targets.ToList(),
            true);
    }

    /// <summary>
    /// Writes every request in one <c>variableCollectionUpsert</c>: merged into the service's
    /// existing variables (<c>replace: false</c>), and with <c>skipDeploys</c> so the write itself
    /// never starts a deploy -- the caller decides when the service redeploys.
    /// </summary>
    /// <remarks>
    /// The cross-origin wiring used to loop <see cref="UpsertEnvVarAsync"/>, one mutation (plus one
    /// project lookup) per key on every deploy. A key repeated in one batch is refused: a JSON map
    /// cannot hold it twice, so one of the two values would be dropped without anyone being told.
    /// </remarks>
    public async Task<IReadOnlyList<ProviderEnvVar>> UpsertEnvVarsAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        IReadOnlyList<UpsertProviderEnvVarRequest> requests,
        CancellationToken cancellationToken)
    {
        if (requests.Count == 0)
        {
            return [];
        }

        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var request in requests)
        {
            if (!variables.TryAdd(request.Key, request.Value))
            {
                throw new ArgumentException(
                    $"A Railway env-var batch may set each key once; repeated: {request.Key}.",
                    nameof(requests));
            }
        }

        var (serviceId, environmentId) = RailwayApiSupport.ParseProviderProjectId(providerProjectId);
        var projectId = await GetProjectIdForServiceAsync(credentials, serviceId, cancellationToken);

        await using var gql = _graphQl.CreateSession(credentials);
        var result = await gql.Client.VariableCollectionUpsert.ExecuteAsync(
            new VariableCollectionUpsertInput
            {
                ProjectId = projectId,
                EnvironmentId = environmentId,
                ServiceId = serviceId,
                Variables = System.Text.Json.JsonSerializer.Serialize(variables),
                Replace = false,
                SkipDeploys = true
            },
            cancellationToken);
        RailwayApiSupport.EnsureSuccess(result);

        return requests
            .Select(request => new ProviderEnvVar(
                request.Key,
                request.Key,
                null,
                request.Type,
                request.Targets.ToList(),
                true))
            .ToList();
    }

    public async Task DeleteEnvVarAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string envVarId,
        CancellationToken cancellationToken)
    {
        var (serviceId, environmentId) = RailwayApiSupport.ParseProviderProjectId(providerProjectId);
        var projectId = await GetProjectIdForServiceAsync(credentials, serviceId, cancellationToken);

        await using var gql = _graphQl.CreateSession(credentials);
        var result = await gql.Client.VariableDelete.ExecuteAsync(
            new VariableDeleteInput
            {
                ProjectId = projectId,
                EnvironmentId = environmentId,
                ServiceId = serviceId,
                Name = envVarId
            },
            cancellationToken);
        RailwayApiSupport.EnsureSuccess(result);
    }

    /// <summary>Resolves a service's parent project id - Railway's variable mutations need it even though callers only have the service id.</summary>
    private async Task<string> GetProjectIdForServiceAsync(
        ProviderCredentials credentials,
        string serviceId,
        CancellationToken cancellationToken)
    {
        await using var gql = _graphQl.CreateSession(credentials);
        var result = await gql.Client.ServiceProject.ExecuteAsync(serviceId, cancellationToken);
        var data = RailwayApiSupport.EnsureData(result);
        var projectId = data.Service.ProjectId;

        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new DeployAI.Core.Exceptions.DeployAIException(
                "railway_api_error",
                "Could not resolve the Railway project for this service.");
        }

        return projectId;
    }

    /// <summary>Resolves a service's project id and workspace id together, for operations that need both (e.g. resolving public domains).</summary>
    private async Task<(string ProjectId, string? WorkspaceId)> GetServiceContextAsync(
        ProviderCredentials credentials,
        string serviceId,
        CancellationToken cancellationToken)
    {
        await using var gql = _graphQl.CreateSession(credentials);
        var result = await gql.Client.ServiceContext.ExecuteAsync(serviceId, cancellationToken);
        var data = RailwayApiSupport.EnsureData(result);
        var projectId = data.Service.ProjectId;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new DeployAI.Core.Exceptions.DeployAIException(
                "railway_api_error",
                "Could not resolve the Railway project for this service.");
        }

        return (projectId, data.Service.Project?.WorkspaceId);
    }
}
