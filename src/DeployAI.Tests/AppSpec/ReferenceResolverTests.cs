using DeployAI.Core.AppSpec;
using Xunit;
using static DeployAI.Tests.AppSpec.AppSpecValidatorTests;
using Spec = DeployAI.Core.AppSpec.AppSpec;

namespace DeployAI.Tests.AppSpec;

public class ReferenceResolverTests
{
    private const string DbUrl = "postgres://app:s3cr3t-pw@db-internal:5432/appdb";
    private static readonly SystemContext Context = new("production", "abc123");

    private static EnvBinding Lit(string key, string value) =>
        new(key, ValueSource.Literal, value, BuildTime: false, Secret: false, Why: "test");

    private static EnvBinding SecretOf(string key, string value) =>
        new(key, ValueSource.Secret, value, BuildTime: false, Secret: true, Why: "test");

    private static ServiceFacts KnownService(
        string name, string? publicUrl = null, string[]? origins = null, string? privateHost = null, int? port = null) =>
        new(name, FactState.Known, publicUrl, origins ?? [], privateHost, port, Reason: null);

    private static LiveFacts SplitOriginFacts(string[]? webOrigins = null) => new(
        [
            KnownService("web", "https://web.example.com/", webOrigins),
            KnownService("api", "https://api.example.com", privateHost: "api-internal", port: 8080),
        ],
        [new DatastoreFacts("db", DatastoreEngine.Postgres, FactState.Known, DbUrl, null)]);

    private static ResolvedService ServiceNamed(ResolvedSpec resolved, string name) =>
        Assert.Single(resolved.Services, s => s.Name == name);

    private static string? ValueOf(ResolvedService service, string key) =>
        service.Env.SingleOrDefault(e => e.Key == key)?.Value;

    [Fact]
    public void SplitOrigin_ResolvesEveryReference()
    {
        var resolved = ReferenceResolver.Resolve(SplitOrigin(), SplitOriginFacts(), Context);

        var web = ServiceNamed(resolved, "web");
        var api = ServiceNamed(resolved, "api");
        Assert.Equal("https://api.example.com/v1", ValueOf(web, "VITE_API_URL"));
        Assert.Equal("https://web.example.com", ValueOf(api, "CORS_ORIGINS"));
        Assert.Equal(
            "Host=db-internal;Port=5432;Database=appdb;Username=app;Password=s3cr3t-pw",
            ValueOf(api, "ConnectionStrings__Default"));
        Assert.Empty(web.Unresolved);
        Assert.Empty(api.Unresolved);
        Assert.Equal("reference api.PUBLIC_URL", web.Env.Single(e => e.Key == "VITE_API_URL").Provenance);
    }

    [Fact]
    public void DatastoreFields_ComeFromTheInternalUrl()
    {
        var spec = SpecOf(
            [Service("api", ServiceKind.Web,
                Ref("DATABASE_URL", "${{db.DATABASE_URL}}"),
                Ref("DB_HOST", "${{db.HOST}}"),
                Ref("DB_PORT", "${{db.PORT}}"),
                Ref("REDIS", "${{cache.REDIS_URL}}"),
                Ref("REDIS_PORT", "${{cache.PORT}}"))],
            new DatastoreSpec("db", DatastoreEngine.Postgres),
            new DatastoreSpec("cache", DatastoreEngine.Redis));
        var facts = new LiveFacts(
            [KnownService("api", "https://api.example.com")],
            [
                new DatastoreFacts("db", DatastoreEngine.Postgres, FactState.Known, DbUrl, null),
                new DatastoreFacts("cache", DatastoreEngine.Redis, FactState.Known, "redis://:pw@cache-internal", null),
            ]);

        var api = ServiceNamed(ReferenceResolver.Resolve(spec, facts, Context), "api");

        Assert.Equal(DbUrl, ValueOf(api, "DATABASE_URL"));
        Assert.Equal("db-internal", ValueOf(api, "DB_HOST"));
        Assert.Equal("5432", ValueOf(api, "DB_PORT"));
        Assert.Equal("redis://:pw@cache-internal", ValueOf(api, "REDIS"));
        Assert.Equal("6379", ValueOf(api, "REDIS_PORT"));
    }

