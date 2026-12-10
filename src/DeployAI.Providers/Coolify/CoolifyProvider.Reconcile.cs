using System.Globalization;
using System.Net;
using System.Text.Json;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// The read side of the Coolify reconciler (plan item 3.8, doc 14 §2.5): what Coolify has right now
/// for each application and database an app is made of, read on every deploy so a reference such as
/// a service's private host or a datastore's internal URL resolves against the live resource.
/// </summary>
/// <remarks>
/// One request per resource. The project walk (<c>GET projects</c> plus one environments listing
/// per project) is the expensive part, so it runs only for an application whose placement the
/// caller does not already know, and at most once per Coolify environment within one read.
/// <para>
/// Each resource answers for itself: a 404 is <see cref="LiveReadState.NotFound"/>, and every other
/// failure — another status, a timeout, a body that does not parse — is
/// <see cref="LiveReadState.CouldNotRead"/> with the reason. A later Apply acts on NotFound by
/// creating; reporting an unreachable database as NotFound would create a second one.
/// </para>
/// </remarks>
public sealed partial class CoolifyProvider : IProviderAppReconciler
{
    private static readonly JsonSerializerOptions LiveStateJson = new(JsonSerializerDefaults.Web);

    public async Task<ProviderLiveState> ReadLiveStateAsync(
        ProviderCredentials credentials,
        LiveStateRequest request,
        CancellationToken cancellationToken)
    {
        CoolifyApiSupport.CoolifySession session;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var reason = $"The Coolify connection could not be read ({ex.GetType().Name}).";
            return new ProviderLiveState(
                request.Applications.Select(app => UnreadApplication(app.Id, reason)).ToList(),
                request.DatabaseIds.Select(id => new LiveDatabase(id, null, LiveReadState.CouldNotRead, reason, null)).ToList());
        }

        var placements = new Dictionary<int, PlacementLookup>();
        var applications = new List<LiveApplication>(request.Applications.Count);
        foreach (var application in request.Applications)
        {
            applications.Add(await ReadLiveApplicationAsync(session, application, placements, cancellationToken));
        }

        var databases = new List<LiveDatabase>(request.DatabaseIds.Count);
        foreach (var databaseId in request.DatabaseIds)
        {
            databases.Add(await ReadLiveDatabaseAsync(session, databaseId, cancellationToken));
        }

