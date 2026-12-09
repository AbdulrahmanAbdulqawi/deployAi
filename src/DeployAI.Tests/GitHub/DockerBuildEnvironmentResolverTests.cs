using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Providers.Railway;
using DeployAI.Providers.Railway.GraphQL;
using DeployAI.Tests.Providers;
using Microsoft.Extensions.DependencyInjection;
using RichardSzalay.MockHttp;
using Builder = DeployAI.Core.Detection.Builder;

namespace DeployAI.Tests.GitHub;

public class DockerBuildEnvironmentResolverTests
{
    private const string IDaaraDockerfile = """
        FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
        WORKDIR /src
        COPY [iDaara.Server/iDaara.Server.csproj, iDaara.Server/]
        COPY [idaara.client/idaara.client.esproj, idaara.client/]
        COPY . .
        WORKDIR /src/iDaara.Server
        RUN dotnet build "./iDaara.Server.csproj" -c Release -o /app/build
        """;

    [Fact]
    public void Resolve_UsesRepositoryRoot_ForCrossFolderMonorepoDockerfile()
    {
        var entries = DockerBuildEnvironmentResolver.Resolve(IDaaraDockerfile, "iDaara.Server");

        Assert.Equal(".", entries["rootDirectory"]);
        Assert.Equal("true", entries["dockerUsesRepositoryRoot"]);
        Assert.Equal("iDaara.Server/Dockerfile", entries["dockerfilePath"]);
        Assert.Equal("iDaara.Server", entries["serviceDirectory"]);
    }

    [Fact]
    public void Resolve_UsesServiceDirectory_ForNestedSolutionDockerfile()
    {
        const string dockerfile = """
            COPY DeployAI.Api/DeployAI.Api.csproj DeployAI.Api/
            COPY DeployAI.Providers/DeployAI.Providers.csproj DeployAI.Providers/
            COPY . .
            """;

        var entries = DockerBuildEnvironmentResolver.Resolve(dockerfile, "src");

        Assert.Equal("src", entries["rootDirectory"]);
        Assert.Equal("false", entries["dockerUsesRepositoryRoot"]);
        Assert.Equal("Dockerfile", entries["dockerfilePath"]);
        Assert.Equal("src", entries["serviceDirectory"]);
    }

    // --- FromUnit (plan item 1.29) -------------------------------------------------------------
    //
    // D12: apps/api/Dockerfile whose COPY lines name apps/api/package.json -- paths from the
    // repository root. The heuristic gave it the context apps/api, where apps/api/package.json does
    // not exist, and the Railway build failed. Detection already knows the context; these are its
    // answer in the entries the Railway provider reads.

    private static readonly Evidence CopyFromRoot =
        new("apps/api/Dockerfile", "its COPY lines name apps/api/package.json", "test", EvidenceTiers.OwnManifest);

