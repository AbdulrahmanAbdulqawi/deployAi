using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DeployAI.Api.Services;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using RichardSzalay.MockHttp;
using static DeployAI.Tests.Detection.DotnetWorkspaceMapperTests;

namespace DeployAI.Tests.Integration;

/// <summary>
/// The three deploy-time file readers moved onto <c>IBoundUnitLayoutSource</c> (plan item 1.25), as the
/// application wires them: the real container, the real detection pipeline and the real GitHub
/// readers, with only GitHub's HTTP and the provider's env listing faked.
/// </summary>
/// <remarks>
/// The repository is the shape the resolver's one-level descent could not see: an API at
/// <c>backend/src/Api</c> configured as <c>backend</c>. Against it the configuration check found no
/// appsettings.json and said it could not check — about an app that declares a signing key the target
/// does not have, which is the crash-loop the check exists to name before the deploy.
/// </remarks>
public class BoundUnitConsumersWiringTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private const string Token = "gh-token";
    private const string GraphQlUrl = "https://api.github.com/graphql";

    private static readonly Dictionary<string, string> Files = new()
    {
        ["backend/src/Api/Api.csproj"] = Web(@"..\Shared\Shared.csproj"),
        ["backend/src/Api/appsettings.json"] = """{ "Jwt": { "SigningKey": "" }, "Storage": { "Bucket": "media" } }""",
        ["backend/src/Shared/Shared.csproj"] = Lib(),
    };

    private static readonly string[] Directories = ["backend", "backend/src", "backend/src/Api", "backend/src/Shared"];

    private readonly DeployAIWebApplicationFactory _factory;

    public BoundUnitConsumersWiringTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void TheThreeReaders_ResolveFromTheContainer()
    {
        using var scope = _factory.Services.CreateScope();

        Assert.IsType<RequiredConfigurationCheck>(scope.ServiceProvider.GetRequiredService<IRequiredConfigurationCheck>());
        Assert.IsType<ObjectStorageAutoProvisioner>(scope.ServiceProvider.GetRequiredService<IObjectStorageAutoProvisioner>());
        Assert.IsType<RailwayDatabaseProvisioningService>(scope.ServiceProvider.GetRequiredService<IRailwayDatabaseProvisioningService>());
    }

    [Fact]
    public async Task RequiredConfigurationCheck_ReadsTheAppsettingsOfAnApiTwoLevelsDown_AtThePinnedSha()
    {
        var repo = "repo-" + Guid.NewGuid().ToString("N")[..12];
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"https://api.github.com/repos/acme/{repo}/git/trees/{Sha}")
            .Respond("application/json", TreeJson());
        handler.When(HttpMethod.Post, GraphQlUrl).Respond(Answer);
        var contentRefs = new List<string>();
        handler.When(HttpMethod.Get, $"https://api.github.com/repos/acme/{repo}/contents*")
            .Respond(request => Contents(request, contentRefs));
        handler.Fallback.Respond(HttpStatusCode.NotFound);

        var management = new Mock<IProviderManagement>();
        management.Setup(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProviderEnvVar("1", "ASPNETCORE_ENVIRONMENT", "Production", ProviderEnvVarTypes.Plain, [], false)]);

        using var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IGitHubTreeReader>();
            services.AddSingleton<IGitHubTreeReader>(new GitHubTreeReader(handler.ToHttpClient()));
            services.RemoveAll<IGitHubService>();
            services.AddSingleton<IGitHubService>(new GitHubService(
                handler.ToHttpClient(),
                Microsoft.Extensions.Options.Options.Create(new GitHubOptions()),
                Microsoft.Extensions.Options.Options.Create(new AppOptions())));

            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns(Token);
            services.RemoveAll<IEncryptionService>();
            services.AddSingleton(encryption.Object);

            var factory = new Mock<IProviderManagementFactory>();
            factory.Setup(f => f.GetManagement(It.IsAny<string>())).Returns(management.Object);
            services.RemoveAll<IProviderManagementFactory>();
            services.AddSingleton(factory.Object);

            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("provider-token");
            services.RemoveAll<IProviderCredentialTokenService>();
            services.AddSingleton(tokens.Object);
        }));

        var user = new User { Id = Guid.NewGuid(), GitHubId = 7, GitHubLogin = "tester", GitHubTokenEncrypted = [1, 2, 3], CreatedAt = DateTimeOffset.UtcNow };
        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            User = user,
            Name = "Shop",
            GitHubRepoFullName = $"acme/{repo}",
            DefaultBranch = "main",
        };
        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            ProviderName = "coolify",
            ProviderProjectId = "api-uuid",
            ConfigJson = """{"role":"server","rootDirectory":"backend"}""",
        };
        project.DeployTargets.Add(target);

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var check = scope.ServiceProvider.GetRequiredService<IRequiredConfigurationCheck>();
        var result = await check.CheckAsync(project, target, Sha, CancellationToken.None);

        Assert.False(result.Inconclusive, result.Message);
        Assert.Equal(["Jwt__SigningKey"], result.Missing);
        Assert.NotEmpty(contentRefs);
        Assert.All(contentRefs, r => Assert.Equal(Sha, r));
    }

    private static string TreeJson()
    {
        var entries = new JsonArray();
        foreach (var dir in Directories)
            entries.Add(new JsonObject { ["path"] = dir, ["mode"] = "040000", ["type"] = "tree", ["sha"] = "t-" + dir.Length });
        foreach (var (path, content) in Files)
            entries.Add(new JsonObject
            {
                ["path"] = path, ["mode"] = "100644", ["type"] = "blob", ["sha"] = "b-" + path.Length, ["size"] = content.Length,
            });
        return new JsonObject { ["sha"] = Sha, ["tree"] = entries, ["truncated"] = false }.ToJsonString();
    }

    /// <summary>GitHub's GraphQL batch read, answered from <see cref="Files"/>.</summary>
    private static async Task<HttpResponseMessage> Answer(HttpRequestMessage request)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();
        var repository = new JsonObject();
        foreach (var (key, value) in body["variables"]!.AsObject())
        {
            if (!key.StartsWith('e'))
                continue;

            var expression = value!.GetValue<string>();
            var path = expression[(expression.IndexOf(':') + 1)..];
            repository["f" + key[1..]] = Files.TryGetValue(path, out var text)
                ? new JsonObject { ["text"] = text, ["byteSize"] = text.Length, ["isBinary"] = false, ["isTruncated"] = false }
                : null;
        }

        var payload = new JsonObject { ["data"] = new JsonObject { ["repository"] = repository } };
        return Json(payload.ToJsonString());
    }

    /// <summary>
    /// The REST contents API the repository reader uses: a file, a directory listing, or 404. Only the
    /// pinned SHA is served — a read at a branch head finds nothing.
    /// </summary>
    private static HttpResponseMessage Contents(HttpRequestMessage request, List<string> refs)
    {
        var uri = request.RequestUri!;
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var gitRef = query["ref"] ?? string.Empty;
        refs.Add(gitRef);
        if (gitRef != Sha)
            return new HttpResponseMessage(HttpStatusCode.NotFound);

        var marker = "/contents";
        var raw = uri.AbsolutePath[(uri.AbsolutePath.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];
        var path = Uri.UnescapeDataString(raw).Trim('/');

        if (Files.TryGetValue(path, out var text))
        {
            return Json(new JsonObject
            {
                ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
                ["encoding"] = "base64",
                ["sha"] = "b-" + path.Length,
            }.ToJsonString());
        }

        if (path.Length == 0 || Directories.Contains(path))
        {
            var prefix = path.Length == 0 ? string.Empty : path + "/";
            var children = Directories.Select(d => (Path: d, Type: "dir"))
                .Concat(Files.Keys.Select(f => (Path: f, Type: "file")))
                .Where(c => c.Path.StartsWith(prefix, StringComparison.Ordinal) && !c.Path[prefix.Length..].Contains('/'))
                .Select(c => new JsonObject { ["name"] = c.Path[prefix.Length..], ["path"] = c.Path, ["type"] = c.Type });
            return Json(new JsonArray([.. children]).ToJsonString());
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };
}
