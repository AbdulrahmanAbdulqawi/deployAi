using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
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
/// authentication, with detection and the file reader faked (plan item 1.31). The GitHub service is
/// mocked only to prove no path lists the repository any more (plan item 1.43): the classifier that did
/// is no longer a dependency of the endpoint, and its listing was the only way to reach it.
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

    private readonly WebApplicationFactory<Program> _app;
    private readonly Mock<IGitHubService> _gitHub = new();
    private readonly Mock<IRepositoryReader> _reader = new();

    public DeploymentPlanEndpointTests(DeployAIWebApplicationFactory factory)
    {
        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDetectionService>();
            services.AddScoped<IDetectionService, FakeDetection>();
            services.RemoveAll<IGitHubService>();
            services.AddSingleton(_gitHub.Object);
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
        VerifyTheRepositoryWasNeverListed();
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

    /// <summary>
    /// Plan item 1.43: an unreadable repository used to get the classifier's plan — a second answer,
    /// read a different way, that disagreed with what the deploy would then do. Now it is no plan at
    /// all, saying why, in the same shape.
    /// </summary>
    [Fact]
    public async Task ARepositoryDetectionCannotRead_IsUnread_WithTheReason_AndIsStill200()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/gone/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        Assert.Empty(root.GetProperty("parts").EnumerateArray());
        Assert.Equal("low", root.GetProperty("confidence").GetString());
        var detection = root.GetProperty("detection");
        Assert.Equal("unread", detection.GetProperty("source").GetString());
        Assert.True(detection.GetProperty("inconclusive").GetBoolean());
        Assert.Contains("could not read", Assert.Single(detection.GetProperty("reasons").EnumerateArray()).GetString());
        VerifyTheRepositoryWasNeverListed();
    }

    /// <summary>An unread plan has exactly the keys a detected one has, so the client reads one shape.</summary>
    [Fact]
    public async Task AnUnreadPlan_HasTheSameKeys_AsADetectedOne()
    {
        var client = await SignedInClientAsync();

        using var unread = JsonDocument.Parse(await client.GetStringAsync("/api/github/repos/acme/gone/deployment-plan"));
        using var detected = JsonDocument.Parse(await client.GetStringAsync("/api/github/repos/acme/fullstack/deployment-plan"));

        Assert.Equal(Keys(detected.RootElement), Keys(unread.RootElement));
        Assert.Equal(Keys(detected.RootElement.GetProperty("detection")), Keys(unread.RootElement.GetProperty("detection")));
        Assert.DoesNotContain("fallbackReason", Keys(detected.RootElement.GetProperty("detection")));
    }

    [Fact]
    public async Task ADetectionThatThrows_IsUnread_NeverA500()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/explodes/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var detection = body.RootElement.GetProperty("detection");
        Assert.Equal("unread", detection.GetProperty("source").GetString());
        var reason = Assert.Single(detection.GetProperty("reasons").EnumerateArray()).GetString();
        // The exception's own text is for the server log, not the browser.
        Assert.DoesNotContain("fell over", reason);
        Assert.DoesNotContain("older repository scan", reason);
        VerifyTheRepositoryWasNeverListed();
    }

    /// <summary>
    /// A Vite site beside an API detection cannot read (PHP until plan item 2.8, Ruby until 2.11, Java until 2.13;
    /// now a synthetic unit of no known ecosystem). Detection cannot read it, and the classifier used to answer
    /// instead; now detection's plan is the website, the API is listed as a server it cannot deploy,
    /// and one question asks whether to deploy the website alone.
    /// </summary>
    [Fact]
    public async Task AServerDetectionCannotRead_BesideAWebsite_IsTheWebsite_AnUnsupportedServer_AndTheDeployQuestion()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/pyapi/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        var website = Assert.Single(root.GetProperty("parts").EnumerateArray());
        Assert.Equal("website", website.GetProperty("role").GetString());
        Assert.Equal("web", website.GetProperty("unitPath").GetString());
        Assert.Equal("low", root.GetProperty("confidence").GetString());
        var detection = root.GetProperty("detection");
        Assert.Equal("detection", detection.GetProperty("source").GetString());
        var unsupported = Assert.Single(detection.GetProperty("unsupported").EnumerateArray());
        Assert.Equal("api", unsupported.GetProperty("unitPath").GetString());
        Assert.Equal("server", unsupported.GetProperty("role").GetString());
        var question = Assert.Single(detection.GetProperty("ambiguities").EnumerateArray());
        Assert.Equal("deploy", question.GetProperty("field").GetString());
        Assert.Equal("api", question.GetProperty("unitPath").GetString());
        Assert.Equal(["false"], question.GetProperty("candidates").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains("unrecognised", question.GetProperty("reason").GetString());
        VerifyTheRepositoryWasNeverListed();
    }

    /// <summary>
    /// A Spring Boot app on Maven (plan item 2.13): one server part, from detection, named as what it is.
    /// Before 2.13 pom.xml was never read and the same repository planned nothing.
    /// </summary>
    [Fact]
    public async Task ASpringBootApp_IsOneJavaServerPart_FromDetection()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/spring/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        var detection = root.GetProperty("detection");
        Assert.Equal("detection", detection.GetProperty("source").GetString());
        Assert.Empty(detection.GetProperty("unsupported").EnumerateArray());
        var server = Assert.Single(root.GetProperty("parts").EnumerateArray());
        Assert.Equal("server", server.GetProperty("role").GetString());
        Assert.Equal("spring-boot", server.GetProperty("framework").GetString());
        Assert.Equal("", server.GetProperty("unitPath").GetString());
        Assert.Contains("a Java server", root.GetProperty("plainSummary").GetString());
        VerifyTheRepositoryWasNeverListed();
    }

    /// <summary>
    /// A Rails app (plan item 2.11): one server part, from detection, named as what it is. Before 2.11 the
    /// same repository was "a Ruby app DeployAt cannot detect" and the plan was unread.
    /// </summary>
    [Fact]
    public async Task ARailsApp_IsOneRubyServerPart_FromDetection()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/rails/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        var detection = root.GetProperty("detection");
        Assert.Equal("detection", detection.GetProperty("source").GetString());
        Assert.Empty(detection.GetProperty("unsupported").EnumerateArray());
        // Its Gemfile lists pg, so the PostgreSQL it opens is part of the plan (2026-12-15: dependency lists
        // outside .NET were never read, and a Rails app was offered no database).
        var parts = root.GetProperty("parts").EnumerateArray().ToList();
        var server = Assert.Single(parts, part => part.GetProperty("role").GetString() == "server");
        Assert.Contains(parts, part => part.GetProperty("role").GetString() == "database");
        Assert.Equal("rails", server.GetProperty("framework").GetString());
        Assert.Equal("", server.GetProperty("unitPath").GetString());
        Assert.Contains("a Ruby server", root.GetProperty("plainSummary").GetString());
        VerifyTheRepositoryWasNeverListed();
    }

    /// <summary>
    /// A Phoenix app (plan item 2.20): one server part, from detection, named as what it is. Before 2.20
    /// mix.exs was never read and the same repository planned nothing.
    /// </summary>
    [Fact]
    public async Task APhoenixApp_IsOneElixirServerPart_FromDetection()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/phoenix/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        var detection = root.GetProperty("detection");
        Assert.Equal("detection", detection.GetProperty("source").GetString());
        Assert.Empty(detection.GetProperty("unsupported").EnumerateArray());
        var server = Assert.Single(root.GetProperty("parts").EnumerateArray());
        Assert.Equal("server", server.GetProperty("role").GetString());
        Assert.Equal("phoenix", server.GetProperty("framework").GetString());
        Assert.Equal("", server.GetProperty("unitPath").GetString());
        Assert.Contains("an Elixir server", root.GetProperty("plainSummary").GetString());
        VerifyTheRepositoryWasNeverListed();
    }

    /// <summary>
    /// A Fresh app (plan item 2.23): one server part, from detection, named as what it is. Before 2.23
    /// deno.json was never read and the same repository planned nothing.
    /// </summary>
    [Fact]
    public async Task AFreshApp_IsOneDenoServerPart_FromDetection()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/fresh/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        var detection = root.GetProperty("detection");
        Assert.Equal("detection", detection.GetProperty("source").GetString());
        Assert.Empty(detection.GetProperty("unsupported").EnumerateArray());
        var server = Assert.Single(root.GetProperty("parts").EnumerateArray());
        Assert.Equal("server", server.GetProperty("role").GetString());
        Assert.Equal("fresh", server.GetProperty("framework").GetString());
        Assert.Equal("", server.GetProperty("unitPath").GetString());
        Assert.Contains("a Deno server", root.GetProperty("plainSummary").GetString());
        VerifyTheRepositoryWasNeverListed();
    }

    /// <summary>A Vite site beside a Flask API: both parts, from detection, which reads Python now (1.37).</summary>
    [Fact]
    public async Task AViteSiteBesideAFlaskApi_IsTwoPartsFromDetection()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/flask/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        Assert.Equal("detection", root.GetProperty("detection").GetProperty("source").GetString());
        var parts = root.GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal(["website", "server"], parts.Select(p => p.GetProperty("role").GetString()));
        Assert.Equal("web", parts[0].GetProperty("unitPath").GetString());
        Assert.Equal("api", parts[1].GetProperty("unitPath").GetString());
        Assert.Equal("flask", parts[1].GetProperty("framework").GetString());
        VerifyTheRepositoryWasNeverListed();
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

    /// <summary>
    /// Plan item 3.37: a database a compose file declares is listed in the plan, so the wizard can offer to
    /// run it before the project exists.
    /// </summary>
    [Fact]
    public async Task AComposeMySql_IsADeclaredDatastore_WithItsEngineAndVersion()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/composedb/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var declared = body.RootElement.GetProperty("detection").GetProperty("declaredDatastores").EnumerateArray().ToList();
        var db = declared[0];
        Assert.Equal("db", db.GetProperty("name").GetString());
        Assert.Equal("mysql", db.GetProperty("engine").GetString());
        Assert.Equal("8.4", db.GetProperty("version").GetString());
        Assert.Equal("docker-compose.yml", db.GetProperty("sourcePath").GetString());
    }

    /// <summary>
    /// Plan item 3.41: a named volume a built compose service mounts is listed in the plan with the
    /// zero-downtime warning, so the wizard can show it before the project exists. The datastore's own
    /// volume is not an app's and is not listed.
    /// </summary>
    [Fact]
    public async Task AComposeServicesNamedVolume_IsADeclaredVolume_WithTheZeroDowntimeWarning()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/composevolume/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var volume = Assert.Single(body.RootElement.GetProperty("detection").GetProperty("declaredVolumes").EnumerateArray());
        Assert.Equal("uploads", volume.GetProperty("name").GetString());
        Assert.Equal("/app/uploads", volume.GetProperty("mountPath").GetString());
        Assert.Equal("api", volume.GetProperty("serviceName").GetString());
        Assert.Equal("api", volume.GetProperty("unitPath").GetString());
        Assert.Equal("docker-compose.yml", volume.GetProperty("declaredIn").GetString());
        Assert.Equal(VolumeWarnings.ZeroDowntime, volume.GetProperty("warning").GetString());
    }

    [Fact]
    public async Task AnInconclusiveDetectionWithNothingToDeploy_IsUnread()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/blind/deployment-plan");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        Assert.Empty(root.GetProperty("parts").EnumerateArray());
        var detection = root.GetProperty("detection");
        Assert.Equal("unread", detection.GetProperty("source").GetString());
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(detection.GetProperty("reasons").EnumerateArray()).GetString()));
        VerifyTheRepositoryWasNeverListed();
    }

    private static IReadOnlyList<string> Keys(JsonElement element) =>
        element.EnumerateObject().Select(p => p.Name).Order().ToList();

    /// <summary>
    /// The classifier answered by listing the repository; detection reads its own snapshot. A listing
    /// call here would mean a legacy path still answers part of the plan.
    /// </summary>
    private void VerifyTheRepositoryWasNeverListed()
    {
        _gitHub.Verify(g => g.ListAllContentsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _gitHub.Verify(g => g.ListContentsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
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
                        .Build();
                    // No manifest the map reads is undetectable since Ruby (2.11) and Java (2.13): the API is synthetic.
                    var pyapiResult = Pipeline.Detect(pyapi, []).WithUndetectableApp("api");
                    return Task.FromResult(new ProjectDetection(pyapi, pyapiResult, null, pyapiResult));
                case "spring":
                    var spring = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("pom.xml", """
                            <project>
                              <parent><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-parent</artifactId><version>3.3.0</version><relativePath/></parent>
                              <artifactId>demo</artifactId>
                              <dependencies><dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-web</artifactId></dependency></dependencies>
                            </project>
                            """)
                        .Path("mvnw")
                        .Build();
                    var springResult = Pipeline.Detect(spring, []);
                    return Task.FromResult(new ProjectDetection(spring, springResult, null, springResult));
                case "rails":
                    var rails = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("Gemfile", "source 'https://rubygems.org'\ngem 'rails', '~> 7.1'\ngem 'pg'\n")
                        .Path("Gemfile.lock")
                        .Path("bin/rails")
                        .Path("config/application.rb")
                        .Path("db/migrate/20240101000000_create_users.rb")
                        .Build();
                    var railsResult = Pipeline.Detect(rails, []);
                    return Task.FromResult(new ProjectDetection(rails, railsResult, null, railsResult));
                case "phoenix":
                    var phoenix = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("mix.exs", "defmodule Hello.MixProject do\n  use Mix.Project\n  def project, do: [app: :hello, elixir: \"~> 1.15\", deps: deps()]\n  defp deps, do: [{:phoenix, \"~> 1.7\"}, {:ecto_sql, \"~> 3.10\"}]\nend\n")
                        .Path("mix.lock")
                        .Path("priv/repo/migrations/20240101000000_create_users.exs")
                        .Build();
                    var phoenixResult = Pipeline.Detect(phoenix, []);
                    return Task.FromResult(new ProjectDetection(phoenix, phoenixResult, null, phoenixResult));
                case "fresh":
                    var fresh = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("deno.json", """{"tasks":{"build":"vite build","start":"deno serve -A _fresh/server.js"},"imports":{"fresh":"jsr:@fresh/core@^2.0.0"}}""")
                        .Path("deno.lock")
                        .Path("main.ts")
                        .Build();
                    var freshResult = Pipeline.Detect(fresh, []);
                    return Task.FromResult(new ProjectDetection(fresh, freshResult, null, freshResult));
                case "flask":
                    var flask = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"},"devDependencies":{"vite":"^5"}}""")
                        .Path("web/package-lock.json")
                        .File("api/requirements.txt", "flask>=3.0\ngunicorn\n")
                        .Path("api/app.py")
                        .Build();
                    var flaskResult = Pipeline.Detect(flask, []);
                    return Task.FromResult(new ProjectDetection(flask, flaskResult, null, flaskResult));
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
                case "composedb":
                    var composeDb = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("package.json", """{"name":"app","scripts":{"start":"node index.js"},"dependencies":{"express":"^4.19.0"}}""")
                        .Path("package-lock.json")
                        .File("docker-compose.yml", "services:\n  db:\n    image: mysql:8.4\n")
                        .Build();
                    var composeDbResult = Pipeline.Detect(composeDb, []);
                    return Task.FromResult(new ProjectDetection(composeDb, composeDbResult, null, composeDbResult));
                case "composevolume":
                    var composeVolume = SnapshotFixture.Repo($"{owner}/{repo}")
                        .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4.19.0"}}""")
                        .Path("api/package-lock.json")
                        .File("docker-compose.yml",
                            "services:\n  api:\n    build: ./api\n    volumes:\n      - uploads:/app/uploads\n      - ./api:/app\n"
                            + "  db:\n    image: postgres:16\n    volumes:\n      - pgdata:/var/lib/postgresql/data\n")
                        .Build();
                    var composeVolumeResult = Pipeline.Detect(composeVolume, []);
                    return Task.FromResult(new ProjectDetection(composeVolume, composeVolumeResult, null, composeVolumeResult));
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
