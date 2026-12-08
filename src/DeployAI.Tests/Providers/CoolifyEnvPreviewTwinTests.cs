using System.Net;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Coolify gives every production variable on an application an <c>is_preview=true</c> twin with
/// the same key and value (<c>EnvironmentVariable::created</c>, <c>app/Models/EnvironmentVariable.php:152</c>
/// in Coolify's source). <c>GET /applications/{uuid}/envs</c> returns both rows. Read as one list
/// keyed by name, every key looks duplicated — the probable source of "a brand-new app is born with
/// 14 duplicate variables": under key-only grouping, 14 rows removed means 14 keys, each with its twin.
/// </summary>
/// <remarks>
/// Reading the twins as duplicates is not harmless. The duplicate reconciliation kept the first row
/// per key and deleted the rest, so on an application whose preview row happened to come back first
/// it deleted the production variable and kept the preview copy — on every deploy, because the
/// reconciliation runs on every deploy. A list read keyed by name could likewise hand a caller the
/// preview value, and delete-by-key could delete the preview row and leave the production one in
/// place. Payloads below follow the shape of Coolify's EnvironmentVariable model; they are not
/// captured from a live instance.
/// </remarks>
public class CoolifyEnvPreviewTwinTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string EnvsUrl = $"{InstanceUrl}/api/v1/applications/app-1/envs";
    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private static string Row(int id, string uuid, string key, string value, bool isPreview) => $$"""
        {
          "id": {{id}},
          "uuid": "{{uuid}}",
          "key": "{{key}}",
          "value": "{{value}}",
          "real_value": "{{value}}",
          "comment": null,
          "is_preview": {{(isPreview ? "true" : "false")}},
          "is_literal": true,
          "is_multiline": false,
          "is_shown_once": false,
          "is_runtime": true,
          "is_buildtime": true,
          "is_required": false,
          "is_really_required": false,
          "is_shared": false,
          "is_coolify": false,
          "order": null,
          "version": "4.0.0-beta.420",
          "resourceable_type": "App\\Models\\Application",
          "resourceable_id": 12,
          "created_at": "2026-09-22T10:00:00.000000Z",
          "updated_at": "2026-09-22T10:00:00.000000Z"
        }
        """;

    private static string Payload(params string[] rows) => "[" + string.Join(",", rows) + "]";

    /// <summary>
    /// A freshly created application with seven production variables: fourteen rows. Twins are
    /// interleaved both ways round, because Coolify's ordering is not something DeployAI controls
    /// and the preview row coming first is the case that destroyed production values.
    /// </summary>
    private static readonly string NewAppWithTwins = Payload(
        Row(1, "prod-db", "DATABASE_URL", "postgres://u:p@db:5432/app", isPreview: false),
        Row(2, "prev-db", "DATABASE_URL", "postgres://u:p@db:5432/app", isPreview: true),
        Row(4, "prev-redis", "REDIS_URL", "redis://cache:6379", isPreview: true),
        Row(3, "prod-redis", "REDIS_URL", "redis://cache:6379", isPreview: false),
        Row(5, "prod-jwt", "Jwt__Key", "k3y", isPreview: false),
        Row(6, "prev-jwt", "Jwt__Key", "k3y", isPreview: true),
        Row(8, "prev-cors", "Cors__Origins__0", "https://site.example.com", isPreview: true),
        Row(7, "prod-cors", "Cors__Origins__0", "https://site.example.com", isPreview: false),
        Row(9, "prod-env", "ASPNETCORE_ENVIRONMENT", "Production", isPreview: false),
        Row(10, "prev-env", "ASPNETCORE_ENVIRONMENT", "Production", isPreview: true),
        Row(12, "prev-url", "ASPNETCORE_URLS", "http://+:8080", isPreview: true),
        Row(11, "prod-url", "ASPNETCORE_URLS", "http://+:8080", isPreview: false),
        Row(13, "prod-s3", "Storage__Bucket", "app-bucket", isPreview: false),
        Row(14, "prev-s3", "Storage__Bucket", "app-bucket", isPreview: true));

    [Fact]
    public async Task ReconcileDuplicateEnvVarsAsync_DoesNotTreatPreviewTwinsAsDuplicates()
    {
        // No DELETE handler is registered: MockHttp answers an unmatched request with 404, which
        // the provider surfaces as an exception, so any DELETE at all fails this test.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, EnvsUrl).Respond("application/json", NewAppWithTwins);

        var removed = await new CoolifyProvider(handler.ToHttpClient())
            .ReconcileDuplicateEnvVarsAsync(Credentials, "app-1", CancellationToken.None);

        Assert.Equal(0, removed);
    }

    [Fact]
    public async Task ReconcileDuplicateEnvVarsAsync_CountsDuplicatesPerKeyAndPreviewFlag()
    {
        // A real duplicate on each side, plus the twins. Coolify's bulk upsert resolves a key within
        // its is_preview scope and writes to the first match, so the later row in each scope is the
        // stale one — and the first row of the other scope is a twin, never a duplicate of it.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, EnvsUrl).Respond("application/json", Payload(
            Row(2, "prev-1", "DATABASE_URL", "postgres://u:p@live:5432/app", isPreview: true),
            Row(1, "prod-1", "DATABASE_URL", "postgres://u:p@live:5432/app", isPreview: false),
            Row(3, "prod-2", "DATABASE_URL", "postgres://u:p@decommissioned:5432/app", isPreview: false),
            Row(4, "prev-2", "DATABASE_URL", "postgres://u:p@decommissioned:5432/app", isPreview: true)));
        var deleteStaleProduction = handler.When(HttpMethod.Delete, $"{EnvsUrl}/prod-2")
            .Respond(HttpStatusCode.OK, "application/json", "{}");
        var deleteStalePreview = handler.When(HttpMethod.Delete, $"{EnvsUrl}/prev-2")
            .Respond(HttpStatusCode.OK, "application/json", "{}");

        var removed = await new CoolifyProvider(handler.ToHttpClient())
            .ReconcileDuplicateEnvVarsAsync(Credentials, "app-1", CancellationToken.None);

        Assert.Equal(2, removed);
        Assert.Equal(1, handler.GetMatchCount(deleteStaleProduction));
        Assert.Equal(1, handler.GetMatchCount(deleteStalePreview));
    }

    [Fact]
    public async Task ListEnvVarsAsync_ReturnsOneProductionRowPerKey_WhenPreviewTwinsExist()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, EnvsUrl).Respond("application/json", NewAppWithTwins);

        var envs = await new CoolifyProvider(handler.ToHttpClient())
            .ListEnvVarsAsync(Credentials, "app-1", CancellationToken.None);

        Assert.Equal(7, envs.Count);
        Assert.Equal(7, envs.Select(env => env.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(envs, env => Assert.StartsWith("prod-", env.Id));
    }

    [Fact]
    public async Task ListEnvVarsAsync_ReadsTheProductionValue_WhenThePreviewTwinDiffers()
    {
        // A twin starts equal to its production row but nothing keeps it so: an edit in Coolify's
        // preview tab, or a later production write the twin never received, leaves them apart.
        // The preview row comes first here, which is the order that used to win.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, EnvsUrl).Respond("application/json", Payload(
            Row(2, "prev-db", "DATABASE_URL", "postgres://u:p@preview-db:5432/app", isPreview: true),
            Row(1, "prod-db", "DATABASE_URL", "postgres://u:p@live:5432/app", isPreview: false)));

        var envs = await new CoolifyProvider(handler.ToHttpClient())
            .ListEnvVarsAsync(Credentials, "app-1", CancellationToken.None);

        var databaseUrl = Assert.Single(envs);
        Assert.Equal("prod-db", databaseUrl.Id);
        Assert.Equal("postgres://u:p@live:5432/app", databaseUrl.Value);
    }

    [Fact]
    public async Task ListEnvVarsAsync_DoesNotReportAKeyThatExistsOnlyAsAPreviewRow()
    {
        // The required-configuration check asks "is this key set?". A preview-only row is not set
        // for the production container, and answering yes would hide a known crash-loop.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, EnvsUrl).Respond("application/json", Payload(
            Row(1, "prod-db", "DATABASE_URL", "postgres://u:p@live:5432/app", isPreview: false),
            Row(2, "prev-jwt", "Jwt__Key", "k3y", isPreview: true)));

        var envs = await new CoolifyProvider(handler.ToHttpClient())
            .ListEnvVarsAsync(Credentials, "app-1", CancellationToken.None);

        Assert.Equal(["DATABASE_URL"], envs.Select(env => env.Key));
    }

    [Fact]
    public async Task UpsertEnvVarAsync_ReturnsTheProductionRow_WhenTheResponseCarriesItsTwin()
    {
        // The id handed back is what a caller later deletes by. If Coolify's bulk response lists the
        // twin first, returning its uuid would aim a later delete at the preview row.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Patch, $"{EnvsUrl}/bulk").Respond(HttpStatusCode.Created, "application/json", Payload(
            Row(2, "prev-db", "DATABASE_URL", "postgres://u:p@live:5432/app", isPreview: true),
            Row(1, "prod-db", "DATABASE_URL", "postgres://u:p@live:5432/app", isPreview: false)));

        var envVar = await new CoolifyProvider(handler.ToHttpClient()).UpsertEnvVarAsync(
            Credentials,
            "app-1",
            new UpsertProviderEnvVarRequest("DATABASE_URL", "postgres://u:p@live:5432/app", ProviderEnvVarTypes.Plain, []),
            CancellationToken.None);

        Assert.Equal("prod-db", envVar.Id);
    }
}
