using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Railway;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// A set of variables reaches Railway as one <c>variableCollectionUpsert</c>, not one
/// <c>variableUpsert</c> per key, and never triggers a deploy of its own.
/// </summary>
public class RailwayEnvBatchTests
{
    private sealed class TestHttpClientFactory(MockHttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = handler.ToHttpClient();
            client.BaseAddress = new Uri(RailwayGraphQlClientFactory.GraphQlEndpoint);
            return client;
        }
    }

    private static IProviderManagement CreateManagement(MockHttpMessageHandler handler) =>
        new RailwayProvider(new RailwayGraphQlClientFactory { TestHttpClientFactory = new TestHttpClientFactory(handler) });

    private static StringContent GraphQlContent(string body) =>
        new(RailwayGraphQlTestSupport.EnhanceResponse(body), Encoding.UTF8, "application/json");

    private static MockHttpMessageHandler Handler(List<string> writes, string writeResponse)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, RailwayGraphQlClientFactory.GraphQlEndpoint)
            .Respond(request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                if (body.Contains("ServiceProject", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = GraphQlContent("""{"data":{"service":{"projectId":"proj_1"}}}""")
                    };
                }

                writes.Add(body);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = GraphQlContent(writeResponse) };
            });
        return handler;
    }

    [Fact]
    public async Task ThreeKeys_GoOutAsOneCollectionUpsertThatSkipsDeploys()
    {
        var writes = new List<string>();
        var handler = Handler(writes, """{"data":{"variableCollectionUpsert":true}}""");

        var applied = await CreateManagement(handler).UpsertEnvVarsAsync(
            new ProviderCredentials("token"),
            "svc_1|env_1",
            [
                new UpsertProviderEnvVarRequest("App__BaseUrl", "https://web.example.com", ProviderEnvVarTypes.Plain, []),
                new UpsertProviderEnvVarRequest("App__FrontendUrl", "https://web.example.com", ProviderEnvVarTypes.Plain, []),
                new UpsertProviderEnvVarRequest("AllowedOrigins__0", "https://web.example.com", ProviderEnvVarTypes.Plain, [])
            ],
            CancellationToken.None);

        var write = Assert.Single(writes);
        Assert.Contains("variableCollectionUpsert", write);
        var input = JsonDocument.Parse(write).RootElement.GetProperty("variables").GetProperty("input");
        Assert.Equal("proj_1", input.GetProperty("projectId").GetString());
        Assert.Equal("env_1", input.GetProperty("environmentId").GetString());
        Assert.Equal("svc_1", input.GetProperty("serviceId").GetString());
        Assert.True(input.GetProperty("skipDeploys").GetBoolean());
        Assert.False(input.GetProperty("replace").GetBoolean());

        // A map, not a JSON string holding one: Railway's EnvironmentVariables scalar is an object.
        var variables = input.GetProperty("variables");
        Assert.Equal(JsonValueKind.Object, variables.ValueKind);
        Assert.Equal("https://web.example.com", variables.GetProperty("App__BaseUrl").GetString());
        Assert.Equal("https://web.example.com", variables.GetProperty("AllowedOrigins__0").GetString());
        Assert.Equal(3, variables.EnumerateObject().Count());

        Assert.Equal(["App__BaseUrl", "App__FrontendUrl", "AllowedOrigins__0"], applied.Select(env => env.Id));
    }

    [Fact]
    public async Task GraphQlError_SurfacesAsRailwayApiError()
    {
        var writes = new List<string>();
        var handler = Handler(writes, """{"errors":[{"message":"Not Authorized"}],"data":null}""");

        var exception = await Assert.ThrowsAsync<DeployAIException>(() => CreateManagement(handler).UpsertEnvVarsAsync(
            new ProviderCredentials("token"),
            "svc_1|env_1",
            [
                new UpsertProviderEnvVarRequest("A", "1", ProviderEnvVarTypes.Plain, []),
                new UpsertProviderEnvVarRequest("B", "2", ProviderEnvVarTypes.Plain, [])
            ],
            CancellationToken.None));

        Assert.Equal("Not Authorized", exception.Message);
        var write = Assert.Single(writes);
        Assert.Contains("variableCollectionUpsert", write);
    }

    [Fact]
    public async Task EmptyList_MakesNoRequest()
    {
        var writes = new List<string>();
        var handler = new MockHttpMessageHandler();
        var any = handler.When("*").Respond(HttpStatusCode.OK);

        var applied = await CreateManagement(handler).UpsertEnvVarsAsync(
            new ProviderCredentials("token"), "svc_1|env_1", [], CancellationToken.None);

        Assert.Empty(applied);
        Assert.Equal(0, handler.GetMatchCount(any));
        Assert.Empty(writes);
    }
}