        return new ProviderLiveState(applications, databases);
    }

    private async Task<LiveApplication> ReadLiveApplicationAsync(
        CoolifyApiSupport.CoolifySession session,
        LiveApplicationRequest application,
        Dictionary<int, PlacementLookup> placements,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(application.Id))
        {
            return UnreadApplication(application.Id, "No Coolify application is recorded for this service.");
        }

        HttpStatusCode status;
        string body;
        try
        {
            using var request = CreateRequest(HttpMethod.Get, session, $"applications/{application.Id}");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient reports its own timeout as a TaskCanceledException; only the caller's token
            // means "stop". A connection that never completed proves nothing about the application.
            return UnreadApplication(application.Id, $"DeployAI could not reach Coolify to read this application ({ex.GetType().Name}).");
        }

        if (status == HttpStatusCode.NotFound)
        {
            return new LiveApplication(application.Id, LiveReadState.NotFound,
                "This application no longer exists on Coolify.", [], null, null, null, null, null, null);
        }

        if ((int)status is < 200 or > 299)
        {
            return UnreadApplication(application.Id, $"Coolify answered {(int)status} when asked for this application.");
        }

        LiveApplicationPayload payload;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return UnreadApplication(application.Id, "Coolify returned an application DeployAI could not read.");
            }

            payload = LiveApplicationPayload.From(document.RootElement);
        }
        catch (JsonException)
        {
            return UnreadApplication(application.Id, "Coolify returned an application DeployAI could not read.");
        }

        var projectUuid = application.Placement?.ProjectUuid;
        var environmentUuid = application.Placement?.EnvironmentUuid;
        string? reason = null;
        if (application.Placement is null)
        {
            var lookup = await LookUpPlacementAsync(session, payload.EnvironmentId, placements, cancellationToken);
            projectUuid = lookup.ProjectUuid;
            environmentUuid = lookup.EnvironmentUuid;
            reason = lookup.Reason;
        }

        return new LiveApplication(
            application.Id,
            LiveReadState.Found,
            reason,
            payload.Domains,
            payload.Port,
            // Coolify attaches every resource to its destination's Docker network under its uuid as
            // a network alias (docs/research/coolify-api.md §5), so the uuid is the private host.
            application.Id,
            projectUuid,
            environmentUuid,
            payload.ServerUuid,
            payload.DestinationUuid);
    }

    /// <summary>
    /// Finds the project and environment holding <paramref name="environmentId"/>, once per
    /// environment per read: the walk lists every project and asks each for its environments.
    /// </summary>
    private async Task<PlacementLookup> LookUpPlacementAsync(
        CoolifyApiSupport.CoolifySession session,
        int? environmentId,
        Dictionary<int, PlacementLookup> placements,
        CancellationToken cancellationToken)
    {
        if (environmentId is not int id)
        {
            return new PlacementLookup(null, null,
                "Coolify did not say which environment this application lives in, so its project is unknown.");
        }

        if (placements.TryGetValue(id, out var cached))
        {
            return cached;
        }

        PlacementLookup lookup;
        try
        {
            var (resolved, unreadProjects) = await WalkProjectsForEnvironmentAsync(session, id, cancellationToken);
            lookup = resolved is { } found
                ? new PlacementLookup(found.ProjectUuid, found.EnvironmentUuid, null)
                : unreadProjects > 0
                    ? new PlacementLookup(null, null,
                        $"DeployAI could not list the environments of {unreadProjects} Coolify project(s), so this application's project is unknown.")
                    : new PlacementLookup(null, null,
                        $"No Coolify project lists environment {id}, so this application's project is unknown.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            lookup = new PlacementLookup(null, null,
                $"DeployAI could not list Coolify's projects to find where this application lives ({ex.GetType().Name}).");
        }

        placements[id] = lookup;
        return lookup;
    }

    private async Task<LiveDatabase> ReadLiveDatabaseAsync(
        CoolifyApiSupport.CoolifySession session,
        string databaseId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(databaseId))
        {
            return new LiveDatabase(databaseId, null, LiveReadState.CouldNotRead,
                "No Coolify database is recorded for this datastore.", null);
        }

        HttpStatusCode status;
        string body;
        try
        {
            using var response = await SendDatabaseReadAsync(session, databaseId, cancellationToken);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new LiveDatabase(databaseId, null, LiveReadState.CouldNotRead,
                $"DeployAI could not reach Coolify to read this database ({ex.GetType().Name}).", null);
        }

        if (status == HttpStatusCode.NotFound)
        {
            return new LiveDatabase(databaseId, null, LiveReadState.NotFound,
                "This database no longer exists on Coolify.", null);
        }

        if ((int)status is < 200 or > 299)
        {
            return new LiveDatabase(databaseId, null, LiveReadState.CouldNotRead,
                $"Coolify answered {(int)status} when asked for this database.", null);
        }

        CoolifyDatabaseDetails? details;
        try
        {
            details = JsonSerializer.Deserialize<CoolifyDatabaseDetails>(body, LiveStateJson);
        }
        catch (JsonException)
        {
            details = null;
        }

        if (details is null)
        {
            return new LiveDatabase(databaseId, null, LiveReadState.CouldNotRead,
                "Coolify returned a database DeployAI could not read.", null);
        }

        var engine = ToDatastoreEngine(details.DatabaseType);
        if (string.IsNullOrWhiteSpace(details.InternalDbUrl))
        {
            return new LiveDatabase(databaseId, engine, LiveReadState.CouldNotRead,
                "Coolify returned no internal address for this database", null);
        }

        return new LiveDatabase(databaseId, engine, LiveReadState.Found, null, details.InternalDbUrl);
    }

    /// <summary>Maps Coolify's prefixed <c>database_type</c> ("standalone-postgresql") to an engine; null when it is one DeployAI does not model.</summary>
    private static DatastoreEngine? ToDatastoreEngine(string? databaseType)
    {
        var value = databaseType?.Trim().ToLowerInvariant() ?? string.Empty;
        return value switch
        {
            _ when value.Contains("postgres", StringComparison.Ordinal) => DatastoreEngine.Postgres,
            _ when value.Contains("redis", StringComparison.Ordinal) => DatastoreEngine.Redis,
            _ when value.Contains("mariadb", StringComparison.Ordinal) => DatastoreEngine.MariaDb,
            _ when value.Contains("mysql", StringComparison.Ordinal) => DatastoreEngine.MySql,
            _ when value.Contains("mongo", StringComparison.Ordinal) => DatastoreEngine.MongoDb,
            _ => null
        };
    }

    private static LiveApplication UnreadApplication(string id, string reason) =>
        new(id, LiveReadState.CouldNotRead, reason, [], null, null, null, null, null, null);

    private readonly record struct PlacementLookup(string? ProjectUuid, string? EnvironmentUuid, string? Reason);

    /// <summary>The fields of <c>GET applications/{uuid}</c> the live read uses, read tolerantly.</summary>
    private sealed record LiveApplicationPayload(
        IReadOnlyList<string> Domains,
        int? Port,
        int? EnvironmentId,
        string? DestinationUuid,
        string? ServerUuid)
    {
        public static LiveApplicationPayload From(JsonElement root)
        {
            // The destination's nesting (destination.uuid, destination.server.uuid) is not yet
            // confirmed against a live v4.7 instance; whatever is absent stays null rather than being
            // filled from a server list, which would be a guess on any multi-server instance.
            string? destinationUuid = null;
            string? serverUuid = null;
            if (root.TryGetProperty("destination", out var destination) && destination.ValueKind == JsonValueKind.Object)
            {
                destinationUuid = ReadString(destination, "uuid");
                if (destination.TryGetProperty("server", out var server) && server.ValueKind == JsonValueKind.Object)
                {
                    serverUuid = ReadString(server, "uuid");
                }
            }

            return new LiveApplicationPayload(
                SplitDomains(ReadString(root, "fqdn")),
                FirstPort(ReadString(root, "ports_exposes")),
                ReadInt(root, "environment_id"),
                destinationUuid,
                serverUuid);
        }

        /// <summary>
        /// Coolify stores every domain of an application in one comma-separated <c>fqdn</c>, the
        /// primary first — the sslip.io one it generated and any custom one alike. Each is kept, as a
        /// URL with a scheme and no trailing slash, in Coolify's order.
        /// </summary>
        private static IReadOnlyList<string> SplitDomains(string? fqdn)
        {
            if (string.IsNullOrWhiteSpace(fqdn))
            {
                return [];
            }

            var domains = new List<string>();
            foreach (var part in fqdn.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var url = NormalizeUrl(part)?.TrimEnd('/');
                if (!string.IsNullOrWhiteSpace(url) &&
                    !domains.Contains(url, StringComparer.OrdinalIgnoreCase))
                {
                    domains.Add(url);
                }
            }

            return domains;
        }

        /// <summary><c>ports_exposes</c> is a comma-separated list ("8080,9000"); the first is the one Coolify routes to.</summary>
        private static int? FirstPort(string? portsExposes)
        {
            if (string.IsNullOrWhiteSpace(portsExposes))
            {
                return null;
            }

            var first = portsExposes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault();
            return int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
                ? port
                : null;
        }

        private static string? ReadString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value)
                ? value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetRawText(),
                    _ => null
                }
                : null;

        private static int? ReadInt(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            {
                return number;
            }

            return value.ValueKind == JsonValueKind.String &&
                   int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }
    }
}
