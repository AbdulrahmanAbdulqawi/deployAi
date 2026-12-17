using System.Net.Http.Json;
using System.Text.Json.Serialization;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using Microsoft.Extensions.Logging;

namespace DeployAI.Providers.Coolify;

public sealed partial class CoolifyProvider : IProviderDatabaseProvisioning, IProviderApplicationUrlResolver
{
    public async Task<ProvisionedDatabaseService?> EnsurePostgresAsync(
        ProviderCredentials credentials,
        string appProviderProjectId,
        string? postgresDatabaseName,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var application = await GetApplicationContextAsync(session, appProviderProjectId, cancellationToken);
        if (application is null)
        {
            return null;
        }

        var existing = await FindExistingPostgresAsync(session, application, postgresDatabaseName, cancellationToken);
        if (existing is not null)
        {
            await ReassertDatabaseLimitsAsync(session, existing.ServiceId, cancellationToken);
            return existing;
        }

        var databaseName = string.IsNullOrWhiteSpace(postgresDatabaseName)
            ? $"{SanitizeResourceName(application.Name)}-postgres"
            : SanitizeResourceName(postgresDatabaseName);

        var body = new Dictionary<string, object?>
        {
            ["server_uuid"] = application.ServerUuid,
            ["project_uuid"] = application.ProjectUuid,
            ["environment_name"] = application.EnvironmentName,
            ["environment_uuid"] = application.EnvironmentUuid,
            ["name"] = databaseName,
            ["postgres_db"] = databaseName.Replace('-', '_'),
            ["postgres_user"] = databaseName.Replace('-', '_'),
            ["instant_deploy"] = true
        };
        CoolifyApiSupport.ApplyContainerLimits(body, session);
        await PlaceDatabaseAsync(body, session, application, cancellationToken);

        using var request = CreateRequest(HttpMethod.Post, session, "databases/postgresql");
        request.Content = JsonContent.Create(body);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not create PostgreSQL on Coolify ({(int)response.StatusCode}).");
        }

        var created = await response.Content.ReadFromJsonAsync<CoolifyUuidResponse>(cancellationToken);
        if (string.IsNullOrWhiteSpace(created?.Uuid))
        {
            throw new DeployAIException("coolify_api_error", "Coolify did not return a database id.");
        }

