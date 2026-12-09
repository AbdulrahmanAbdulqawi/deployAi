using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Tests.Detection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using static DeployAI.Tests.Detection.DotnetWorkspaceMapperTests;

namespace DeployAI.Tests.Integration;

/// <summary>
/// <c>GET /api/github/repos/{owner}/{repo}/deployment-plan</c> through the real controller, binding and
/// authentication, with detection, the file reader and the legacy classifier faked (plan item 1.31).
/// </summary>
/// <remarks>
/// The wizard and <c>from-plan</c> read this response key by key, so the change is pinned at the wire:
/// every key a part had keeps its name, and what detection adds is beside it, never instead of it.
/// </remarks>
public sealed class DeploymentPlanEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string Token = "gh-token";

    private static readonly string[] LegacyPartKeys =
    [
        "role", "providerName", "rootDirectory", "serviceDirectory", "buildCommand", "installCommand",
        "startCommand", "outputDirectory", "framework", "dockerfilePath", "databaseEngine",
    ];

    private static readonly DeploymentPlan LegacyPlan = new(
        [new DeploymentPlanPart("server", "coolify", RootDirectory: "legacy", ServiceDirectory: "legacy", Framework: "node")],
        "high",
        "Looks like a Node server.",
        PlanKind: DeploymentPlanKind.CoolifySingle);

    private readonly WebApplicationFactory<Program> _app;
    private readonly Mock<IRepositoryClassifier> _classifier = new();
    private readonly Mock<IRepositoryReader> _reader = new();

    public DeploymentPlanEndpointTests(DeployAIWebApplicationFactory factory)
    {
        _classifier
            .Setup(c => c.ClassifyAsync(Token, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<RepositoryClassificationOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(LegacyPlan);

        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDetectionService>();
            services.AddScoped<IDetectionService, FakeDetection>();
            services.RemoveAll<IRepositoryClassifier>();
            services.AddSingleton(_classifier.Object);
            _reader.Setup(r => r.FindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                    It.IsAny<RepositoryLayout>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((RepositoryFile?)null);
            // Answered only through the server unit's own layout at the detected commit, so a plan that
            // offers Postgres proves the read went there.
            _reader.Setup(r => r.FindAsync(Token, "acme", "withdb", SnapshotFixture.DefaultSha,
                    It.Is<RepositoryLayout>(l => l.ProjectDirectory == "src/Api" && l.SearchPath[0] == "src/Api"),
                    "appsettings.json", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RepositoryFile("src/Api/appsettings.json",
                    """{ "ConnectionStrings": { "DefaultConnection": "Host=db;Database=shop;Username=postgres;Password=x" } }"""));
            services.RemoveAll<IRepositoryReader>();
            services.AddSingleton(_reader.Object);
            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns(Token);
            services.RemoveAll<IEncryptionService>();
            services.AddSingleton(encryption.Object);
        }));
    }

    [Fact]
    public async Task AFullStackRepository_IsPlannedFromDetection_KeepingEveryLegacyKey_AndAddingUnitPathAndEvidence()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/fullstack/deployment-plan?ref=main");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        Assert.Equal("coolify-fullstack", root.GetProperty("planKind").GetString());
        Assert.Equal("high", root.GetProperty("confidence").GetString());

        var parts = root.GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal(2, parts.Count);
        foreach (var part in parts)
        {
            var keys = part.EnumerateObject().Select(p => p.Name).ToHashSet();
            Assert.Superset(LegacyPartKeys.ToHashSet(), keys);
            Assert.Equal(LegacyPartKeys.Concat(["unitPath", "evidence"]).Order(), keys.Order());
        }

        var server = parts.Single(p => p.GetProperty("role").GetString() == "server");
        Assert.Equal("src/Api", server.GetProperty("unitPath").GetString());
        Assert.Equal("dotnet", server.GetProperty("framework").GetString());
        Assert.Contains("src/Api/Api.csproj",
            server.GetProperty("evidence").GetProperty("framework").EnumerateArray().Select(e => e.GetString()));
        var website = parts.Single(p => p.GetProperty("role").GetString() == "website");
        Assert.Equal("web", website.GetProperty("unitPath").GetString());

        var detection = root.GetProperty("detection");
        Assert.Equal("detection", detection.GetProperty("source").GetString());
        Assert.Equal(SnapshotFixture.DefaultSha, detection.GetProperty("commitSha").GetString());
        Assert.False(detection.GetProperty("inconclusive").GetBoolean());
        Assert.Equal(JsonValueKind.Array, detection.GetProperty("ambiguities").ValueKind);
        Assert.Equal(JsonValueKind.Array, detection.GetProperty("unsupported").ValueKind);
        Assert.Equal(JsonValueKind.Null, detection.GetProperty("fallbackReason").ValueKind);
        _classifier.VerifyNoOtherCalls();
    }

    /// <summary>
    /// The database is read where the deploy reads it (plan item 1.25): through the server unit's own
    /// layout, at the commit detection read, never a branch head (D16 was the wizard and the deploy
    /// finding the database two different ways). The unit's csproj comes from the snapshot detection
    /// already holds, so it costs no request.
    /// </summary>
    [Fact]
    public async Task TheDatabaseRequirement_IsReadThroughTheServerUnitsLayout_AtTheDetectedCommit()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/withdb/deployment-plan?ref=main");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var parts = body.RootElement.GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal(["server", "database"], parts.Select(p => p.GetProperty("role").GetString()));
        Assert.Equal("postgres", parts[1].GetProperty("databaseEngine").GetString());
        Assert.Equal(JsonValueKind.Null, parts[1].GetProperty("unitPath").ValueKind);
        _reader.Verify(r => r.FindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.Is<string?>(sha => sha != SnapshotFixture.DefaultSha), It.IsAny<RepositoryLayout>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _reader.Verify(r => r.FindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<RepositoryLayout>(), It.Is<string>(f => f.EndsWith(".csproj")), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ARepositoryDetectionCannotRead_FallsBackToTheClassifier_SaysSo_AndIsStill200()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/gone/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        var part = Assert.Single(root.GetProperty("parts").EnumerateArray());
        Assert.Equal("legacy", part.GetProperty("rootDirectory").GetString());
        Assert.Equal("coolify-single", root.GetProperty("planKind").GetString());
        var detection = root.GetProperty("detection");
        Assert.Equal("legacy", detection.GetProperty("source").GetString());
        Assert.Contains("could not read", detection.GetProperty("fallbackReason").GetString());
    }

    [Fact]
    public async Task ADetectionThatThrows_FallsBackToTheClassifier_NeverA500()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/explodes/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var detection = body.RootElement.GetProperty("detection");
        Assert.Equal("legacy", detection.GetProperty("source").GetString());
        // The exception's own text is for the server log, not the browser.
        Assert.DoesNotContain("fell over", detection.GetProperty("fallbackReason").GetString());
    }

    /// <summary>
    /// A Vite site beside a PHP API (Flask until plan item 1.37 taught detection Python, Go until 1.40). Detection
    /// cannot read PHP yet, so its plan would be the website alone; the classifier, which ranks other
    /// servers, plans both. Until detection reads the
    /// server, the classifier answers, and says why.
    /// </summary>
    [Fact]
    public async Task AServerDetectionCannotRead_BesideAWebsite_FallsBackToTheClassifier_NamingWhy()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/pyapi/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        Assert.Equal("legacy", Assert.Single(root.GetProperty("parts").EnumerateArray()).GetProperty("rootDirectory").GetString());
        var detection = root.GetProperty("detection");
        Assert.Equal("legacy", detection.GetProperty("source").GetString());
        var reason = detection.GetProperty("fallbackReason").GetString();
        Assert.Contains("PHP", reason);
        Assert.Contains("api", reason);
    }

    /// <summary>
    /// The plan's database reads come from the snapshot detection already took. A server at
    /// <c>apps/api</c> searches its own directory, every directory up to the build root and the root —
    /// four file names over each, one GitHub request apiece through the reader, most of them 404s; that
    /// alone broke the five-request budget for a monorepo scan. Now a file the tree says is absent costs
    /// nothing, a file the snapshot read costs nothing, and only a file listed but not read is fetched.
    /// </summary>
    [Fact]
    public async Task AMonorepoServersDatabaseReads_ComeFromTheSnapshot_FetchingOnlyAFileItListedButDidNotRead()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/monorepo/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var parts = body.RootElement.GetProperty("parts").EnumerateArray().ToList();
        Assert.Contains(parts, p => p.GetProperty("role").GetString() == "server"
                                    && p.GetProperty("unitPath").GetString() == "apps/api");
        // From apps/api/prisma/schema.prisma, which the snapshot read.
        Assert.Contains(parts, p => p.GetProperty("databaseEngine").ValueKind == JsonValueKind.String
                                    && p.GetProperty("databaseEngine").GetString() == "postgres");
        // Exactly one request: the root docker-compose.yml the tree lists but the snapshot did not read.
        _reader.Verify(r => r.FindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<RepositoryLayout>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _reader.Verify(r => r.FindAsync(Token, "acme", "monorepo", SnapshotFixture.DefaultSha,
            It.Is<RepositoryLayout>(l => l.SearchPath.Count == 1 && l.SearchPath[0] == ""),
            "docker-compose.yml", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnInconclusiveDetectionWithNothingToDeploy_FallsBackToTheClassifier()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/blind/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var detection = body.RootElement.GetProperty("detection");
        Assert.Equal("legacy", detection.GetProperty("source").GetString());
        Assert.False(string.IsNullOrWhiteSpace(detection.GetProperty("fallbackReason").GetString()));
    }

    private async Task<HttpClient> SignedInClientAsync()
    {
        var userId = Guid.NewGuid();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Users.Add(new User
            {
                Id = userId,
                GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
                GitHubLogin = $"user-{userId:N}",
                GitHubTokenEncrypted = [1, 2, 3],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        string accessToken;
        using (var scope = _app.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    /// <summary>Detection for a handful of fixed repositories, run through the real pipeline.</summary>
    private sealed class FakeDetection : IDetectionService
    {
        private static readonly DetectionPipeline Pipeline = new();

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct)
        {
            Assert.Equal(Token, githubToken);
            switch (repo)
            {
                case "fullstack":
                    var snapshot = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                        .Path("web/package-lock.json")
                        .File("Shop.sln", Sln(@"src\Api\Api.csproj"))
                        .File("src/Api/Api.csproj", Web())
                        .Build();
                    var result = Pipeline.Detect(snapshot, []);
                    return Task.FromResult(new ProjectDetection(snapshot, result, null, result));
                case "withdb":
                    var withDb = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("Shop.sln", Sln(@"src\Api\Api.csproj"))
                        .File("src/Api/Api.csproj", Web())
                        .Path("src/Api/appsettings.json")
                        .Build();
                    var withDbResult = Pipeline.Detect(withDb, []);
                    return Task.FromResult(new ProjectDetection(withDb, withDbResult, null, withDbResult));
                case "pyapi":
                    var pyapi = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"},"devDependencies":{"vite":"^5"}}""")
                        .Path("web/package-lock.json")
                        .File("api/composer.json", """{"name":"acme/api","require":{"laravel/framework":"^11.0"}}""")
                        .Path("api/artisan")
                        .Build();
                    var pyapiResult = Pipeline.Detect(pyapi, []);
                    return Task.FromResult(new ProjectDetection(pyapi, pyapiResult, null, pyapiResult));
                case "monorepo":
                    var monorepo = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("package.json", """{"name":"acme","private":true,"scripts":{"build":"turbo run build"},"devDependencies":{"turbo":"^2"}}""")
                        .File("pnpm-workspace.yaml", "packages:\n  - apps/*\n  - packages/*\n")
                        .Path("pnpm-lock.yaml")
                        .File("turbo.json", "{}")
                        .Path("docker-compose.yml")
                        .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                        .File("apps/api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4","@prisma/client":"^5"}}""")
                        .File("apps/api/prisma/schema.prisma", "datasource db {\n  provider = \"postgresql\"\n  url = env(\"DATABASE_URL\")\n}\n")
                        .Build();
                    var monorepoResult = Pipeline.Detect(monorepo, []);
                    return Task.FromResult(new ProjectDetection(monorepo, monorepoResult, null, monorepoResult));
                case "blind":
                    var blind = SnapshotFixture.Repo($"{owner}/{repo}").Truncated().Build();
                    var blindResult = Pipeline.Detect(blind, []);
                    return Task.FromResult(new ProjectDetection(blind, blindResult, null, blindResult));
                case "explodes":
                    throw new InvalidOperationException("the snapshot service fell over");
                default:
                    return Task.FromResult(new ProjectDetection(null, null, $"Detection could not read {owner}/{repo} at {gitRef}."));
            }
        }

        public Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException("The deployment plan is asked before any project exists.");

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException("The deployment plan is asked before any project exists.");
    }
}
