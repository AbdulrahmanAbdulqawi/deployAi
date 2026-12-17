using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Tests.Graph;

/// <summary>
/// Real-time endpoints behind the single-origin proxy.
///
/// The generated nginx routed <c>/api</c> and nothing else. An app that maps a SignalR hub
/// elsewhere — DeployAt itself streams deploy logs from <c>/hubs/deployments</c> — had every hub
/// request fall through to the SPA's <c>index.html</c>: the page loaded, the API answered, and live
/// updates never connected, with no error anywhere because a 200 with HTML is a successful response.
///
/// The paths come from the app's own <c>MapHub</c> calls, not from a convention guessed at.
/// </summary>
public class RealtimeRouteTests
{
    private const string AngularPackageJson = """
        { "dependencies": { "@angular/core": "19.0.0" }, "scripts": { "build": "ng build" } }
        """;

    private static DeploymentGraph Build(params string[] hubPaths)
    {
        var website = new DeploymentPlanPart("website", "coolify", RootDirectory: "client");
        var server = new DeploymentPlanPart("server", "coolify", RootDirectory: "server");
        var signals = new Dictionary<string, RepositorySignals>(StringComparer.OrdinalIgnoreCase)
        {
            ["client"] = new("client", PackageJson: AngularPackageJson),
            ["server"] = new("server",
                CsprojContent: "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
                CsprojFileName: "Api.csproj")
        };

        return SingleOriginGraphBuilder.Build(
            website, server, signals, [new AngularAdapter(), new DotnetAdapter()], hubPaths);
    }

    private static string Nginx(DeploymentGraph graph) =>
        new ComposeGenerator().Generate(graph).Find("client/nginx.conf")!.Content.Replace("\r\n", "\n");

    [Fact]
    public void AHubOutsideApi_GetsItsOwnRoute_WithWebSocketUpgrade()
    {
        var nginx = Nginx(Build("/hubs/deployments"));

        var block = nginx[nginx.IndexOf("location /hubs/deployments ", StringComparison.Ordinal)..];
        Assert.Contains("proxy_pass http://api:8080;", block[..block.IndexOf('}')]);
        Assert.Contains("Upgrade $http_upgrade", block[..block.IndexOf('}')]);
    }

    /// <summary>
    /// SignalR connects its WebSocket to <c>/hubs/deployments?id=…</c> — no trailing slash — and
    /// negotiates at <c>/hubs/deployments/negotiate</c>. A <c>location /hubs/deployments/</c>
    /// block matches only the second, so the upgrade would still fall through to the SPA.
    /// </summary>
    [Fact]
    public void TheHubRoute_MatchesWithoutATrailingSlash()
    {
        var nginx = Nginx(Build("/hubs/deployments"));

        Assert.Contains("location /hubs/deployments {", nginx);
        Assert.DoesNotContain("location /hubs/deployments/ {", nginx);
    }

    /// <summary>A hub already under /api is served by the /api route; that route just needs the upgrade.</summary>
    [Fact]
    public void AHubUnderApi_TurnsOnWebSocketsForTheApiRoute_InsteadOfAddingOne()
    {
        var graph = Build("/api/hubs/chat");

        var routes = graph.EdgesOf<ProxyRouteEdge>().ToList();
        var api = Assert.Single(routes);
        Assert.True(api.WebSockets);
    }

    /// <summary>
    /// No hubs, no change: an app without real-time endpoints renders exactly what it rendered
    /// before, so no deployed app gets a commit out of this.
    /// </summary>
    [Fact]
    public void AnAppWithNoHubs_RendersTheSameProxyAsBefore()
    {
        var graph = Build();

        var route = Assert.Single(graph.EdgesOf<ProxyRouteEdge>());
        Assert.False(route.WebSockets);
        Assert.Contains("location /api/ {", Nginx(graph));
    }

    [Theory]
    [InlineData("app.MapHub<DeploymentHub>(\"/hubs/deployments\");", "/hubs/deployments")]
    [InlineData("app.MapHub<ChatHub>( \"/chat\" , options => { });", "/chat")]
    [InlineData("endpoints.MapHub<Notify>(\"hubs/notify\");", "/hubs/notify")]
    public void HubPaths_AreReadFromTheAppsOwnMapHubCalls(string programCs, string expected)
    {
        Assert.Equal([expected], RealtimeEndpoints.Read(programCs));
    }

    [Fact]
    public void HubPaths_AreEmpty_ForAProgramWithNoHubs()
    {
        Assert.Empty(RealtimeEndpoints.Read("app.MapControllers(); app.Run();"));
        Assert.Empty(RealtimeEndpoints.Read(null));
    }
}
