using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeployAI.Api.Services.Detection;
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
/// The wizard's and the settings panel's four scan endpoints — <c>build-profile</c>,
/// <c>server-build-profile</c>, <c>database-requirements</c>, <c>env-schema</c> — through the real
/// controller, answered from the unit detection finds at the requested path (plan item 1.35).
/// </summary>
/// <remarks>
/// GitHub is an in-memory repository and detection runs the real pipeline over the same files. Since
/// plan item 1.43 nothing else answers: where detection finds no unit, the endpoint says why rather
/// than asking the older readers. Each of these endpoints used to find the app its own way
/// (<c>docs/research/deployat-current-detection.md</c>): a folder holding an API and its tests gave no
/// app directory at all (D6), a compose file under <c>backend/</c> was never read (D16), and a Vite
/// app's output came back as <c>dist/web</c> (D17).
/// </remarks>
public sealed class GitHubScanEndpointsTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string Token = "gh-token";

    private const string Compose = """
        services:
          api:
            build: .
          db:
            image: postgres:16
            environment:
              POSTGRES_DB: shop
        """;

    private const string Appsettings = """
        { "Jwt": { "Key": "", "Issuer": "shop" }, "ConnectionStrings": { "DefaultConnection": "" } }
        """;

    /// <summary>An API at backend/src/Api, its tests beside it, a compose file at backend/.</summary>
    private static readonly IReadOnlyDictionary<string, string> Layered = new Dictionary<string, string>
    {
        ["backend/Shop.sln"] = Sln(@"src\Api\Api.csproj", @"tests\Api.Tests\Api.Tests.csproj"),
        ["backend/src/Api/Api.csproj"] = Web(),
        ["backend/src/Api/Program.cs"] = "var app = WebApplication.CreateBuilder(args).Build(); app.Run();",
        ["backend/src/Api/appsettings.json"] = Appsettings,
        ["backend/tests/Api.Tests/Api.Tests.csproj"] = Test(@"..\..\src\Api\Api.csproj"),
        ["backend/docker-compose.yml"] = Compose,
    };

    /// <summary>A Vite site at web/.</summary>
    private static readonly IReadOnlyDictionary<string, string> Vite = new Dictionary<string, string>
    {
        ["web/package.json"] = """{"name":"web","scripts":{"build":"vite build","dev":"vite"},"devDependencies":{"vite":"^5"}}""",
        ["web/package-lock.json"] = "{}",
        ["web/index.html"] = "<html></html>",
    };

    /// <summary>A Next.js app that runs its own API routes: one website, no server.</summary>
    private static readonly IReadOnlyDictionary<string, string> NextApp = new Dictionary<string, string>
    {
        ["package.json"] = """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"15.2.4"}}""",
        ["package-lock.json"] = "{}",
        [".env.example"] = "DATABASE_URL=\nFEATURE_FLAGS=\n",
        ["lib/config.js"] = """export function secret() { return process.env.SESSION_SECRET; }""",
    };

    /// <summary>A Go server whose settings are declared only where its code reads them.</summary>
    private static readonly IReadOnlyDictionary<string, string> GoAdmin = new Dictionary<string, string>
    {
        ["go.mod"] = "module example.com/notes\n\ngo 1.23\n",
        ["main.go"] = """
            package main

            import "os"

            func main() {
                email, password := os.Getenv("ADMIN_EMAIL"), os.Getenv("ADMIN_PASSWORD")
                _ = os.Getenv("PORT")
                _, _ = email, password
            }
            """,
        ["internal/config/config.go"] = """
            package config

            import "os"

            func Level() string { v, _ := os.LookupEnv("LOG_LEVEL"); return v }
            """,
        ["main_test.go"] = """package main; import "os"; var _ = os.Getenv("ONLY_IN_TESTS")""",
        ["vendor/example.com/lib/lib.go"] = """package lib; import "os"; var _ = os.Getenv("ONLY_IN_A_DEPENDENCY")""",
    };

    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> Repos = new()
    {
        ["goadmin"] = GoAdmin,
        ["nextapp"] = NextApp,
        ["layered"] = Layered,
        ["vite"] = Vite,
        // Same files, but detection throws: every endpoint must answer the old way, never a 500.
        ["explodes"] = Layered,
        ["explodes-vite"] = Vite,
    };

    private readonly WebApplicationFactory<Program> _app;
    private readonly Mock<IGitHubService> _gh = InMemoryGitHub();

    public GitHubScanEndpointsTests(DeployAIWebApplicationFactory factory)
    {
        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDetectionService>();
            services.AddScoped<IDetectionService, FakeDetection>();
            services.RemoveAll<IGitHubService>();
            services.AddSingleton(_gh.Object);
            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns(Token);
            services.RemoveAll<IEncryptionService>();
            services.AddSingleton(encryption.Object);
        }));
    }

    // ---- server-build-profile ----------------------------------------------------------------

    /// <summary>
    /// D6: a folder holding an API and its tests. Discovery took the first project file it found, or
    /// guessed from the folder name; detection knows which project is the web app.
    /// </summary>
    [Fact]
    public async Task ServerBuildProfile_ForAServerConfiguredAtItsBuildRoot_NamesTheApi_NotItsTests()
    {
        var root = await GetAsync("/api/github/repos/acme/layered/server-build-profile?path=backend");

        Assert.Equal("backend/src/Api", root.GetProperty("serviceDirectory").GetString());
        // Where it builds: detection's build context, the lowest directory holding the API and every
        // project it references — here the API alone. The deployment plan's server part says the same.
        Assert.Equal("backend/src/Api", root.GetProperty("rootDirectory").GetString());
        Assert.Equal("dotnet", root.GetProperty("framework").GetString());
        AssertDetection(root, "detection", "backend/src/Api");
    }

    private static readonly string[] ServerProfileValueKeys =
        ["rootDirectory", "buildCommand", "installCommand", "startCommand", "framework", "dockerfilePath", "serviceDirectory"];

    [Fact]
    public async Task ServerBuildProfile_WhenDetectionFails_IsEveryKeyNull_Unread_WithTheReason()
    {
        var detected = await GetAsync("/api/github/repos/acme/layered/server-build-profile?path=backend");
        var unread = await GetAsync("/api/github/repos/acme/explodes/server-build-profile?path=backend");

        string[] keys = [.. ServerProfileValueKeys, "detection", "evidence", "unitPath"];
        Assert.Equal(keys.Order(), Keys(detected));
        Assert.Equal(keys.Order(), Keys(unread));
        AssertAllNull(unread, ServerProfileValueKeys);
        AssertDetection(unread, "unread", null);
        AssertNoEvidence(unread);
    }

    /// <summary>
    /// Plan item 1.43: a folder detection found no server in used to be answered by discovery, which
    /// guessed from the folder: a second answer that disagreed with the plan's. Now it says so.
    /// </summary>
    [Fact]
    public async Task ServerBuildProfile_ForAFolderWithNoServer_IsEveryKeyNull_SayingWhy()
    {
        var root = await GetAsync("/api/github/repos/acme/vite/server-build-profile?path=api");

        AssertAllNull(root, ServerProfileValueKeys);
        AssertDetection(root, "unread", null);
        Assert.Contains("no server", root.GetProperty("detection").GetProperty("reason").GetString());
    }

    // ---- database-requirements ---------------------------------------------------------------

    /// <summary>D16: the endpoint read the repository root's compose file only.</summary>
    [Fact]
    public async Task DatabaseRequirements_ReadsTheComposeFileUnderTheServersBuildRoot()
    {
        var root = await GetAsync("/api/github/repos/acme/layered/database-requirements?path=backend");

        Assert.True(root.GetProperty("requiresPostgres").GetBoolean());
        AssertDetection(root, "detection", "backend/src/Api");
    }

    [Fact]
    public async Task DatabaseRequirements_KeepsEveryKey_AndWhenDetectionFails_IsAllFalse_Inconclusive_WithTheReason()
    {
        var detected = await GetAsync("/api/github/repos/acme/layered/database-requirements?path=backend");
        var unread = await GetAsync("/api/github/repos/acme/explodes/database-requirements?path=backend");

        string[] keys = ["requiresPostgres", "requiresRedis", "connectionStringKeys", "postgresDatabaseName", "isInconclusive", "detection"];
        Assert.Equal(keys.Order(), Keys(detected));
        Assert.Equal(keys.Order(), Keys(unread));
        Assert.False(detected.GetProperty("isInconclusive").GetBoolean());
        AssertNoDatabase(unread);
        AssertDetection(unread, "unread", null);
    }

    [Fact]
    public async Task DatabaseRequirements_ForAFolderWithNoServer_IsAllFalse_Inconclusive_SayingWhy()
    {
        var root = await GetAsync("/api/github/repos/acme/vite/database-requirements?path=api");

        AssertNoDatabase(root);
        AssertDetection(root, "unread", null);
    }

    // ---- build-profile -----------------------------------------------------------------------

    /// <summary>
    /// D17: the classifier's frontend reader guessed <c>dist/web</c> from the folder name; the build
    /// writes <c>web/dist</c>. The response says it from the root directory, <c>dist</c>, because that is
    /// how every reader of a target's output directory takes it — Coolify's <c>publish_directory</c>
    /// under the base directory, the generated SSR image, and the deployment plan's own part — and a
    /// repository path there would be read as <c>web/web/dist</c>.
    /// </summary>
    [Fact]
    public async Task BuildProfile_ForAViteAppInAFolder_ReportsWhereTheBuildActuallyWrites()
    {
        var root = await GetAsync("/api/github/repos/acme/vite/build-profile?path=web");

        Assert.Equal("web", root.GetProperty("rootDirectory").GetString());
        Assert.Equal("dist", root.GetProperty("outputDirectory").GetString());
        Assert.Equal("vite", root.GetProperty("framework").GetString());
        AssertDetection(root, "detection", "web");
    }

    private static readonly string[] BuildProfileValueKeys =
        ["rootDirectory", "buildCommand", "installCommand", "outputDirectory", "framework"];

    [Fact]
    public async Task BuildProfile_WhenDetectionFails_IsEveryKeyNull_Unread_WithTheReason()
    {
        var detected = await GetAsync("/api/github/repos/acme/vite/build-profile?path=web");
        var unread = await GetAsync("/api/github/repos/acme/explodes-vite/build-profile?path=web");

        string[] keys = [.. BuildProfileValueKeys, "detection", "evidence", "unitPath"];
        Assert.Equal(keys.Order(), Keys(detected));
        Assert.Equal(keys.Order(), Keys(unread));
        AssertAllNull(unread, BuildProfileValueKeys);
        AssertDetection(unread, "unread", null);
        AssertNoEvidence(unread);
    }

    [Fact]
    public async Task BuildProfile_ForAFolderWithNoWebsite_IsEveryKeyNull_SayingWhy()
    {
        var root = await GetAsync("/api/github/repos/acme/layered/build-profile?path=backend");

        AssertAllNull(root, BuildProfileValueKeys);
        AssertDetection(root, "unread", null);
        Assert.Contains("no website", root.GetProperty("detection").GetProperty("reason").GetString());
    }

    // ---- env-schema --------------------------------------------------------------------------

    /// <summary>
    /// The resolver looks one level below the configured folder; this API is two. The scan reports where
    /// it looked, and that is now the unit's own directory.
    /// </summary>
    [Fact]
    public async Task EnvSchema_ReadsWhereTheUnitLives_AndSaysSo()
    {
        var root = await GetAsync("/api/github/repos/acme/layered/env-schema?serverPath=backend");

        Assert.Equal("backend/src/Api", root.GetProperty("projectDirectory").GetString());
        Assert.Equal(["backend/src/Api", "backend/src", "backend", ""],
            root.GetProperty("searchedIn").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains(root.GetProperty("vars").EnumerateArray(), v => v.GetProperty("name").GetString() == "Jwt__Key");
        Assert.False(root.GetProperty("inconclusive").GetBoolean());
        AssertDetection(root, "detection", "backend/src/Api");
    }

    /// <summary>
    /// A Go test app's ADMIN_EMAIL and ADMIN_PASSWORD were declared only in its code (2026-12-15); the scan
    /// read configuration files alone and the wizard asked for nothing. Its own source is read now, never its
    /// tests or vendored dependencies.
    /// </summary>
    [Fact]
    public async Task EnvSchema_ReadsTheSettingsTheAppsOwnCodeReads()
    {
        var root = await GetAsync("/api/github/repos/acme/goadmin/env-schema");

        var vars = root.GetProperty("vars").EnumerateArray().ToDictionary(v => v.GetProperty("name").GetString()!);
        Assert.Equal(["ADMIN_EMAIL", "ADMIN_PASSWORD", "LOG_LEVEL"], vars.Keys.Order());
        Assert.False(vars["ADMIN_EMAIL"].GetProperty("hasDefault").GetBoolean());
        Assert.True(vars["ADMIN_PASSWORD"].GetProperty("isSecret").GetBoolean());
        Assert.True(vars["LOG_LEVEL"].GetProperty("hasDefault").GetBoolean());
        Assert.False(root.GetProperty("inconclusive").GetBoolean());
    }

    /// <summary>
    /// The Next.js test app (2026-12-15) is one website that runs its own API routes. The scan looked only
    /// for a server, answered "could not look", and the wizard asked for nothing. Such a website is read.
    /// </summary>
    [Fact]
    public async Task EnvSchema_ReadsAWebsiteThatRendersOnAServer_WhenThereIsNoServer()
    {
        var root = await GetAsync("/api/github/repos/acme/nextapp/env-schema");

        var names = root.GetProperty("vars").EnumerateArray().Select(v => v.GetProperty("name").GetString()).ToList();
        Assert.Contains("SESSION_SECRET", names);
        Assert.Contains("FEATURE_FLAGS", names);
        Assert.False(root.GetProperty("inconclusive").GetBoolean());
    }

    [Fact]
    public async Task EnvSchema_KeepsEveryKey_AndWhenDetectionFails_IsInconclusive_WithTheReason()
    {
        var detected = await GetAsync("/api/github/repos/acme/layered/env-schema?serverPath=backend");
        var unread = await GetAsync("/api/github/repos/acme/explodes/env-schema?serverPath=backend");

        string[] keys = ["vars", "scanned", "notFound", "inconclusive", "projectDirectory", "searchedIn", "detection"];
        Assert.Equal(keys.Order(), Keys(detected));
        Assert.Equal(keys.Order(), Keys(unread));
        AssertNoEnv(unread);
        AssertDetection(unread, "unread", null);
    }

    [Fact]
    public async Task EnvSchema_ForAFolderWithNoServer_IsInconclusive_SayingWhy()
    {
        var root = await GetAsync("/api/github/repos/acme/vite/env-schema?serverPath=api");

        AssertNoEnv(root);
        AssertDetection(root, "unread", null);
    }

    // ---- no listing (plan item 1.43) ---------------------------------------------------------

    /// <summary>
    /// The legacy readers listed directories to guess where the app was: the layout resolver, the
    /// discovery's ranking, the project locator. Detection reads one snapshot; no path through these
    /// endpoints lists the repository again.
    /// </summary>
    [Theory]
    [InlineData("/api/github/repos/acme/layered/server-build-profile?path=backend")]
    [InlineData("/api/github/repos/acme/explodes/server-build-profile?path=backend")]
    [InlineData("/api/github/repos/acme/vite/server-build-profile?path=api")]
    [InlineData("/api/github/repos/acme/vite/build-profile?path=web")]
    [InlineData("/api/github/repos/acme/explodes-vite/build-profile?path=web")]
    [InlineData("/api/github/repos/acme/layered/build-profile?path=backend")]
    [InlineData("/api/github/repos/acme/layered/database-requirements?path=backend")]
    [InlineData("/api/github/repos/acme/explodes/database-requirements?path=backend")]
    [InlineData("/api/github/repos/acme/vite/database-requirements?path=api")]
    [InlineData("/api/github/repos/acme/layered/env-schema?serverPath=backend")]
    [InlineData("/api/github/repos/acme/explodes/env-schema?serverPath=backend")]
    [InlineData("/api/github/repos/acme/vite/env-schema?serverPath=api")]
    public async Task NoPath_ListsTheRepository(string url)
    {
        await GetAsync(url);

        _gh.Verify(g => g.ListAllContentsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _gh.Verify(g => g.ListContentsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- evidence (plan item 1.38) -----------------------------------------------------------

    /// <summary>
    /// The settings panel's re-detect answers from the detected unit and has to say why — the file
    /// each value was read from — as the plan review does. Without it the panel could only state a
    /// folder, and a wrong guess looked exactly as authoritative as a right one.
    /// </summary>
    [Fact]
    public async Task ServerBuildProfile_ForADetectedUnit_SaysWhichFileEachValueWasReadFrom()
    {
        var root = await GetAsync("/api/github/repos/acme/layered/server-build-profile?path=backend");

        Assert.Equal("backend/src/Api", root.GetProperty("unitPath").GetString());
        var framework = root.GetProperty("evidence").GetProperty(PlanEvidenceFields.Framework);
        Assert.Contains("backend/src/Api/Api.csproj", framework.EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task BuildProfile_ForADetectedUnit_SaysWhichFileEachValueWasReadFrom()
    {
        var root = await GetAsync("/api/github/repos/acme/vite/build-profile?path=web");

        Assert.Equal("web", root.GetProperty("unitPath").GetString());
        var framework = root.GetProperty("evidence").GetProperty(PlanEvidenceFields.Framework);
        Assert.Contains("web/package.json", framework.EnumerateArray().Select(e => e.GetString()));
    }

    // ---- plumbing ----------------------------------------------------------------------------

    private static void AssertAllNull(JsonElement root, IEnumerable<string> keys)
    {
        foreach (var key in keys)
            Assert.True(root.GetProperty(key).ValueKind == JsonValueKind.Null, $"{key} should be null: {root.GetProperty(key)}");
    }

    private static void AssertNoDatabase(JsonElement root)
    {
        Assert.False(root.GetProperty("requiresPostgres").GetBoolean());
        Assert.False(root.GetProperty("requiresRedis").GetBoolean());
        Assert.Empty(root.GetProperty("connectionStringKeys").EnumerateArray());
        Assert.True(root.GetProperty("isInconclusive").GetBoolean());
    }

    private static void AssertNoEnv(JsonElement root)
    {
        Assert.Empty(root.GetProperty("vars").EnumerateArray());
        Assert.True(root.GetProperty("inconclusive").GetBoolean());
        Assert.Empty(root.GetProperty("searchedIn").EnumerateArray());
    }

    /// <summary>An answer with no unit read nothing; inventing evidence would be worse than none.</summary>
    private static void AssertNoEvidence(JsonElement root)
    {
        Assert.Equal(JsonValueKind.Null, root.GetProperty("evidence").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("unitPath").ValueKind);
    }

    private static void AssertDetection(JsonElement root, string source, string? unitPath)
    {
        var detection = root.GetProperty("detection");
        Assert.Equal(source, detection.GetProperty("source").GetString());
        if (unitPath is null)
        {
            Assert.Equal(JsonValueKind.Null, detection.GetProperty("unitPath").ValueKind);
            Assert.False(string.IsNullOrWhiteSpace(detection.GetProperty("reason").GetString()));
            // The exception's own text is for the server log, not the browser.
            Assert.DoesNotContain("fell over", detection.GetProperty("reason").GetString());
        }
        else
        {
            Assert.Equal(unitPath, detection.GetProperty("unitPath").GetString());
        }
    }

    private static IOrderedEnumerable<string> Keys(JsonElement root) =>
        root.EnumerateObject().Select(p => p.Name).Order();

    private async Task<JsonElement> GetAsync(string url)
    {
        var client = await SignedInClientAsync();
        var response = await client.GetAsync(url);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{url} → {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static Mock<IGitHubService> InMemoryGitHub()
    {
        var github = new Mock<IGitHubService>();
        github
            .Setup(g => g.GetFileContentAsync(Token, "acme", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string repo, string path, string? _, CancellationToken _) =>
                Repos.TryGetValue(repo, out var files) && files.TryGetValue(path.Trim('/'), out var content) ? content : null);
        github
            .Setup(g => g.ListAllContentsAsync(Token, "acme", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string repo, string? path, string? _, CancellationToken _) =>
                Children(repo, path, directoriesOnly: false));
        github
            .Setup(g => g.ListContentsAsync(Token, "acme", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string repo, string? path, string? _, CancellationToken _) =>
                Children(repo, path, directoriesOnly: true));
        return github;
    }

    private static IReadOnlyList<GitHubContentItem> Children(string repo, string? path, bool directoriesOnly)
    {
        if (!Repos.TryGetValue(repo, out var files))
            return [];
        var dir = RepositoryPath.Normalize(path) ?? "";
        var items = new Dictionary<string, GitHubContentItem>(StringComparer.Ordinal);
        foreach (var file in files.Keys)
        {
            var relative = RepositoryPath.RelativeTo(file, dir);
            if (string.IsNullOrEmpty(relative))
                continue;
            var slash = relative.IndexOf('/');
            var name = slash < 0 ? relative : relative[..slash];
            var full = RepositoryPath.Combine(dir, name)!;
            var type = slash < 0 ? "file" : "dir";
            if (directoriesOnly && type != "dir")
                continue;
            items.TryAdd(name, new GitHubContentItem(name, full, type));
        }

        return items.Values.ToList();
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

    /// <summary>The real pipeline over the in-memory repository's files.</summary>
    private sealed class FakeDetection : IDetectionService
    {
        private static readonly DetectionPipeline Pipeline = new();

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct)
        {
            Assert.Equal(Token, githubToken);
            if (repo.StartsWith("explodes", StringComparison.Ordinal))
                throw new InvalidOperationException("the snapshot service fell over");
            if (!Repos.TryGetValue(repo, out var files))
                return Task.FromResult(new ProjectDetection(null, null, $"Detection could not read {owner}/{repo} at {gitRef}."));

            var fixture = SnapshotFixture.Repo($"{owner}/{repo}");
            foreach (var (path, content) in files)
                fixture = fixture.File(path, content);
            var snapshot = fixture.Build();
            var result = Pipeline.Detect(snapshot, []);
            return Task.FromResult(new ProjectDetection(snapshot, result, null, result));
        }

        public Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException("The scan endpoints are asked before any project exists.");

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException("The scan endpoints are asked before any project exists.");
    }
}
