using System.Net.Http.Json;
using System.Text.RegularExpressions;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Creates MySQL, MariaDB and MongoDB beside an app (plan item 3.27), through the same placement
/// and the same "is it already there?" read the Postgres path uses. Field names follow Coolify's
/// OpenAPI (<c>docs/research/coolify-api.md</c> §2.6); none is yet confirmed on a live instance.
/// </summary>
public sealed partial class CoolifyProvider : IProviderDatastoreProvisioning
{
    // An image tag and nothing else. A version read from a compose file can be "${MYSQL_VERSION}"
    // or carry a digest; sending that as `image` would hand Coolify an image it cannot pull, so
    // anything else leaves Coolify's default image.
    private static readonly Regex PlainImageTag = new("^[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant);

    public async Task<ProvisionedDatabaseService?> EnsureDatastoreAsync(
        ProviderCredentials credentials,
        string appProviderProjectId,
        DatastoreEngine engine,
        string? preferredName,
        string? version,
        CancellationToken cancellationToken)
    {
        switch (engine)
        {
            case DatastoreEngine.Postgres:
                return await EnsurePostgresAsync(credentials, appProviderProjectId, preferredName, cancellationToken);
            case DatastoreEngine.Redis:
                return await EnsureRedisAsync(credentials, appProviderProjectId, cancellationToken);
            case DatastoreEngine.MySql:
            case DatastoreEngine.MariaDb:
            case DatastoreEngine.MongoDb:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(engine), engine, "Coolify cannot create this datastore engine.");
        }

        var engineValue = DatastoreEngineValues.ToValue(engine);
        var session = CoolifyApiSupport.ParseSession(credentials);
        var application = await GetApplicationContextAsync(session, appProviderProjectId, cancellationToken);
        if (application is null)
        {
            return null;
        }

        var name = string.IsNullOrWhiteSpace(preferredName)
            ? $"{SanitizeResourceName(application.Name)}-{engineValue}"
            : SanitizeResourceName(preferredName);

        var existing = await FindExistingDatastoreAsync(session, application, engineValue, name, cancellationToken);
        if (existing is not null)
        {
            await ReassertDatabaseLimitsAsync(session, existing.ServiceId, cancellationToken);
            return existing;
        }

        var body = new Dictionary<string, object?>
        {
            ["server_uuid"] = application.ServerUuid,
            ["project_uuid"] = application.ProjectUuid,
            ["environment_name"] = application.EnvironmentName,
            ["environment_uuid"] = application.EnvironmentUuid,
            ["name"] = name,
            ["instant_deploy"] = true
        };
        CoolifyApiSupport.ApplyContainerLimits(body, session);
        await PlaceDatabaseAsync(body, session, application, cancellationToken);

        // Passwords are left for Coolify to generate: DeployAt reads them back through the
        // database's internal URL and never chooses, sends or logs one.
        // MySQL refuses a user name over 32 characters and a database name over 64, so a long app
        // name would make the container fail its first start with nothing in the deploy log.
        var databaseName = Truncate(name.Replace('-', '_'), 64);
        var userName = Truncate(databaseName, 32);
        switch (engine)
        {
            case DatastoreEngine.MySql:
                body["mysql_database"] = databaseName;
                body["mysql_user"] = userName;
                break;
            case DatastoreEngine.MariaDb:
                body["mariadb_database"] = databaseName;
                body["mariadb_user"] = userName;
                break;
            case DatastoreEngine.MongoDb:
                body["mongo_initdb_database"] = databaseName;
                break;
        }

        if (!string.IsNullOrWhiteSpace(version) && PlainImageTag.IsMatch(version))
        {
            body["image"] = $"{engineValue}:{version}";
        }

        using var request = CreateRequest(HttpMethod.Post, session, $"databases/{engineValue}");
        request.Content = JsonContent.Create(body);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not create {DatastoreDisplayName(engine)} on Coolify ({(int)response.StatusCode}).");
        }

        // A 2xx from a proxy or error page that is not JSON must read as a Coolify failure, not
        // escape as a raw JsonException the caller cannot classify.
        CoolifyUuidResponse? created;
        try
        {
            created = System.Text.Json.JsonSerializer.Deserialize<CoolifyUuidResponse>(
                responseBody, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        }
        catch (System.Text.Json.JsonException)
        {
            throw new DeployAIException("coolify_api_error", "Coolify's reply to the database create could not be read.");
        }

        if (string.IsNullOrWhiteSpace(created?.Uuid))
        {
            throw new DeployAIException("coolify_api_error", "Coolify did not return a database id.");
        }

        return new ProvisionedDatabaseService(created.Uuid, name, application.ProjectUuid!, application.EnvironmentUuid!);
    }

    /// <summary>
    /// The database with this name and engine already in the app's environment, or null when
    /// Coolify listed its databases and none matched.
    /// </summary>
    /// <exception cref="DeployAIException">The list could not be read.</exception>
    /// <remarks>
    /// Unlike the Postgres lookup, a list that cannot be read throws rather than answering "none":
    /// treating "could not look" as "not there" creates a second database on every retry while the
    /// app keeps pointing at the first.
    /// </remarks>
    private async Task<ProvisionedDatabaseService?> FindExistingDatastoreAsync(
        CoolifyApiSupport.CoolifySession session,
        CoolifyApplicationContext application,
        string engineValue,
        string name,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, "databases");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                $"Could not list Coolify databases to check for an existing one ({(int)response.StatusCode}).");
        }

        List<CoolifyDatabaseSummary> databases;
        try
        {
            databases = await response.Content.ReadFromJsonAsync<List<CoolifyDatabaseSummary>>(cancellationToken) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            throw new DeployAIException(
                "coolify_api_error",
                "Coolify's database list could not be read to check for an existing one.");
        }

        var match = databases.FirstOrDefault(database =>
            database.IsEngine(engineValue) &&
            string.Equals(database.Name, name, StringComparison.OrdinalIgnoreCase) &&
            // Same name in another environment is another app's database (staging beside
            // production). An environment either side did not report cannot rule it out.
            // On DeployAt's shared Coolify (6.1) an unreported environment rules it out instead.
            session.MayReuseAcross(database.EnvironmentId, application.EnvironmentId));

        return match?.Uuid is { Length: > 0 } uuid
            ? new ProvisionedDatabaseService(uuid, match.Name ?? name, application.ProjectUuid!, application.EnvironmentUuid!)
            : null;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength].TrimEnd('_');

    private static string DatastoreDisplayName(DatastoreEngine engine) => engine switch
    {
        DatastoreEngine.MySql => "MySQL",
        DatastoreEngine.MariaDb => "MariaDB",
        DatastoreEngine.MongoDb => "MongoDB",
        _ => engine.ToString()
    };
}