        return new ProvisionedDatabaseService(
            created.Uuid,
            databaseName,
            application.ProjectUuid,
            application.EnvironmentUuid);
    }

    public Task<ProvisionedDatabaseService?> EnsureRedisAsync(
        ProviderCredentials credentials,
        string appProviderProjectId,
        CancellationToken cancellationToken)
    {
        return EnsureRedisInternalAsync(credentials, appProviderProjectId, cancellationToken);
    }

    public async Task DeleteDatabaseAsync(
        ProviderCredentials credentials,
        string databaseProviderProjectId,
        CancellationToken cancellationToken)
    {
        var databaseUuid = ParseDatabaseUuid(databaseProviderProjectId);
        var session = CoolifyApiSupport.ParseSession(credentials);
        using var request = CreateRequest(
            HttpMethod.Delete,
            session,
            // Without the cleanup flags the database's data volume outlives it.
            $"databases/{databaseUuid}{CoolifyApiSupport.ResourceCleanupQuery}");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        // Already deleted is success: a retried teardown must be able to finish.
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not delete Coolify database ({(int)response.StatusCode}).");
        }
    }

    /// <summary>
    /// Plan item 6.3: holds a database that already exists on DeployAt's own servers to the container
    /// limits, because the ensure runs every deploy and a database created before the limits existed is
    /// otherwise unlimited for good. A no-op on any Coolify the user connected.
    /// </summary>
    /// <remarks>
    /// Advisory: <c>PATCH /databases/{uuid}</c> with <c>limits_*</c> is in Coolify's spec but not yet
    /// confirmed on a live instance (docs/research/coolify-api.md §2.6), and a refusal must not take a
    /// working app's database out of a deploy, so a failure is logged and the ensure goes on. Coolify
    /// writes the limits into the container when it next starts; this does not restart the database.
    /// </remarks>
    private async Task ReassertDatabaseLimitsAsync(
        CoolifyApiSupport.CoolifySession session,
        string databaseUuid,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>();
        if (!CoolifyApiSupport.ApplyContainerLimits(body, session))
        {
            return;
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Patch, session, $"databases/{databaseUuid}");
            request.Content = JsonContent.Create(body);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Coolify refused the container limits for database {DatabaseUuid} ({Status}); it keeps the limits it had.",
                    databaseUuid,
                    (int)response.StatusCode);
            }
        }
        catch (Exception ex) when (
            ex is HttpRequestException ||
            (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // HttpClient's own timeout is a TaskCanceledException that is not the caller's token; it escaped
            // the HttpRequestException catch and failed an ensure whose database was already there. Advisory,
            // like a refusal: the caller's own cancellation still propagates.
            _logger.LogWarning(ex, "Could not send the container limits for database {DatabaseUuid}.", databaseUuid);
        }
    }

    private async Task<ProvisionedDatabaseService?> EnsureRedisInternalAsync(
        ProviderCredentials credentials,
        string appProviderProjectId,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var application = await GetApplicationContextAsync(session, appProviderProjectId, cancellationToken);
        if (application is null)
        {
            return null;
        }

        var existing = await FindExistingRedisAsync(session, application, cancellationToken);
        if (existing is not null)
        {
            await ReassertDatabaseLimitsAsync(session, existing.ServiceId, cancellationToken);
            return existing;
        }

        var databaseName = $"{SanitizeResourceName(application.Name)}-redis";
        var body = new Dictionary<string, object?>
        {
            ["server_uuid"] = application.ServerUuid,
            ["project_uuid"] = application.ProjectUuid,
            ["environment_name"] = application.EnvironmentName,
            ["environment_uuid"] = application.EnvironmentUuid,
            ["name"] = databaseName,
            ["instant_deploy"] = true
        };
        CoolifyApiSupport.ApplyContainerLimits(body, session);
        await PlaceDatabaseAsync(body, session, application, cancellationToken);

        using var createRequest = CreateRequest(HttpMethod.Post, session, "databases/redis");
        createRequest.Content = JsonContent.Create(body);
        var response = await _httpClient.SendAsync(createRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not create Redis on Coolify ({(int)response.StatusCode}).");
        }

        var created = await response.Content.ReadFromJsonAsync<CoolifyUuidResponse>(cancellationToken);
        if (string.IsNullOrWhiteSpace(created?.Uuid))
        {
            throw new DeployAIException("coolify_api_error", "Coolify did not return a database id.");
        }

        return new ProvisionedDatabaseService(
            created.Uuid,
            databaseName,
            application.ProjectUuid,
            application.EnvironmentUuid);
    }

    public async Task LinkDatabaseVariablesAsync(
        ProviderCredentials credentials,
        string appProviderProjectId,
        IReadOnlyList<DatabaseVariableLink> links,
        CancellationToken cancellationToken)
    {
        if (links.Count == 0)
        {
            return;
        }

        var session = CoolifyApiSupport.ParseSession(credentials);

        // Every database is read first and every variable then goes out in one /envs/bulk. This
        // used to PATCH once per key -- and twice for DATABASE_URL -- on every deploy. Keyed
        // ordinally, last write wins, which is what the per-key loop did when an explicit link
        // and DATABASE_URL's POSTGRES_URL twin named the same key; the batch itself refuses a
        // repeated key, so the collapse has to happen here.
        var requests = new Dictionary<string, UpsertProviderEnvVarRequest>(StringComparer.Ordinal);
        foreach (var link in links)
        {
            var database = await GetDatabaseAsync(session, link.ReferenceValue, cancellationToken);
            var connectionString = ResolvePostgresConnectionString(database)
                ?? ResolveRedisConnectionString(database);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                continue;
            }

            // ConnectionStrings__* keys land in ASP.NET configuration, where Npgsql needs
            // keyword syntax and StackExchange.Redis needs host:port — a postgres:// or
            // redis:// URI fails at runtime. URL-style keys (DATABASE_URL) keep the URI.
            var value = link.Key.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase)
                ? ConvertUriToDotnetConnectionString(connectionString)
                : connectionString;

            requests[link.Key] = new UpsertProviderEnvVarRequest(link.Key, value, ProviderEnvVarTypes.Plain, []);

            if (string.Equals(link.Key, "DATABASE_URL", StringComparison.OrdinalIgnoreCase))
            {
                requests["POSTGRES_URL"] = new UpsertProviderEnvVarRequest(
                    "POSTGRES_URL", connectionString, ProviderEnvVarTypes.Plain, []);
            }
        }

        await UpsertEnvVarsAsync(credentials, appProviderProjectId, requests.Values.ToList(), cancellationToken);

        // Applications provisioned before the /envs/bulk fix still carry duplicate records, and
        // this is both the path that created them and the one where they do the most damage: a
        // stale second DATABASE_URL points the container at a database that may have been
        // decommissioned. Repairing here means an affected app is fixed by being deployed, rather
        // than by someone opening Coolify's UI and deleting rows by hand.
        await ReconcileDuplicateEnvVarsAsync(session, appProviderProjectId, cancellationToken);
    }

    /// <summary>
    /// postgres://user:pass@host:5432/db → Host=host;Port=5432;Database=db;Username=user;Password=pass
    /// redis://:pass@host:6379 → host:6379,password=pass. Anything that isn't one of those
    /// URIs passes through untouched — it may already be in the right shape.
    /// </summary>
    /// <remarks>
    /// Delegates to Core's <see cref="ConnectionStringFormats.ToDotnet"/>: the two were copies, and a
    /// copy fixed in one place is a reference that resolves differently depending on who wrote it.
    /// </remarks>
    internal static string ConvertUriToDotnetConnectionString(string connectionString) =>
        ConnectionStringFormats.ToDotnet(connectionString);

    /// <summary>Strips a trailing "|env" suffix (if present) to get the raw Coolify database uuid.</summary>
    private static string ParseDatabaseUuid(string databaseProviderProjectId)
    {
        var separatorIndex = databaseProviderProjectId.IndexOf('|', StringComparison.Ordinal);
        return separatorIndex < 0
            ? databaseProviderProjectId
            : databaseProviderProjectId[..separatorIndex];
    }

    /// <summary>Builds a Redis connection URL from Coolify's database details, preferring the internal Docker URL if Coolify returned one.</summary>
    private static string? ResolveRedisConnectionString(CoolifyDatabaseDetails? database)
    {
        if (database is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(database.InternalDbUrl))
        {
            return database.InternalDbUrl;
        }

        if (!string.IsNullOrWhiteSpace(database.RedisPassword) &&
            !string.IsNullOrWhiteSpace(database.RedisHost))
        {
            var port = database.RedisPort ?? 6379;
            return $"redis://:{database.RedisPassword}@{database.RedisHost}:{port}";
        }

        return null;
    }

    /// <summary>Builds a Postgres connection URL from Coolify's database details, preferring Coolify's own connection string field, then internal Docker URL, then assembling from individual fields.</summary>
    private static string? ResolvePostgresConnectionString(CoolifyDatabaseDetails? database)
    {
        if (database is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(database.PostgresConnectionString))
        {
            return database.PostgresConnectionString;
        }

        if (!string.IsNullOrWhiteSpace(database.InternalDbUrl))
        {
            return database.InternalDbUrl;
        }

        if (string.IsNullOrWhiteSpace(database.PostgresUser) ||
            string.IsNullOrWhiteSpace(database.PostgresPassword) ||
            string.IsNullOrWhiteSpace(database.PostgresHost) ||
            string.IsNullOrWhiteSpace(database.PostgresDb))
        {
            return null;
        }

        var port = database.PostgresPort ?? 5432;
        return $"postgres://{database.PostgresUser}:{database.PostgresPassword}@{database.PostgresHost}:{port}/{database.PostgresDb}";
    }

    public async Task<string?> ResolveApplicationUrlAsync(
        ProviderCredentials credentials,
        string applicationUuid,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var application = await TryGetApplicationAsync(session, applicationUuid, cancellationToken);
        return NormalizeUrl(application?.Fqdn);
    }

    private async Task<ProvisionedDatabaseService?> FindExistingPostgresAsync(
        CoolifyApiSupport.CoolifySession session,
        CoolifyApplicationContext application,
        string? postgresDatabaseName,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, "databases");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var databases = await response.Content.ReadFromJsonAsync<List<CoolifyDatabaseSummary>>(cancellationToken) ?? [];
        var desiredName = string.IsNullOrWhiteSpace(postgresDatabaseName)
            ? $"{SanitizeResourceName(application.Name)}-postgres"
            : SanitizeResourceName(postgresDatabaseName);

        var match = databases.FirstOrDefault(database =>
            database.IsEngine("postgresql") &&
            session.MayReuseAcross(database.EnvironmentId, application.EnvironmentId) &&
            (string.Equals(database.Name, desiredName, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(database.Uuid, desiredName, StringComparison.OrdinalIgnoreCase)));

        return match?.Uuid is { Length: > 0 } uuid
            ? new ProvisionedDatabaseService(uuid, match.Name ?? desiredName, application.ProjectUuid, application.EnvironmentUuid)
            : null;
    }

    private async Task<ProvisionedDatabaseService?> FindExistingRedisAsync(
        CoolifyApiSupport.CoolifySession session,
        CoolifyApplicationContext application,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, "databases");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var databases = await response.Content.ReadFromJsonAsync<List<CoolifyDatabaseSummary>>(cancellationToken) ?? [];
        var desiredName = $"{SanitizeResourceName(application.Name)}-redis";

        var match = databases.FirstOrDefault(database =>
            database.IsEngine("redis") &&
            session.MayReuseAcross(database.EnvironmentId, application.EnvironmentId) &&
            (string.Equals(database.Name, desiredName, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(database.Uuid, desiredName, StringComparison.OrdinalIgnoreCase)));

        return match?.Uuid is { Length: > 0 } uuid
            ? new ProvisionedDatabaseService(uuid, match.Name ?? desiredName, application.ProjectUuid, application.EnvironmentUuid)
            : null;
    }

    /// <summary>Fetches an application's project/server/environment context needed to provision a database alongside it, defaulting the environment to "production" if Coolify doesn't report one.</summary>
    private async Task<CoolifyApplicationContext?> GetApplicationContextAsync(
        CoolifyApiSupport.CoolifySession session,
        string applicationUuid,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, $"applications/{applicationUuid}");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning("DB-PROVISION: GET applications/{Uuid} -> {Status}. Body: {Body}",
                applicationUuid, (int)response.StatusCode, body[..Math.Min(300, body.Length)]);
            return null;
        }

        var application = await response.Content.ReadFromJsonAsync<CoolifyApplicationContext>(cancellationToken);
        if (application is null || string.IsNullOrWhiteSpace(application.Uuid))
        {
            _logger.LogWarning("DB-PROVISION: application {Uuid} returned no uuid.", applicationUuid);
            return null;
        }

        // Coolify's application payload does not carry project_uuid / server_uuid / environment_name
        // directly — only a numeric environment_id and a destination. Resolve the rest so we can
        // create databases in the same project/environment/server as the app. The server is named
        // under destination.server (Coolify 4.7.10); "the only server" is the last resort, and a
        // Coolify with two skipped Internhub's database on DeployAt's own servers (2026-12-11).
        if (string.IsNullOrWhiteSpace(application.ServerUuid))
        {
            application.ServerUuid = application.DestinationServerUuid
                ?? await ResolveSingleServerUuidAsync(session, cancellationToken);
        }

        if ((string.IsNullOrWhiteSpace(application.ProjectUuid) ||
             string.IsNullOrWhiteSpace(application.EnvironmentName)) &&
            application.EnvironmentId is int environmentId)
        {
            var (resolved, unreadProjects) = await WalkProjectsForEnvironmentAsync(session, environmentId, cancellationToken);
            if (resolved is not null)
            {
                application.ProjectUuid = resolved.Value.ProjectUuid;
                application.EnvironmentName = resolved.Value.EnvironmentName;
                application.EnvironmentUuid = resolved.Value.EnvironmentUuid;
            }
            else if (unreadProjects > 0)
            {
                // Plan item 3.48: a miss behind projects whose environments could not be listed is
                // "could not look", not "the app is nowhere". Returning null for it read downstream
                // as "nothing to provision", so the deploy said nothing while the database the app
                // needed was never created.
                throw new DeployAIException(
                    DatabaseProvisioningErrorCodes.PlacementUnreadable,
                    $"DeployAt could not read {unreadProjects} of your Coolify projects, so it could not find where this app lives to add its database next to it.");
            }
        }

        if (string.IsNullOrWhiteSpace(application.ProjectUuid) ||
            string.IsNullOrWhiteSpace(application.ServerUuid))
        {
            _logger.LogWarning(
                "DB-PROVISION: could not resolve project/server for app {Uuid} (env_id={EnvId} project={Project} server={Server}). Skipping DB provisioning.",
                applicationUuid, application.EnvironmentId, application.ProjectUuid, application.ServerUuid);
            return null;
        }

        application.EnvironmentName ??= "production";
        application.EnvironmentUuid ??= application.EnvironmentName;
        return application;
    }

    private async Task<CoolifyDatabaseDetails?> GetDatabaseAsync(
        CoolifyApiSupport.CoolifySession session,
        string databaseUuid,
        CancellationToken cancellationToken)
    {
        using var response = await SendDatabaseReadAsync(session, databaseUuid, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadFromJsonAsync<CoolifyDatabaseDetails>(cancellationToken);
    }

    /// <summary>
    /// The one <c>GET databases/{uuid}</c> both <see cref="GetDatabaseAsync"/> and the reconciler's
    /// live read send. The caller owns the response, so it can tell a 404 from any other failure —
    /// <see cref="GetDatabaseAsync"/> answers null to both.
    /// </summary>
    private async Task<HttpResponseMessage> SendDatabaseReadAsync(
        CoolifyApiSupport.CoolifySession session,
        string databaseUuid,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, $"databases/{databaseUuid}");
        return await _httpClient.SendAsync(request, cancellationToken);
    }

    /// <summary>Lowercases and strips non-alphanumeric characters to a Coolify-safe resource name, falling back to "app-postgres" if nothing usable remains.</summary>
    private static string SanitizeResourceName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "app-postgres";
        }

        var sanitized = new string(value
            .Trim()
            .ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray())
            .Trim('-');

        return string.IsNullOrWhiteSpace(sanitized) ? "app-postgres" : sanitized;
    }

    private sealed class CoolifyApplicationContext
    {
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("project_uuid")]
        public string? ProjectUuid { get; set; }

        [JsonPropertyName("server_uuid")]
        public string? ServerUuid { get; set; }

        [JsonPropertyName("environment_id")]
        public int? EnvironmentId { get; set; }

        [JsonPropertyName("environment_name")]
        public string? EnvironmentName { get; set; }

        [JsonPropertyName("environment_uuid")]
        public string? EnvironmentUuid { get; set; }

        /// <summary>
        /// The destination object as Coolify sends it, read as a raw element: its nesting is not confirmed
        /// on a live instance (the same caveat as <c>LiveApplicationPayload</c>), and a shape this did not
        /// expect must leave the destination unknown rather than fail the database create.
        /// </summary>
        [JsonPropertyName("destination")]
        public System.Text.Json.JsonElement? Destination { get; set; }

        /// <summary>The destination the app runs on, when Coolify said.</summary>
        public string? DestinationUuid =>
            Destination is { ValueKind: System.Text.Json.JsonValueKind.Object } destination &&
            destination.TryGetProperty("uuid", out var uuid) &&
            uuid.ValueKind == System.Text.Json.JsonValueKind.String
                ? uuid.GetString()
                : null;

        /// <summary>The server the app's destination is on (<c>destination.server.uuid</c>), when Coolify said.</summary>
        public string? DestinationServerUuid =>
            Destination is { ValueKind: System.Text.Json.JsonValueKind.Object } destination &&
            destination.TryGetProperty("server", out var server) &&
            server.ValueKind == System.Text.Json.JsonValueKind.Object &&
            server.TryGetProperty("uuid", out var uuid) &&
            uuid.ValueKind == System.Text.Json.JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(uuid.GetString())
                ? uuid.GetString()
                : null;

        /// <summary>The flat <c>destination_id</c>, read when the nested object is missing (review of 6.2).</summary>
        [JsonPropertyName("destination_id")]
        public System.Text.Json.JsonElement? DestinationIdRaw { get; set; }

        public long? DestinationId =>
            DestinationIdRaw is { ValueKind: System.Text.Json.JsonValueKind.Number } raw && raw.TryGetInt64(out var id) ? id
            : DestinationIdRaw is { ValueKind: System.Text.Json.JsonValueKind.String } text && long.TryParse(text.GetString(), out var parsed) ? parsed
            : Destination is { ValueKind: System.Text.Json.JsonValueKind.Object } nested && nested.TryGetProperty("id", out var nestedId) &&
              nestedId.ValueKind == System.Text.Json.JsonValueKind.Number && nestedId.TryGetInt64(out var n) ? n
            : null;
    }

    /// <summary>
    /// Names the destination a new database goes on: its app's, so the app can reach it by name, on
    /// DeployAt's servers (plan item 6.2). On a Coolify the user brought the body is left as it was.
    /// </summary>
    private async Task PlaceDatabaseAsync(
        Dictionary<string, object?> body,
        CoolifyApiSupport.CoolifySession session,
        CoolifyApplicationContext application,
        CancellationToken cancellationToken)
    {
        var beside = await DestinationBesideAsync(
            session, application.DestinationUuid, application.DestinationId, application.ServerUuid, "the database", cancellationToken);
        var destination = session.DestinationFor(beside, isDatabase: true);
        if (destination is not null)
        {
            body["destination_uuid"] = destination;
        }
    }

    private sealed class CoolifyDatabaseSummary
    {
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        /// <summary>
        /// Coolify reports the engine as <c>database_type</c> with a driver prefix —
        /// "standalone-postgresql", "standalone-redis". Reading a plain <c>type</c> left this null
        /// for every database, so the "does one already exist?" check never matched and each
        /// provisioning run created another copy of the same database.
        /// </summary>
        [JsonPropertyName("database_type")]
        public string? DatabaseType { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        /// <summary>The numeric environment the database lives in, as <c>GET databases</c> reports it.</summary>
        [JsonPropertyName("environment_id")]
        public int? EnvironmentId { get; set; }

        /// <summary>True when this is the given engine, whichever field and prefix Coolify used.</summary>
        public bool IsEngine(string engine)
        {
            foreach (var value in new[] { DatabaseType, Type })
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                var normalized = value.Trim().ToLowerInvariant();
                if (normalized == engine ||
                    normalized.EndsWith($"-{engine}", StringComparison.Ordinal) ||
                    normalized.Contains(engine, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class CoolifyDatabaseDetails
    {
        /// <summary>The engine with Coolify's driver prefix, e.g. "standalone-postgresql".</summary>
        [JsonPropertyName("database_type")]
        public string? DatabaseType { get; set; }

        [JsonPropertyName("postgres_connection_string")]
        public string? PostgresConnectionString { get; set; }

        [JsonPropertyName("internal_db_url")]
        public string? InternalDbUrl { get; set; }

        [JsonPropertyName("postgres_db")]
        public string? PostgresDb { get; set; }

        [JsonPropertyName("postgres_user")]
        public string? PostgresUser { get; set; }

        [JsonPropertyName("postgres_password")]
        public string? PostgresPassword { get; set; }

        [JsonPropertyName("postgres_host")]
        public string? PostgresHost { get; set; }

        [JsonPropertyName("postgres_port")]
        public int? PostgresPort { get; set; }

        [JsonPropertyName("is_public")]
        public bool? IsPublic { get; set; }

        [JsonPropertyName("public_port")]
        public int? PublicPort { get; set; }

        [JsonPropertyName("redis_password")]
        public string? RedisPassword { get; set; }

        [JsonPropertyName("redis_host")]
        public string? RedisHost { get; set; }

        [JsonPropertyName("redis_port")]
        public int? RedisPort { get; set; }
    }
}