    [Fact]
    public void ServiceFields_PrivateUrlHostAndPort()
    {
        var spec = SpecOf(
            [
                Service("web", ServiceKind.Static,
                    Ref("API_INTERNAL", "${{api.PRIVATE_URL}}"),
                    Ref("API_HOST", "${{api.PRIVATE_HOST}}"),
                    Ref("API_PORT", "${{api.PORT}}")),
                Service("api", ServiceKind.Web),
            ]);

        var web = ServiceNamed(ReferenceResolver.Resolve(spec, SplitOriginFacts(), Context), "web");

        Assert.Equal("http://api-internal:8080", ValueOf(web, "API_INTERNAL"));
        Assert.Equal("api-internal", ValueOf(web, "API_HOST"));
        Assert.Equal("8080", ValueOf(web, "API_PORT"));
    }

    [Fact]
    public void EmbeddedReference_KeepsTheSurroundingText()
    {
        var spec = SpecOf(
            [
                Service("web", ServiceKind.Static, Ref("API", "base=${{api.PUBLIC_URL}}/v1?x=1")),
                Service("api", ServiceKind.Web),
            ]);
        var facts = new LiveFacts([KnownService("web", "https://w.example.com"), KnownService("api", "HTTPS://API.Example.com:443/")], []);

        var web = ServiceNamed(ReferenceResolver.Resolve(spec, facts, Context), "web");

        Assert.Equal("base=https://api.example.com/v1?x=1", ValueOf(web, "API"));
    }

    [Fact]
    public void PublicOrigins_PublicUrlFirst_NormalisedAndDeduplicated()
    {
        var facts = SplitOriginFacts(["https://shop.example.org/", "https://web.example.com", "http://localhost:4200/x"]);

        var api = ServiceNamed(ReferenceResolver.Resolve(SplitOrigin(), facts, Context), "api");

        Assert.Equal(
            "https://web.example.com,https://shop.example.org,http://localhost:4200",
            ValueOf(api, "CORS_ORIGINS"));
    }

    [Fact]
    public void IndexedOriginsKey_ExpandsToOneOriginPerIndex()
    {
        var spec = SpecOf(
            [
                Service("web", ServiceKind.Static),
                Service("api", ServiceKind.Web, Ref("AllowedOrigins__0", "${{web.PUBLIC_ORIGINS}}")),
            ]);
        var facts = SplitOriginFacts(["https://shop.example.org"]);

        var api = ServiceNamed(ReferenceResolver.Resolve(spec, facts, Context), "api");

        Assert.Equal("https://web.example.com", ValueOf(api, "AllowedOrigins__0"));
        Assert.Equal("https://shop.example.org", ValueOf(api, "AllowedOrigins__1"));
        Assert.Null(ValueOf(api, "AllowedOrigins__2"));
        Assert.DoesNotContain(api.Env, e => e.Value.Contains(','));
    }

    [Fact]
    public void IndexedOriginsKey_WithSurroundingText_IsNotExpanded()
    {
        var spec = SpecOf(
            [
                Service("web", ServiceKind.Static),
                Service("api", ServiceKind.Web, Ref("AllowedOrigins__0", "${{web.PUBLIC_ORIGINS}}/")),
            ]);

        var api = ServiceNamed(ReferenceResolver.Resolve(spec, SplitOriginFacts(["https://shop.example.org"]), Context), "api");

        Assert.Null(ValueOf(api, "AllowedOrigins__1"));
    }

