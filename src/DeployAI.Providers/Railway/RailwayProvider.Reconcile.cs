using DeployAI.Core.AppSpec;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using Microsoft.Extensions.Logging;
using StrawberryShake;

namespace DeployAI.Providers.Railway;

/// <summary>
/// Reads the live state of an app's Railway services and databases (plan item 3.19), with the same
/// per-resource rules as <c>CoolifyProvider.Reconcile</c>: one resource that cannot be read never
/// fails another, <see cref="LiveReadState.NotFound"/> only when Railway says the service does not
/// exist, and anything else — a GraphQL error, a timeout, a body that did not parse — is
/// <see cref="LiveReadState.CouldNotRead"/> with a plain reason that never quotes a value.
/// </summary>
/// <remarks>
/// Ids are Railway <c>serviceId|environmentId</c> pairs (<see cref="RailwayApiSupport.ParseProviderProjectId"/>),
/// for applications and databases alike: a Railway database is a service. Facts come from the
/// service's <em>rendered</em> variables — <c>RAILWAY_PUBLIC_DOMAIN</c>, <c>RAILWAY_PRIVATE_DOMAIN</c>,
/// <c>PORT</c>, a database template's <c>DATABASE_URL</c>/<c>REDIS_URL</c>/<c>MYSQL_URL</c>/<c>MONGO_URL</c> —
/// plus <c>ServiceInstanceDomains</c> for the rest of an application's public domains.
/// <para>
/// Known gap: that query selects <c>serviceDomains</c> only, so a user's custom domain on Railway never
/// reaches <see cref="LiveApplication.Domains"/> and an app can read as Found without it. Closing it
/// means selecting <c>customDomains</c> in the operation (a <c>.graphql</c> change) — recorded in
/// <c>docs/gaps/provisioning-and-env-vars.md</c>.
/// </para>
/// <para>
/// Decision: a reference such as "the database's internal URL" is resolved by DeployAt to a value on
/// every deploy and written as that value, not written as Railway's own <c>${{svc.VAR}}</c> template.
/// That keeps one resolver, one environment hash and one deploy-log wording across every provider,
/// instead of a Railway-only path the rest of DeployAt cannot see into. The cost is named here so it
/// is a choice and not a surprise: a password Railway rotates reaches the app only on its next
/// deploy, where a template would have followed it immediately.
/// </para>
/// <para>
/// A database's connection URL holds its password. It is returned in <see cref="LiveDatabase.InternalUrl"/>
/// and nowhere else: log lines carry only ids and read states.
/// </para>
/// </remarks>
public sealed partial class RailwayProvider : IProviderAppReconciler
{
    /// <summary>Where a database template's connection URL lives, in the order checked.</summary>
    private static readonly (string Key, DatastoreEngine Engine, string[]? Schemes)[] DatabaseUrlVariables =
    [
        ("DATABASE_URL", DatastoreEngine.Postgres, ["postgres", "postgresql"]),
        ("REDIS_URL", DatastoreEngine.Redis, null),
        ("MYSQL_URL", DatastoreEngine.MySql, null),
        ("MONGO_URL", DatastoreEngine.MongoDb, null)
    ];

    public async Task<ProviderLiveState> ReadLiveStateAsync(
        ProviderCredentials credentials,
        LiveStateRequest request,
        CancellationToken cancellationToken)
    {
        // One ServiceContext call per distinct service for the whole read: an app and a database
        // can be the same service, and a placement already known never needs asking.
        var projects = new Dictionary<string, Outcome<string>>(StringComparer.Ordinal);

        var applications = new List<LiveApplication>(request.Applications.Count);
        foreach (var application in request.Applications)
        {
            var live = await ReadLiveApplicationAsync(credentials, application, projects, cancellationToken);
            _logger.LogInformation(
                "Railway live state: application {ApplicationId} is {State}.", live.Id, live.State);
            applications.Add(live);
        }

        var databases = new List<LiveDatabase>(request.DatabaseIds.Count);
        foreach (var databaseId in request.DatabaseIds)
        {
            var live = await ReadLiveDatabaseAsync(credentials, databaseId, projects, cancellationToken);
            _logger.LogInformation(
                "Railway live state: database {DatabaseId} is {State} (engine {Engine}, address {HasAddress}).",
                live.Id, live.State, live.Engine, live.InternalUrl is null ? "not read" : "read");
            databases.Add(live);
        }

        return new ProviderLiveState(applications, databases);
    }

