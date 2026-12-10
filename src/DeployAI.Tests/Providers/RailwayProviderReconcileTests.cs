using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Providers;
using DeployAI.Providers.Railway;
using Microsoft.Extensions.Logging;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Railway's live-state reader (plan item 3.19): one resource that cannot be read never fails
/// another, <c>NotFound</c> only when Railway says the service is gone, and a database's connection
/// URL — it holds the password — never reaches a log line. Payloads follow the shapes the committed
/// <c>GetVariables</c>, <c>ServiceContext</c> and <c>ServiceInstanceDomains</c> operations select.
/// </summary>
public class RailwayProviderReconcileTests
{
    private const string Password = "s3cr3t-railway-pw";
    private static readonly ProviderCredentials Credentials = new("token");

    private sealed class TestHttpClientFactory(MockHttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = handler.ToHttpClient();
            client.BaseAddress = new Uri(RailwayGraphQlClientFactory.GraphQlEndpoint);
            return client;
        }
    }

    private sealed class CapturingLogger : ILogger<RailwayProvider>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                Messages.AddRange(values.Select(v => $"{v.Key}={v.Value}"));
            }
        }
    }

    /// <summary>One captured GraphQL request: its operation and the variables it sent.</summary>
    private sealed record Sent(string Operation, JsonElement Variables);

    /// <summary>Routes by operation name and service id; a missing route answers 500.</summary>
    private sealed class FakeRailway
    {
        public List<Sent> Requests { get; } = [];
        public Dictionary<(string Operation, string ServiceId), Func<HttpResponseMessage>> Routes { get; } = [];

        public MockHttpMessageHandler Handler()
        {
            var handler = new MockHttpMessageHandler();
            handler.When(HttpMethod.Post, RailwayGraphQlClientFactory.GraphQlEndpoint).Respond(request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var document = JsonDocument.Parse(body);
                var operation = document.RootElement.GetProperty("operationName").GetString()!;
                var variables = document.RootElement.GetProperty("variables").Clone();
                Requests.Add(new Sent(operation, variables));
                var serviceId = variables.TryGetProperty("serviceId", out var s) ? s.GetString()!
                    : variables.GetProperty("id").GetString()!;
                return Routes.TryGetValue((operation, serviceId), out var respond)
                    ? respond()
                    : new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") };
            });
            return handler;
        }
    }

    private static HttpResponseMessage Ok(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(RailwayGraphQlTestSupport.EnhanceResponse(json), Encoding.UTF8, "application/json")
        };

    private static Func<HttpResponseMessage> Context(string projectId) =>
        () => Ok("""{"data":{"service":{"projectId":"PROJECT","project":{"workspaceId":"ws_1"}}}}""".Replace("PROJECT", projectId));

    private static Func<HttpResponseMessage> Variables(Dictionary<string, string> variables) =>
        () => Ok("""{"data":{"variables":VARS}}""".Replace("VARS", JsonSerializer.Serialize(variables)));

    private static Func<HttpResponseMessage> Domains(params (string Domain, string Status)[] domains) =>
        () => Ok(JsonSerializer.Serialize(new
        {
            data = new
            {
                serviceInstance = new
                {
                    domains = new
                    {
                        // Strawberry Shake adds __typename to every selection it sends, so Railway's
                        // answer carries it; the generated client needs it to read an entity with an id.
                        serviceDomains = domains.Select((d, i) => new { __typename = "ServiceDomain", id = $"dom_{i}", domain = d.Domain, syncStatus = d.Status })
                    }
                }
            }
        }));

    private static RailwayProvider Provider(FakeRailway railway, CapturingLogger? logger = null) =>
        new(new RailwayGraphQlClientFactory { TestHttpClientFactory = new TestHttpClientFactory(railway.Handler()) }, logger);

    private static Task<ProviderLiveState> Read(RailwayProvider provider, IReadOnlyList<LiveApplicationRequest> apps, IReadOnlyList<string>? databases = null) =>
        provider.ReadLiveStateAsync(Credentials, new LiveStateRequest(apps, databases ?? []), CancellationToken.None);

    [Fact]
    public void ProviderFactory_ResolvesRailwayAsAnAppReconciler()
    {
        var factory = new ProviderFactory([Provider(new FakeRailway())]);

        Assert.NotNull(factory.GetProvider("railway") as IProviderAppReconciler);
    }

    [Fact]
    public async Task Application_WithDomainsPrivateHostAndPort_IsReadInFull()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_api")] = Context("proj_1");
        railway.Routes[("GetVariables", "svc_api")] = Variables(new()
        {
            ["PORT"] = "8080",
            ["RAILWAY_PUBLIC_DOMAIN"] = "api-production.up.railway.app",
            ["RAILWAY_PRIVATE_DOMAIN"] = "api.railway.internal"
        });
        railway.Routes[("ServiceInstanceDomains", "svc_api")] = Domains(
            ("api-production.up.railway.app", "ACTIVE"),
            ("api.example.com", "ACTIVE"));

        var state = await Read(Provider(railway), [new LiveApplicationRequest("svc_api|env_1")]);

        var app = Assert.Single(state.Applications);
        Assert.Equal(LiveReadState.Found, app.State);
        Assert.Null(app.Reason);
        Assert.Equal(["https://api-production.up.railway.app", "https://api.example.com"], app.Domains);
        Assert.Equal("api.railway.internal", app.PrivateHost);
        Assert.Equal(8080, app.Port);
        Assert.Equal("proj_1", app.ProjectUuid);
        Assert.Equal("env_1", app.EnvironmentUuid);
        Assert.Null(app.ServerUuid);
        Assert.Null(app.DestinationUuid);

        Assert.Equal(["ServiceContext", "GetVariables", "ServiceInstanceDomains"], railway.Requests.Select(r => r.Operation));
        Assert.Equal("svc_api", railway.Requests[0].Variables.GetProperty("id").GetString());
        var variables = railway.Requests[1].Variables;
        Assert.Equal("proj_1", variables.GetProperty("projectId").GetString());
        Assert.Equal("env_1", variables.GetProperty("environmentId").GetString());
        Assert.Equal("svc_api", variables.GetProperty("serviceId").GetString());
        // Rendered values are what the app sees; a template string would be useless as a fact.
        Assert.False(variables.TryGetProperty("unrendered", out _));
        Assert.Equal("env_1", railway.Requests[2].Variables.GetProperty("environmentId").GetString());
        Assert.Equal("svc_api", railway.Requests[2].Variables.GetProperty("serviceId").GetString());
    }

    [Fact]
    public async Task Application_DeletedOrDeletingDomain_IsSkipped()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_api")] = Context("proj_1");
        railway.Routes[("GetVariables", "svc_api")] = Variables(new()
        {
            ["RAILWAY_PRIVATE_DOMAIN"] = "api.railway.internal"
        });
        railway.Routes[("ServiceInstanceDomains", "svc_api")] = Domains(
            ("old.example.com", "DELETED"),
            ("going.example.com", "DELETING"),
            ("api.example.com", "ACTIVE"));

        var app = Assert.Single((await Read(Provider(railway), [new LiveApplicationRequest("svc_api|env_1")])).Applications);

        Assert.Equal(LiveReadState.Found, app.State);
        Assert.Equal(["https://api.example.com"], app.Domains);
        Assert.Null(app.Port);
    }

    [Fact]
    public async Task Application_MissingPrivateDomain_IsFoundWithAReason()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_api")] = Context("proj_1");
        railway.Routes[("GetVariables", "svc_api")] = Variables(new() { ["PORT"] = "3000" });
        railway.Routes[("ServiceInstanceDomains", "svc_api")] = Domains();

        var app = Assert.Single((await Read(Provider(railway), [new LiveApplicationRequest("svc_api|env_1")])).Applications);

        Assert.Equal(LiveReadState.Found, app.State);
        Assert.Null(app.PrivateHost);
        Assert.Contains("Railway did not report a private address", app.Reason);
    }

    [Fact]
    public async Task Application_ServiceNotFound_IsNotFound()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_gone")] = () => Ok(
            """{"errors":[{"message":"Service not found","locations":[{"line":2,"column":3}],"path":["service"]}],"data":null}""");

        var app = Assert.Single((await Read(Provider(railway), [new LiveApplicationRequest("svc_gone|env_1")])).Applications);

        Assert.Equal(LiveReadState.NotFound, app.State);
        Assert.Empty(app.Domains);
    }

    [Fact]
    public async Task Application_OtherGraphQlError_IsCouldNotRead_NotNotFound()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_api")] = () => Ok(
            """{"errors":[{"message":"Not Authorized","path":["service"]}],"data":null}""");

        var app = Assert.Single((await Read(Provider(railway), [new LiveApplicationRequest("svc_api|env_1")])).Applications);

        Assert.Equal(LiveReadState.CouldNotRead, app.State);
        Assert.False(string.IsNullOrWhiteSpace(app.Reason));
    }

    [Fact]
    public async Task Application_ServerErrorOnOne_DoesNotFailTheOther()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_web")] = Context("proj_1");
        railway.Routes[("GetVariables", "svc_web")] = Variables(new()
        {
            ["RAILWAY_PUBLIC_DOMAIN"] = "web-production.up.railway.app",
            ["RAILWAY_PRIVATE_DOMAIN"] = "web.railway.internal"
        });
        railway.Routes[("ServiceInstanceDomains", "svc_web")] = Domains();
        // svc_api has no routes: every call about it answers 500.

        var state = await Read(Provider(railway),
            [new LiveApplicationRequest("svc_api|env_1"), new LiveApplicationRequest("svc_web|env_1")]);

        Assert.Equal(["svc_api|env_1", "svc_web|env_1"], state.Applications.Select(a => a.Id));
        Assert.Equal(LiveReadState.CouldNotRead, state.Applications[0].State);
        Assert.False(string.IsNullOrWhiteSpace(state.Applications[0].Reason));
        Assert.Equal(LiveReadState.Found, state.Applications[1].State);
        Assert.Equal(["https://web-production.up.railway.app"], state.Applications[1].Domains);
    }

    [Fact]
    public async Task Application_UnreadableDomains_IsCouldNotRead_NotAnEmptyList()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_api")] = Context("proj_1");
        railway.Routes[("GetVariables", "svc_api")] = Variables(new() { ["RAILWAY_PRIVATE_DOMAIN"] = "api.railway.internal" });
        // ServiceInstanceDomains has no route: 500.

        var app = Assert.Single((await Read(Provider(railway), [new LiveApplicationRequest("svc_api|env_1")])).Applications);

        Assert.Equal(LiveReadState.CouldNotRead, app.State);
    }

    [Fact]
    public async Task Application_PlacementSupplied_SkipsServiceContext()
    {
        var railway = new FakeRailway();
        railway.Routes[("GetVariables", "svc_api")] = Variables(new() { ["RAILWAY_PRIVATE_DOMAIN"] = "api.railway.internal" });
        railway.Routes[("ServiceInstanceDomains", "svc_api")] = Domains();

        var app = Assert.Single((await Read(Provider(railway),
            [new LiveApplicationRequest("svc_api|env_1", new KnownPlacement("proj_known", "env_1"))])).Applications);

        Assert.Equal(LiveReadState.Found, app.State);
        Assert.Equal("proj_known", app.ProjectUuid);
        Assert.DoesNotContain(railway.Requests, r => r.Operation == "ServiceContext");
        Assert.Equal("proj_known", railway.Requests.Single(r => r.Operation == "GetVariables").Variables.GetProperty("projectId").GetString());
    }

    [Fact]
    public async Task ServiceContext_IsAskedOncePerServiceWithinARead()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_pg")] = Context("proj_1");
        railway.Routes[("GetVariables", "svc_pg")] = Variables(new()
        {
            ["DATABASE_URL"] = $"postgresql://postgres:{Password}@postgres.railway.internal:5432/railway",
            ["RAILWAY_PRIVATE_DOMAIN"] = "postgres.railway.internal"
        });
        railway.Routes[("ServiceInstanceDomains", "svc_pg")] = Domains();

        await Read(Provider(railway), [new LiveApplicationRequest("svc_pg|env_1")], ["svc_pg|env_1"]);

        Assert.Single(railway.Requests, r => r.Operation == "ServiceContext");
    }

    [Fact]
    public async Task PostgresDatabase_IsFoundWithItsInternalUrl_AndThePasswordIsNeverLogged()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_pg")] = Context("proj_1");
        var url = $"postgresql://postgres:{Password}@postgres.railway.internal:5432/railway";
        railway.Routes[("GetVariables", "svc_pg")] = Variables(new()
        {
            ["DATABASE_URL"] = url,
            ["DATABASE_PUBLIC_URL"] = $"postgresql://postgres:{Password}@roundhouse.proxy.rlwy.net:41234/railway",
            ["PGPASSWORD"] = Password
        });
        var logger = new CapturingLogger();

        var state = await Read(Provider(railway, logger), [], ["svc_pg|env_1"]);

        var database = Assert.Single(state.Databases);
        Assert.Equal("svc_pg|env_1", database.Id);
        Assert.Equal(LiveReadState.Found, database.State);
        Assert.Equal(DatastoreEngine.Postgres, database.Engine);
        Assert.Equal(url, database.InternalUrl);
        Assert.DoesNotContain(Password, database.ToString());
        Assert.NotEmpty(logger.Messages);
        Assert.DoesNotContain(logger.Messages, m => m.Contains(Password, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("postgres.railway.internal:5432", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("REDIS_URL", "redis://default:pw@redis.railway.internal:6379", DatastoreEngine.Redis)]
    [InlineData("MYSQL_URL", "mysql://root:pw@mysql.railway.internal:3306/railway", DatastoreEngine.MySql)]
    [InlineData("MONGO_URL", "mongodb://mongo:pw@mongodb.railway.internal:27017", DatastoreEngine.MongoDb)]
    public async Task OtherEngines_AreInferredFromTheirUrlVariable(string key, string value, DatastoreEngine engine)
    {
        var railway = new FakeRailway();
        railway.Routes[("GetVariables", "svc_db")] = Variables(new() { [key] = value });
        railway.Routes[("ServiceContext", "svc_db")] = Context("proj_1");

        var database = Assert.Single((await Read(Provider(railway), [], ["svc_db|env_1"])).Databases);

        Assert.Equal(LiveReadState.Found, database.State);
        Assert.Equal(engine, database.Engine);
        Assert.Equal(value, database.InternalUrl);
    }

    [Fact]
    public async Task Database_WithNoUrlVariable_IsFoundWithoutAnAddress_AndSaysWhy()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_pg")] = Context("proj_1");
        railway.Routes[("GetVariables", "svc_pg")] = Variables(new() { ["RAILWAY_PRIVATE_DOMAIN"] = "postgres.railway.internal" });

        var database = Assert.Single((await Read(Provider(railway), [], ["svc_pg|env_1"])).Databases);

        Assert.Equal(LiveReadState.Found, database.State);
        Assert.Null(database.InternalUrl);
        Assert.Contains("Railway did not return the connection address (it may be sealed)", database.Reason);
    }

    [Fact]
    public async Task Database_ServerError_IsCouldNotRead()
    {
        var railway = new FakeRailway();
        railway.Routes[("ServiceContext", "svc_pg")] = Context("proj_1");
        // GetVariables has no route: 500.

        var database = Assert.Single((await Read(Provider(railway), [], ["svc_pg|env_1"])).Databases);

        Assert.Equal(LiveReadState.CouldNotRead, database.State);
        Assert.Null(database.InternalUrl);
    }

    [Fact]
    public async Task MalformedId_IsCouldNotRead_WithoutCallingRailway()
    {
        var railway = new FakeRailway();

        var state = await Read(Provider(railway), [new LiveApplicationRequest("svc_only")], [""]);

        Assert.Equal(LiveReadState.CouldNotRead, Assert.Single(state.Applications).State);
        Assert.Equal(LiveReadState.CouldNotRead, Assert.Single(state.Databases).State);
        Assert.Empty(railway.Requests);
    }
}
