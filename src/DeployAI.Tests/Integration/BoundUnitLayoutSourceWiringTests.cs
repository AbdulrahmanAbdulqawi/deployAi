using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Security;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using RichardSzalay.MockHttp;
using static DeployAI.Tests.Detection.DotnetWorkspaceMapperTests;

namespace DeployAI.Tests.Integration;

/// <summary>
/// <see cref="IBoundUnitLayoutSource"/> as the application wires it (plan item 1.19): the real
/// container, the real <see cref="DetectionService"/>, snapshot cache and detection pipeline, with only
/// GitHub faked at the HTTP boundary.
/// </summary>
/// <remarks>
/// The repository is the shape the one-level resolver could not see: an API two levels below the
/// configured <c>backend</c>, referencing a sibling library, so its build context is
/// <c>backend/src</c>. Detection reads that at the pinned SHA; the layout carries it to the readers.
/// </remarks>
public class BoundUnitLayoutSourceWiringTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string Sha = "fedcba9876543210fedcba9876543210fedcba98";
    private const string Token = "gh-token";
    private const string GraphQlUrl = "https://api.github.com/graphql";

    private static readonly Dictionary<string, string> Files = new()
    {
        ["backend/src/Api/Api.csproj"] = Web(@"..\Shared\Shared.csproj"),
        ["backend/src/Shared/Shared.csproj"] = Lib(),
    };

    private readonly DeployAIWebApplicationFactory _factory;

    public BoundUnitLayoutSourceWiringTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void BoundUnitLayoutSource_ResolvesFromTheContainer()
    {
        using var scope = _factory.Services.CreateScope();

        Assert.IsType<BoundUnitLayoutSource>(scope.ServiceProvider.GetRequiredService<IBoundUnitLayoutSource>());
    }

    [Fact]
    public async Task ANestedApi_GetsItsDetectedDirectoryAndBuildContext_AtTheRequestedSha()
    {
        var repo = "repo-" + Guid.NewGuid().ToString("N")[..12];
        var handler = new MockHttpMessageHandler();
        var tree = handler.When(HttpMethod.Get, $"https://api.github.com/repos/acme/{repo}/git/trees/{Sha}")
            .Respond("application/json", TreeJson());
        var expressions = new List<string>();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond(request => Answer(request, expressions));
        handler.Fallback.Respond(HttpStatusCode.NotFound);

        using var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IGitHubTreeReader>();
            services.AddSingleton<IGitHubTreeReader>(new GitHubTreeReader(handler.ToHttpClient()));
            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns(Token);
            services.RemoveAll<IEncryptionService>();
            services.AddSingleton(encryption.Object);
        }));

        const string configJson = """{"role":"server","rootDirectory":"backend"}""";
        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Name = "Shop",
            GitHubRepoFullName = $"acme/{repo}",
            DefaultBranch = "main",
            User = new User { GitHubLogin = "tester", GitHubTokenEncrypted = [1, 2, 3] },
        };
        var target = new DeployTarget { Id = Guid.NewGuid(), ProjectId = project.Id, ProviderName = "coolify", ConfigJson = configJson };
        project.DeployTargets.Add(target);

        using var scope = app.Services.CreateScope();
        var source = scope.ServiceProvider.GetRequiredService<IBoundUnitLayoutSource>();
        var bound = await source.ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.True(bound.Source == BoundLayoutSource.Detection, bound.FallbackReason);
        Assert.Equal("backend/src/Api", bound.Layout.ProjectDirectory);
        Assert.Equal("backend/src", bound.Layout.BuildRoot);
        Assert.Equal("backend/src/Api/Api.csproj", bound.Layout.EntryProjectPath);
        Assert.Equal(["backend/src/Api", "backend/src", ""], bound.Layout.SearchPath);

        // Read at the pinned commit, never at a branch head; and nothing was written to the target.
        Assert.Equal(1, handler.GetMatchCount(tree));
        Assert.NotEmpty(expressions);
        Assert.All(expressions, e => Assert.StartsWith(Sha + ":", e));
        Assert.Equal(configJson, target.ConfigJson);
    }

    private static string TreeJson()
    {
        var entries = new JsonArray();
        foreach (var dir in new[] { "backend", "backend/src", "backend/src/Api", "backend/src/Shared" })
            entries.Add(new JsonObject { ["path"] = dir, ["mode"] = "040000", ["type"] = "tree", ["sha"] = "t-" + dir.Length });
        foreach (var (path, content) in Files)
            entries.Add(new JsonObject
            {
                ["path"] = path, ["mode"] = "100644", ["type"] = "blob", ["sha"] = "b-" + path.Length, ["size"] = content.Length,
            });
        return new JsonObject { ["sha"] = Sha, ["tree"] = entries, ["truncated"] = false }.ToJsonString();
    }

    /// <summary>GitHub's GraphQL batch read, answered from <see cref="Files"/>.</summary>
    private static async Task<HttpResponseMessage> Answer(HttpRequestMessage request, List<string> expressions)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();
        var repository = new JsonObject();
        foreach (var (key, value) in body["variables"]!.AsObject())
        {
            if (!key.StartsWith('e'))
                continue;

            var expression = value!.GetValue<string>();
            expressions.Add(expression);
            var path = expression[(expression.IndexOf(':') + 1)..];
            repository["f" + key[1..]] = Files.TryGetValue(path, out var text)
                ? new JsonObject { ["text"] = text, ["byteSize"] = text.Length, ["isBinary"] = false, ["isTruncated"] = false }
                : null;
        }

        var payload = new JsonObject { ["data"] = new JsonObject { ["repository"] = repository } };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
    }
}