    [Fact]
    public void NotCreated_OmitsTheKey_AndSaysNotCreated()
    {
        var facts = new LiveFacts(
            [KnownService("web", "https://web.example.com"), new ServiceFacts("api", FactState.NotCreated, null, [], null, null, null)],
            [new DatastoreFacts("db", DatastoreEngine.Postgres, FactState.Known, DbUrl, null)]);

        var web = ServiceNamed(ReferenceResolver.Resolve(SplitOrigin(), facts, Context), "web");

        Assert.Null(ValueOf(web, "VITE_API_URL"));
        var unresolved = Assert.Single(web.Unresolved);
        Assert.Equal("VITE_API_URL", unresolved.Key);
        Assert.Equal("${{api.PUBLIC_URL}}", unresolved.Reference);
        Assert.Equal("api has not been created yet", unresolved.Reason);
        Assert.False(unresolved.CouldNotLook);
    }

    [Fact]
    public void CouldNotRead_OmitsTheKey_AndSaysCouldNotLook()
    {
        var facts = new LiveFacts(
            [KnownService("web", "https://web.example.com"), KnownService("api", "https://api.example.com")],
            [new DatastoreFacts("db", DatastoreEngine.Postgres, FactState.CouldNotRead, null, "Coolify did not answer for db")]);

        var api = ServiceNamed(ReferenceResolver.Resolve(SplitOrigin(), facts, Context), "api");

        Assert.Null(ValueOf(api, "ConnectionStrings__Default"));
        var unresolved = Assert.Single(api.Unresolved);
        Assert.True(unresolved.CouldNotLook);
        Assert.Equal("Coolify did not answer for db", unresolved.Reason);
    }

    [Fact]
    public void KnownDatastore_WithNoInternalUrl_IsCouldNotLook()
    {
        // Known means it exists; an address that could not be read is a blind read, not an absence.
        var facts = new LiveFacts(
            [KnownService("web", "https://web.example.com"), KnownService("api", "https://api.example.com")],
            [new DatastoreFacts("db", DatastoreEngine.Postgres, FactState.Known, "", null)]);

        var api = ServiceNamed(ReferenceResolver.Resolve(SplitOrigin(), facts, Context), "api");

        Assert.Null(ValueOf(api, "ConnectionStrings__Default"));
        Assert.True(Assert.Single(api.Unresolved).CouldNotLook);
    }

    [Fact]
    public void AbsentFacts_AreCouldNotLook_NotNotCreated()
    {
        var facts = new LiveFacts([KnownService("web", "https://web.example.com")], []);

        var web = ServiceNamed(ReferenceResolver.Resolve(SplitOrigin(), facts, Context), "web");

        Assert.True(Assert.Single(web.Unresolved).CouldNotLook);
    }

    [Fact]
    public void KnownWebServiceWithoutPublicUrl_SaysNoPublicAddress()
    {
        var facts = new LiveFacts(
            [KnownService("web", "https://web.example.com"), KnownService("api", publicUrl: null)],
            []);

        var web = ServiceNamed(ReferenceResolver.Resolve(SplitOrigin(), facts, Context), "web");

        var unresolved = Assert.Single(web.Unresolved);
        Assert.Equal("api has no public address", unresolved.Reason);
        Assert.False(unresolved.CouldNotLook);
        Assert.DoesNotContain(web.Env, e => e.Value.Contains("${{", StringComparison.Ordinal));
    }

    [Fact]
    public void PartlyResolvableValue_IsOmittedWhole()
    {
        var spec = SpecOf(
            [
                Service("web", ServiceKind.Static, Ref("BOTH", "${{api.PUBLIC_URL}}|${{other.PUBLIC_URL}}")),
                Service("api", ServiceKind.Web),
                Service("other", ServiceKind.Web),
            ]);
        var facts = new LiveFacts(
            [KnownService("web", "https://w.example.com"), KnownService("api", "https://api.example.com"),
             new ServiceFacts("other", FactState.NotCreated, null, [], null, null, null)],
            []);

        var web = ServiceNamed(ReferenceResolver.Resolve(spec, facts, Context), "web");

        Assert.Null(ValueOf(web, "BOTH"));
        Assert.Equal("other has not been created yet", Assert.Single(web.Unresolved).Reason);
    }