    private async Task<LiveApplication> ReadLiveApplicationAsync(
        ProviderCredentials credentials,
        LiveApplicationRequest application,
        Dictionary<string, Outcome<string>> projects,
        CancellationToken cancellationToken)
    {
        if (!TryParseId(application.Id, out var serviceId, out var environmentId))
        {
            return UnreadRailwayApplication(application.Id,
                "No complete Railway service is recorded for this service, so DeployAt could not read it.");
        }

        var project = application.Placement is { ProjectUuid: { Length: > 0 } knownProject }
            ? Outcome<string>.Found(knownProject)
            : await GetProjectAsync(credentials, serviceId, projects, cancellationToken);
        if (project.State != LiveReadState.Found)
        {
            return new LiveApplication(application.Id, project.State, project.Reason, [], null, null, null, null, null, null);
        }

        var variables = await GetLiveVariablesAsync(credentials, project.Value!, environmentId, serviceId, cancellationToken);
        if (variables.State != LiveReadState.Found)
        {
            return new LiveApplication(application.Id, variables.State, variables.Reason, [], null, null, null, null, null, null);
        }

        var serviceDomains = await GetServiceDomainsAsync(credentials, serviceId, environmentId, cancellationToken);
        if (serviceDomains.State != LiveReadState.Found)
        {
            // An empty list here would read as "this service has no public URL", which is an answer
            // DeployAt did not get. The whole application is unread rather than half-read.
            return new LiveApplication(application.Id, serviceDomains.State, serviceDomains.Reason, [], null, null, null, null, null, null);
        }

        var values = variables.Value!;
        var domains = new List<string>();
        void AddDomain(string? url)
        {
            if (url is not null && !domains.Contains(url, StringComparer.OrdinalIgnoreCase))
            {
                domains.Add(url);
            }
        }

        AddDomain(ResolvePublicServiceUrl(Value(values, "RAILWAY_PUBLIC_DOMAIN"), []));
        foreach (var domain in serviceDomains.Value!)
        {
            AddDomain(ResolvePublicServiceUrl(deploymentUrl: null, [domain]));
        }

        var privateHost = Value(values, "RAILWAY_PRIVATE_DOMAIN");
        var reason = privateHost is null ? "Railway did not report a private address for this service." : null;
        var port = int.TryParse(Value(values, "PORT"), out var parsed) && parsed is > 0 and <= 65535 ? parsed : (int?)null;

        return new LiveApplication(
            application.Id,
            LiveReadState.Found,
            reason,
            domains,
            port,
            privateHost,
            project.Value,
            environmentId,
            ServerUuid: null,
            DestinationUuid: null);
    }

    private async Task<LiveDatabase> ReadLiveDatabaseAsync(
        ProviderCredentials credentials,
        string databaseId,
        Dictionary<string, Outcome<string>> projects,
        CancellationToken cancellationToken)
    {
        if (!TryParseId(databaseId, out var serviceId, out var environmentId))
        {
            return new LiveDatabase(databaseId, null, LiveReadState.CouldNotRead,
                "No complete Railway service is recorded for this database, so DeployAt could not read it.", null);
        }

        var project = await GetProjectAsync(credentials, serviceId, projects, cancellationToken);
        if (project.State != LiveReadState.Found)
        {
            return new LiveDatabase(databaseId, null, project.State, project.Reason, null);
        }

        var variables = await GetLiveVariablesAsync(credentials, project.Value!, environmentId, serviceId, cancellationToken);
        if (variables.State != LiveReadState.Found)
        {
            return new LiveDatabase(databaseId, null, variables.State, variables.Reason, null);
        }

        foreach (var (key, engine, schemes) in DatabaseUrlVariables)
        {
            var url = Value(variables.Value!, key);
            if (url is null || (schemes is not null && !HasScheme(url, schemes)))
            {
                continue;
            }

            return new LiveDatabase(databaseId, engine, LiveReadState.Found, null, url);
        }

        // The service exists; only its address is missing. Railway omits a sealed variable from the
        // rendered map, so this is "could not look", not "there is no address" — the resolver says so.
        return new LiveDatabase(databaseId, null, LiveReadState.Found,
            "Railway did not return the connection address (it may be sealed).", null);
    }

    private async Task<Outcome<string>> GetProjectAsync(
        ProviderCredentials credentials,
        string serviceId,
        Dictionary<string, Outcome<string>> projects,
        CancellationToken cancellationToken)
    {
        if (projects.TryGetValue(serviceId, out var cached))
        {
            return cached;
        }

        Outcome<string> outcome;
        try
        {
            await using var gql = _graphQl.CreateSession(credentials);
            var result = await gql.Client.ServiceContext.ExecuteAsync(serviceId, cancellationToken);
            outcome = Classify(result, "find the project of this service") is { } failed
                ? failed.As<string>()
                : result.Data!.Service is null
                    ? Outcome<string>.Gone()
                    : string.IsNullOrWhiteSpace(result.Data.Service.ProjectId)
                        ? Outcome<string>.Unread("Railway did not say which project this service belongs to.")
                        : Outcome<string>.Found(result.Data.Service.ProjectId);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            outcome = Unreachable<string>(ex, "find the project of this service");
        }

        projects[serviceId] = outcome;
        return outcome;
    }

