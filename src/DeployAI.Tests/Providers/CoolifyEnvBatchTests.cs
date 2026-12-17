using System.Net;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// A set of variables reaches Coolify as one <c>PATCH /envs/bulk</c>, not one request per key.
/// Two callers used to loop the single-key upsert, so wiring a server cost one round trip per
/// variable and the set could interleave with a concurrent sync partway through.
/// </summary>
public class CoolifyEnvBatchTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string BulkUrl = $"{InstanceUrl}/api/v1/applications/app-1/envs/bulk";
    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    // Called through the seam, so the test exercises whatever the provider actually offers callers.
    private static IProviderManagement CreateManagement(MockHttpMessageHandler handler) =>
        new CoolifyProvider(handler.ToHttpClient());

    [Fact]
    public async Task FiveKeys_GoOutAsExactlyOnePatchWithFiveEntries()
    {
        var bodies = new List<string>();
        var handler = new MockHttpMessageHandler();
        var bulk = handler.When(HttpMethod.Patch, BulkUrl)
            .Respond(async request =>
            {
                bodies.Add(await request.Content!.ReadAsStringAsync());
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""
                        [
                          { "uuid": "env-a-preview", "key": "A", "is_preview": true },
                          { "uuid": "env-a", "key": "A", "is_preview": false },
                          { "uuid": "env-b", "key": "B", "is_preview": false }
                        ]
                        """)
                };
            });

        var requests = Enumerable.Range(0, 5)
            .Select(index => new UpsertProviderEnvVarRequest(
                ((char)('A' + index)).ToString(), $"value-{index}", ProviderEnvVarTypes.Plain, []))
            .ToList();

        var applied = await CreateManagement(handler).UpsertEnvVarsAsync(
            Credentials, "app-1", requests, CancellationToken.None);

        Assert.Equal(1, handler.GetMatchCount(bulk));
        var entries = JsonDocument.Parse(Assert.Single(bodies)).RootElement.GetProperty("data");
        Assert.Equal(5, entries.GetArrayLength());
        foreach (var entry in entries.EnumerateArray())
        {
            Assert.Equal(JsonValueKind.False, entry.GetProperty("is_preview").ValueKind);
            Assert.Equal(JsonValueKind.True, entry.GetProperty("is_literal").ValueKind);
        }

        // One result per request, in order, matched within the scope written: the production row,
        // never the preview twin the response happened to list first.
        Assert.Equal(["A", "B", "C", "D", "E"], applied.Select(env => env.Key));
        Assert.Equal("env-a", applied[0].Id);
        Assert.Equal("env-b", applied[1].Id);
    }

    [Fact]
    public async Task BuildTimeEntry_CarriesIsBuildtimeTrue()
    {
        string? body = null;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Patch, BulkUrl)
            .Respond(async request =>
            {
                body = await request.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("[]") };
            });

        await CreateManagement(handler).UpsertEnvVarsAsync(
            Credentials,
            "app-1",
            [
                new UpsertProviderEnvVarRequest("VITE_API_URL", "https://api.example.com", ProviderEnvVarTypes.BuildTime, []),
                new UpsertProviderEnvVarRequest("PLAIN", "x", ProviderEnvVarTypes.Plain, [])
            ],
            CancellationToken.None);

        var entries = JsonDocument.Parse(body!).RootElement.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(2, entries.Count);
        Assert.True(entries.Single(e => e.GetProperty("key").GetString() == "VITE_API_URL")
            .GetProperty("is_buildtime").GetBoolean());
    }

    [Fact]
    public async Task EmptyList_MakesNoRequest()
    {
        var handler = new MockHttpMessageHandler();
        var any = handler.When("*").Respond(HttpStatusCode.OK);

        var applied = await CreateManagement(handler).UpsertEnvVarsAsync(
            Credentials, "app-1", [], CancellationToken.None);

        Assert.Empty(applied);
        Assert.Equal(0, handler.GetMatchCount(any));
    }

    [Fact]
    public async Task Rejection_SurfacesCoolifysMessage()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Patch, BulkUrl)
            .Respond(HttpStatusCode.UnprocessableEntity, "application/json",
                """{ "message": "The data.0.key field is required." }""");

        var exception = await Assert.ThrowsAsync<DeployAIException>(() => CreateManagement(handler).UpsertEnvVarsAsync(
            Credentials,
            "app-1",
            [
                new UpsertProviderEnvVarRequest("A", "1", ProviderEnvVarTypes.Plain, []),
                new UpsertProviderEnvVarRequest("B", "2", ProviderEnvVarTypes.Plain, [])
            ],
            CancellationToken.None));

        Assert.Contains("The data.0.key field is required.", exception.Message);
    }

    [Fact]
    public async Task DuplicateKeys_AreRefusedBeforeAnyRequest()
    {
        // Coolify resolves a bulk entry by key, so two entries for one key in one batch leave which
        // value lands up to the server's iteration order. Refusing is the only honest answer.
        var handler = new MockHttpMessageHandler();
        var any = handler.When("*").Respond(HttpStatusCode.Created, "application/json", "[]");

        await Assert.ThrowsAsync<ArgumentException>(() => CreateManagement(handler).UpsertEnvVarsAsync(
            Credentials,
            "app-1",
            [
                new UpsertProviderEnvVarRequest("DATABASE_URL", "postgres://one", ProviderEnvVarTypes.Plain, []),
                new UpsertProviderEnvVarRequest("DATABASE_URL", "postgres://two", ProviderEnvVarTypes.Plain, [])
            ],
            CancellationToken.None));

        Assert.Equal(0, handler.GetMatchCount(any));
    }
}