    internal static DeployableUnit DockerfileUnit(
        string appRoot,
        DetectedValue<string> context,
        string dockerfile,
        Builder builder = Builder.UserDockerfile)
    {
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, CopyFromRoot);
        DetectedValue<string> NotHere() => DetectedValue<string>.NotApplicable("a Dockerfile build");
        return new DeployableUnit(
            appRoot,
            UnitRole.Server,
            Str("node"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(builder, 0.95, CopyFromRoot),
                context,
                Str(appRoot),
                NotHere(),
                NotHere(),
                NotHere(),
                Str(dockerfile)),
            new DetectedRun(NotHere(), DetectedValue<int>.NotApplicable("no EXPOSE"), DetectedValue<string>.Defaulted("/", "root")),
            0.95,
            $"{appRoot}/package.json");
    }

    internal static DetectedValue<string> Context(string value) =>
        DetectedValue<string>.Detected(value, 0.95, CopyFromRoot);

    [Fact]
    public void FromUnit_RootContext_BuildsTheD12DockerfileFromTheRepositoryRoot()
    {
        var entries = DockerBuildEnvironmentResolver.FromUnit(
            DockerfileUnit("apps/api", Context(""), "apps/api/Dockerfile"));

        Assert.NotNull(entries);
        Assert.Equal(".", entries!["rootDirectory"]);
        Assert.Equal("true", entries["dockerUsesRepositoryRoot"]);
        Assert.Equal("apps/api/Dockerfile", entries["dockerfilePath"]);
        Assert.Equal("apps/api", entries["serviceDirectory"]);
    }

    [Fact]
    public void FromUnit_SubDirectoryContext_PointsTheDockerfileFromInsideTheContext()
    {
        var entries = DockerBuildEnvironmentResolver.FromUnit(
            DockerfileUnit("backend", Context("backend"), "backend/Dockerfile"));

        Assert.NotNull(entries);
        Assert.Equal("backend", entries!["rootDirectory"]);
        Assert.Equal("false", entries["dockerUsesRepositoryRoot"]);
        Assert.Equal("Dockerfile", entries["dockerfilePath"]);
        Assert.Equal("backend", entries["serviceDirectory"]);
    }

    [Fact]
    public void FromUnit_UserChosenContext_IsUsed()
    {
        var entries = DockerBuildEnvironmentResolver.FromUnit(DockerfileUnit(
            "apps/api",
            DetectedValue<string>.UserSet("", [CopyFromRoot], changedSinceChosen: false),
            "apps/api/Dockerfile"));

        Assert.NotNull(entries);
        Assert.Equal(".", entries!["rootDirectory"]);
        Assert.Equal("true", entries["dockerUsesRepositoryRoot"]);
    }

    [Fact]
    public void FromUnit_AppAtTheRoot_SendsNoServiceDirectory()
    {
        var entries = DockerBuildEnvironmentResolver.FromUnit(DockerfileUnit("", Context(""), "Dockerfile"));

        Assert.NotNull(entries);
        Assert.Equal(".", entries!["rootDirectory"]);
        Assert.Equal("Dockerfile", entries["dockerfilePath"]);
        Assert.False(entries.ContainsKey("serviceDirectory"));
    }

    [Fact]
    public void FromUnit_InconclusiveContext_IsNull()
    {
        Assert.Null(DockerBuildEnvironmentResolver.FromUnit(DockerfileUnit(
            "apps/api",
            DetectedValue<string>.Inconclusive("the COPY lines could not be read"),
            "apps/api/Dockerfile")));
    }

    [Theory]
    [InlineData(Builder.Railpack)]
    [InlineData(Builder.Static)]
    [InlineData(Builder.Nixpacks)]
    [InlineData(Builder.UserCompose)]
    public void FromUnit_BuilderWithoutADockerfile_IsNull(Builder builder)
    {
        Assert.Null(DockerBuildEnvironmentResolver.FromUnit(
            DockerfileUnit("apps/api", Context(""), "apps/api/Dockerfile", builder)));
    }

    [Fact]
    public void FromUnit_DockerfileOutsideItsContext_IsNull()
    {
        Assert.Null(DockerBuildEnvironmentResolver.FromUnit(
            DockerfileUnit("apps/api", Context("apps/api"), "docker/api.Dockerfile")));
    }

    /// <summary>
    /// The entries are only right if the Railway provider reads them back as the same root directory
    /// and RAILWAY_DOCKERFILE_PATH the legacy entries give for the same, correctly resolved layout.
    /// Asserted at the provider's boundary: the <c>serviceInstanceUpdate</c> and <c>variableUpsert</c>
    /// it sends.
    /// </summary>
    [Theory]
    [InlineData("apps/api", "", "apps/api/Dockerfile", ".", "true", "apps/api/Dockerfile")]
    [InlineData("backend", "backend", "backend/Dockerfile", "backend", "false", "Dockerfile")]
    [InlineData("iDaara.Server", "", "iDaara.Server/Dockerfile", ".", "true", "iDaara.Server/Dockerfile")]
    public async Task FromUnit_RoundTripsThroughTheRailwayProviderLikeTheLegacyEntries(
        string appRoot,
        string context,
        string dockerfile,
        string legacyRoot,
        string legacyUsesRoot,
        string legacyDockerfile)
    {
        var fromUnit = DockerBuildEnvironmentResolver.FromUnit(DockerfileUnit(appRoot, Context(context), dockerfile));
        Assert.NotNull(fromUnit);

        var legacy = new Dictionary<string, string>
        {
            ["rootDirectory"] = legacyRoot,
            ["dockerUsesRepositoryRoot"] = legacyUsesRoot,
            ["dockerfilePath"] = legacyDockerfile,
            ["serviceDirectory"] = appRoot,
        };

        var sentFromUnit = await RailwaySettingsSentForAsync(fromUnit!);
        var sentFromLegacy = await RailwaySettingsSentForAsync(legacy);

        Assert.Equal(sentFromLegacy, sentFromUnit);
        Assert.Equal(context.Length == 0 ? "." : context, sentFromUnit.RootDirectory);
        Assert.Equal(legacyDockerfile, sentFromUnit.DockerfileVariable);
    }

    private static async Task<(string? RootDirectory, string? DockerfileSetting, string? DockerfileVariable)> RailwaySettingsSentForAsync(
        IReadOnlyDictionary<string, string> entries)
    {
        JsonElement? update = null;
        JsonElement? variable = null;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, "https://backboard.railway.com/graphql/v2")
            .Respond(request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                if (body.Contains("ServiceInstanceDomains", StringComparison.Ordinal) ||
                    (body.Contains("serviceInstance", StringComparison.Ordinal) &&
                     body.Contains("serviceDomains", StringComparison.Ordinal)))
                {
                    return Graph("""{"data":{"serviceInstance":{"domains":{"serviceDomains":[]}}}}""");
                }

                if (body.Contains("serviceDomainCreate", StringComparison.Ordinal))
                {
                    return Graph("""{"data":{"serviceDomainCreate":{"id":"dom_1","domain":"api.up.railway.app","syncStatus":"ACTIVE"}}}""");
                }

                if (body.Contains("serviceInstanceUpdate", StringComparison.Ordinal))
                {
                    update = JsonDocument.Parse(body).RootElement.Clone();
                    return Graph("""{"data":{"serviceInstanceUpdate":true}}""");
                }

                if (body.Contains("variableUpsert", StringComparison.Ordinal))
                {
                    variable = JsonDocument.Parse(body).RootElement.Clone();
                    return Graph("""{"data":{"variableUpsert":true}}""");
                }

                if (body.Contains("ServiceProject", StringComparison.Ordinal))
                {
                    return Graph("""{"data":{"service":{"projectId":"proj_1"}}}""");
                }

                return Graph("""{"data":{"serviceInstanceDeployV2":"dep_1"}}""");
            });

        var services = new ServiceCollection();
        services.AddSingleton<IHttpClientFactory>(new MockHttpClientFactory(handler));
        var provider = new RailwayProvider(new RailwayGraphQlClientFactory
        {
            TestHttpClientFactory = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>()
        });

        var environment = new Dictionary<string, string>(entries) { ["framework"] = "docker" };
        await provider.TriggerDeploymentAsync(
            new ProviderCredentials("token"), "svc_1|env_1", "main", environment, CancellationToken.None);

        Assert.NotNull(update);
        var input = update!.Value.GetProperty("variables").GetProperty("input");
        string? Setting(string name) =>
            input.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        string? dockerfileVariable = null;
        if (variable is { } v)
        {
            var variableInput = v.GetProperty("variables").GetProperty("input");
            Assert.Equal("RAILWAY_DOCKERFILE_PATH", variableInput.GetProperty("name").GetString());
            dockerfileVariable = variableInput.GetProperty("value").GetString();
        }

        return (Setting("rootDirectory"), Setting("dockerfilePath"), dockerfileVariable);
    }

    private static HttpResponseMessage Graph(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(RailwayGraphQlTestSupport.EnhanceResponse(json), Encoding.UTF8, "application/json")
    };

    private sealed class MockHttpClientFactory(MockHttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = handler.ToHttpClient();
            client.BaseAddress = new Uri(RailwayGraphQlClientFactory.GraphQlEndpoint);
            return client;
        }
    }
}