    [Fact]
    public void LiteralAndSecret_PassThrough_AndSecretsStayOutOfText()
    {
        var spec = SpecOf(
            [Service("api", ServiceKind.Web,
                Lit("MODE", "prod"),
                SecretOf("STRIPE_KEY", "sk_live_topsecret"),
                Ref("ConnectionStrings__Default", "${{db.CONNECTION_STRING}}"))],
            new DatastoreSpec("db", DatastoreEngine.Postgres));
        var facts = new LiveFacts(
            [KnownService("api", "https://api.example.com")],
            [new DatastoreFacts("db", DatastoreEngine.Postgres, FactState.Known, DbUrl, null)]);

        var api = ServiceNamed(ReferenceResolver.Resolve(spec, facts, Context), "api");

        Assert.Equal("prod", ValueOf(api, "MODE"));
        var secret = api.Env.Single(e => e.Key == "STRIPE_KEY");
        Assert.Equal("sk_live_topsecret", secret.Value);
        Assert.True(secret.Secret);
        // A connection string carries the database password: secret even though the binding said not.
        Assert.True(api.Env.Single(e => e.Key == "ConnectionStrings__Default").Secret);
        foreach (var env in api.Env)
        {
            Assert.DoesNotContain("topsecret", env.Provenance, StringComparison.Ordinal);
            Assert.DoesNotContain("s3cr3t-pw", env.Provenance, StringComparison.Ordinal);
            if (env.Secret)
            {
                Assert.DoesNotContain(env.Value, env.ToString(), StringComparison.Ordinal);
            }
        }

        Assert.DoesNotContain("s3cr3t-pw", facts.Datastores[0].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void UnresolvedReasons_NeverCarryTheDatastoreUrl()
    {
        var facts = new LiveFacts(
            [KnownService("web", "https://web.example.com"), KnownService("api", "https://api.example.com")],
            [new DatastoreFacts("db", DatastoreEngine.Postgres, FactState.Known, "not a url s3cr3t-pw", null)]);
        var spec = SpecOf(
            [Service("api", ServiceKind.Web, Ref("DB_HOST", "${{db.HOST}}"))],
            new DatastoreSpec("db", DatastoreEngine.Postgres));

        var api = ServiceNamed(ReferenceResolver.Resolve(spec, facts, Context), "api");

        var unresolved = Assert.Single(api.Unresolved);
        Assert.DoesNotContain("s3cr3t-pw", unresolved.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t-pw", unresolved.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SystemVariables_AreAddedToEveryService()
    {
        var resolved = ReferenceResolver.Resolve(SplitOrigin(), SplitOriginFacts(), Context);

        var api = ServiceNamed(resolved, "api");
        Assert.Equal("api", ValueOf(api, SystemVariables.ServiceName));
        Assert.Equal("web", ValueOf(api, SystemVariables.ServiceKind));
        Assert.Equal("production", ValueOf(api, SystemVariables.Environment));
        Assert.Equal("abc123", ValueOf(api, SystemVariables.GitCommitSha));
        Assert.Equal("https://api.example.com", ValueOf(api, SystemVariables.PublicUrl));
        Assert.Equal("http://api-internal:8080", ValueOf(api, SystemVariables.PrivateUrl));
        Assert.Equal("system", api.Env.Single(e => e.Key == SystemVariables.ServiceName).Provenance);

        var web = ServiceNamed(resolved, "web");
        Assert.Equal("static", ValueOf(web, SystemVariables.ServiceKind));
        Assert.Equal("https://web.example.com", ValueOf(web, SystemVariables.PublicUrl));
        Assert.Null(ValueOf(web, SystemVariables.PrivateUrl));
    }

    [Fact]
    public void SystemVariables_CommitOmittedWhenUnknown_AndNoPublicUrlForPrivateKinds()
    {
        var spec = SpecOf([Service("worker", ServiceKind.Worker)]);
        var facts = new LiveFacts([KnownService("worker", publicUrl: "https://should-not-appear.example.com")], []);

        var worker = ServiceNamed(ReferenceResolver.Resolve(spec, facts, new SystemContext("staging", null)), "worker");

        Assert.Null(ValueOf(worker, SystemVariables.GitCommitSha));
        Assert.Null(ValueOf(worker, SystemVariables.PublicUrl));
        Assert.Equal("staging", ValueOf(worker, SystemVariables.Environment));
    }

    [Fact]
    public void UserBinding_WinsOverASystemVariable()
    {
        var spec = SpecOf([Service("api", ServiceKind.Web, Lit(SystemVariables.Environment, "custom"))]);

        var api = ServiceNamed(ReferenceResolver.Resolve(spec, SplitOriginFacts(), Context), "api");

        var env = Assert.Single(api.Env, e => e.Key == SystemVariables.Environment);
        Assert.Equal("custom", env.Value);
        Assert.Equal("literal", env.Provenance);
    }

    [Fact]
    public void EnvHash_IsStableUnderReordering()
    {
        Spec Build(bool reversed)
        {
            EnvBinding[] env = [Lit("A", "1"), SecretOf("B", "2"), Ref("C", "${{db.CONNECTION_STRING}}")];
            return SpecOf(
                [Service("api", ServiceKind.Web, reversed ? env.Reverse().ToArray() : env)],
                new DatastoreSpec("db", DatastoreEngine.Postgres));
        }

        var facts = SplitOriginFacts();
        var first = ServiceNamed(ReferenceResolver.Resolve(Build(false), facts, Context), "api").EnvHash;
        var second = ServiceNamed(ReferenceResolver.Resolve(Build(true), facts, Context), "api").EnvHash;

        Assert.Equal(first, second);
        Assert.Matches("^[0-9a-f]{64}$", first);
    }

    [Fact]
    public void EnvHash_ChangesWhenOneValueChanges_SecretsIncluded()
    {
        string HashWith(string secret) => ServiceNamed(
            ReferenceResolver.Resolve(
                SpecOf([Service("api", ServiceKind.Web, SecretOf("KEY", secret))]),
                SplitOriginFacts(),
                Context),
            "api").EnvHash;

        Assert.NotEqual(HashWith("one"), HashWith("two"));
    }

    [Fact]
    public void EnvHash_ChangesWhenALiveFactChanges()
    {
        string HashFor(string url) => ServiceNamed(
            ReferenceResolver.Resolve(
                SplitOrigin(),
                new LiveFacts(
                    [KnownService("web", "https://web.example.com"), KnownService("api", url)],
                    [new DatastoreFacts("db", DatastoreEngine.Postgres, FactState.Known, DbUrl, null)]),
                Context),
            "web").EnvHash;

        Assert.NotEqual(HashFor("https://api.example.com"), HashFor("https://api2.example.com"));
    }

    [Fact]
    public void EnvHash_DoesNotCollide_WhenAValueContainsANewline()
    {
        // A value carrying the line separator must not hash the same as two separate entries.
        var oneEntry = new[]
        {
            new ResolvedEnv("A", "x|false|false\nB=y", BuildTime: false, Secret: false, Provenance: "test"),
        };
        var twoEntries = new[]
        {
            new ResolvedEnv("A", "x", BuildTime: false, Secret: false, Provenance: "test"),
            new ResolvedEnv("B", "y", BuildTime: false, Secret: false, Provenance: "test"),
        };

        Assert.NotEqual(ReferenceResolver.HashEnv(oneEntry), ReferenceResolver.HashEnv(twoEntries));
    }
}