    private async Task<Outcome<IReadOnlyDictionary<string, string?>>> GetLiveVariablesAsync(
        ProviderCredentials credentials,
        string projectId,
        string environmentId,
        string serviceId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var gql = _graphQl.CreateSession(credentials);
            // Rendered, not unrendered: the app sees values, and a ${{...}} template is not a fact.
            var result = await gql.Client.GetVariables.ExecuteAsync(projectId, environmentId, serviceId, cancellationToken);
            if (Classify(result, "read this service's variables") is { } failed)
            {
                return failed.As<IReadOnlyDictionary<string, string?>>();
            }

            return Outcome<IReadOnlyDictionary<string, string?>>.Found(
                RailwayGraphQlMapping.ParseVariablesJson(result.Data!.Variables));
        }
        catch (System.Text.Json.JsonException)
        {
            return Outcome<IReadOnlyDictionary<string, string?>>.Unread(
                "Railway returned this service's variables in a shape DeployAt could not read.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Unreachable<IReadOnlyDictionary<string, string?>>(ex, "read this service's variables");
        }
    }

    private async Task<Outcome<IReadOnlyList<ServiceDomainSnapshot>>> GetServiceDomainsAsync(
        ProviderCredentials credentials,
        string serviceId,
        string environmentId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var gql = _graphQl.CreateSession(credentials);
            var result = await gql.Client.ServiceInstanceDomains.ExecuteAsync(serviceId, environmentId, cancellationToken);
            if (Classify(result, "read this service's domains") is { } failed)
            {
                return failed.As<IReadOnlyList<ServiceDomainSnapshot>>();
            }

            var domains = result.Data!.ServiceInstance?.Domains?.ServiceDomains?
                .Select(domain => new ServiceDomainSnapshot(domain.Domain, domain.SyncStatus))
                .ToArray() ?? [];
            return Outcome<IReadOnlyList<ServiceDomainSnapshot>>.Found(domains);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Unreachable<IReadOnlyList<ServiceDomainSnapshot>>(ex, "read this service's domains");
        }
    }

    /// <summary>
    /// Null when the result carries data and no error. Otherwise the outcome: <c>NotFound</c> only for
    /// Railway's own "service not found" error, <c>CouldNotRead</c> for every other error or an empty
    /// body. Railway's message is never copied into the reason.
    /// </summary>
    /// <remarks>
    /// <c>service(id)</c> and <c>serviceInstance(...)</c> are non-null in Railway's schema, so a
    /// deleted service arrives as an error with <c>data: null</c>, not as a null field. Any other
    /// error — "Not Authorized", a rate limit, a 500 — proves nothing about whether it exists.
    /// </remarks>
    private static Outcome<object>? Classify<T>(IOperationResult<T> result, string question)
        where T : class
    {
        if (result.Errors.Count > 0)
        {
            return result.Errors.Any(IsServiceNotFound)
                ? Outcome<object>.Gone()
                : Outcome<object>.Unread($"Railway returned an error when DeployAt tried to {question}.");
        }

        return result.Data is null
            ? Outcome<object>.Unread($"Railway returned an empty response when DeployAt tried to {question}.")
            : null;
    }

    private static bool IsServiceNotFound(IClientError error) =>
        error.Message is { } message &&
        message.Contains("not found", StringComparison.OrdinalIgnoreCase) &&
        message.Contains("service", StringComparison.OrdinalIgnoreCase) &&
        // A transport failure is reported as a client error too; only Railway's own answer counts.
        error.Exception is null;

    private static Outcome<T> Unreachable<T>(Exception ex, string question) =>
        // HttpClient reports its own timeout as a TaskCanceledException; only the caller's token means
        // "stop". A request that never completed proves nothing about the service.
        Outcome<T>.Unread($"DeployAt got no usable answer from Railway when it tried to {question} ({ex.GetType().Name}).");

    private static bool TryParseId(string? id, out string serviceId, out string environmentId)
    {
        serviceId = environmentId = string.Empty;
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        try
        {
            (serviceId, environmentId) = RailwayApiSupport.ParseProviderProjectId(id);
            return true;
        }
        catch (DeployAIException)
        {
            return false;
        }
    }

    private static string? Value(IReadOnlyDictionary<string, string?> variables, string key) =>
        variables.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static bool HasScheme(string url, string[] schemes) =>
        schemes.Any(scheme => url.StartsWith(scheme + "://", StringComparison.OrdinalIgnoreCase));

    private static LiveApplication UnreadRailwayApplication(string id, string reason) =>
        new(id, LiveReadState.CouldNotRead, reason, [], null, null, null, null, null, null);

    /// <summary>One read's answer: a value when found, otherwise why not.</summary>
    private readonly record struct Outcome<T>(T? Value, LiveReadState State, string? Reason)
    {
        public static Outcome<T> Found(T value) => new(value, LiveReadState.Found, null);

        public static Outcome<T> Gone() =>
            new(default, LiveReadState.NotFound, "This service no longer exists on Railway.");

        public static Outcome<T> Unread(string reason) => new(default, LiveReadState.CouldNotRead, reason);

        public Outcome<TOther> As<TOther>() => new(default, State, Reason);
    }
}
