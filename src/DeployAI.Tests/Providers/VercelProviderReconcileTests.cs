using System.Net;
using DeployAI.Core.Providers;
using DeployAI.Providers;
using DeployAI.Providers.Vercel;
using Microsoft.Extensions.DependencyInjection;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// The Vercel live-state reader (plan item 3.20): what Vercel has now for a website, read on every
/// deploy, with "Vercel says it is gone" kept apart from "Vercel did not answer".
/// </summary>
/// <remarks>
/// The primary address is the one <see cref="VercelProvider.ResolvePublicWebsiteUrlAsync"/> already
/// picks for the split-origin wiring, so a reference resolved from live state names the same origin
/// the CORS and API-URL wiring has been writing; two answers to "what is this site's address" is the
/// drift this reader exists to remove.
/// </remarks>
public class VercelProviderReconcileTests
{
    private const string Api = "https://api.vercel.com/";
    private const string TeamId = "team_pM9mpoCoRkoBA5PX0PTuMVPH";

    private static readonly ProviderCredentials Credentials = new("vercel-token");

    private static VercelProvider CreateProvider(MockHttpMessageHandler handler)
    {
        var client = handler.ToHttpClient();
        client.BaseAddress = new Uri(Api);
        return new VercelProvider(client);
    }

    private static Task<ProviderLiveState> ReadAsync(
        MockHttpMessageHandler handler, IReadOnlyList<string> applicationIds, IReadOnlyList<string>? databaseIds = null) =>
        ((IProviderAppReconciler)CreateProvider(handler)).ReadLiveStateAsync(
            Credentials,
            new LiveStateRequest(
                applicationIds.Select(id => new LiveApplicationRequest(id)).ToList(),
                databaseIds ?? []),
            CancellationToken.None);

    private static (MockedRequest Project, MockedRequest Domains, MockedRequest Deployments) RespondWithShop(
        MockHttpMessageHandler handler, string projectId)
    {
        var project = handler.When(HttpMethod.Get, $"{Api}v9/projects/{projectId}")
            .Respond("application/json",
                $$"""{"id":"{{projectId}}","name":"shop","accountId":"{{TeamId}}","alias":[]}""");
        var domains = handler.When(HttpMethod.Get, $"{Api}v9/projects/{projectId}/domains?production=true&teamId={TeamId}")
            .Respond("application/json",
                """{"domains":[{"name":"shop.example.com"},{"name":"shop.vercel.app"}]}""");
        var deployments = handler.When(HttpMethod.Get, $"{Api}v6/deployments?projectId={projectId}&target=production&limit=1&teamId={TeamId}")
            .Respond("application/json",
                """{"deployments":[{"uid":"dpl_1","readyState":"READY","url":"shop-k3j2h1-acme-projects.vercel.app","alias":["shop.example.com"]}]}""");
        return (project, domains, deployments);
    }

    [Fact]
    public async Task ProjectWithCustomDomain_ListsEveryProductionOrigin_ResolverPrimaryFirst()
    {
        var handler = new MockHttpMessageHandler();
        RespondWithShop(handler, "prj_shop");

        var state = await ReadAsync(handler, ["prj_shop"]);

        var app = Assert.Single(state.Applications);
        Assert.Equal("prj_shop", app.Id);
        Assert.Equal(LiveReadState.Found, app.State);
        // The resolver's primary (the project's own vercel.app alias, which answers before a custom
        // domain's DNS does) leads; the custom domain is listed with it.
        Assert.Equal("https://shop.vercel.app", app.Domains[0]);
        Assert.Contains("https://shop.example.com", app.Domains);
        Assert.Equal(app.Domains.Count, app.Domains.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Null(app.PrivateHost);
        Assert.Null(app.Port);
        Assert.Null(app.ProjectUuid);
        Assert.Null(app.EnvironmentUuid);
        Assert.Null(app.ServerUuid);
        Assert.Null(app.DestinationUuid);
        Assert.Empty(state.Databases);
    }

    [Fact]
    public async Task ProjectWithCustomDomain_ScopesTheDomainWalkToTheProjectsTeam()
    {
        var handler = new MockHttpMessageHandler();
        var (project, domains, deployments) = RespondWithShop(handler, "prj_shop");
        handler.Fallback.Respond(req => throw new InvalidOperationException($"Unexpected request {req.RequestUri}"));

        var state = await ReadAsync(handler, ["prj_shop"]);

        // The project is read once, unscoped (the id is global); the domain and deployment reads
        // carry the project's team, as every other Vercel partial does.
        Assert.Equal(LiveReadState.Found, Assert.Single(state.Applications).State);
        Assert.Equal(1, handler.GetMatchCount(project));
        Assert.Equal(1, handler.GetMatchCount(domains));
        Assert.Equal(1, handler.GetMatchCount(deployments));
    }

    [Fact]
    public async Task ProjectVercelDoesNotHave_IsNotFound()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}v9/projects/prj_gone")
            .Respond(HttpStatusCode.NotFound, "application/json", """{"error":{"code":"not_found"}}""");

        var app = Assert.Single((await ReadAsync(handler, ["prj_gone"])).Applications);

        Assert.Equal(LiveReadState.NotFound, app.State);
        Assert.Empty(app.Domains);
    }

    [Fact]
    public async Task RefusedToken_IsCouldNotRead_WithAPlainReason_NotTheBody()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}v9/projects/prj_shop")
            .Respond(HttpStatusCode.Forbidden, "application/json",
                """{"error":{"code":"forbidden","message":"secret-ish detail"}}""");

        var app = Assert.Single((await ReadAsync(handler, ["prj_shop"])).Applications);

        Assert.Equal(LiveReadState.CouldNotRead, app.State);
        Assert.Contains("Vercel refused the token", app.Reason);
        Assert.DoesNotContain("secret-ish", app.Reason);
        Assert.Empty(app.Domains);
    }

    [Fact]
    public async Task OneProjectFailing_DoesNotFailTheOther()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}v9/projects/prj_broken")
            .Respond(HttpStatusCode.InternalServerError, "application/json", "{}");
        RespondWithShop(handler, "prj_shop");

        var state = await ReadAsync(handler, ["prj_broken", "prj_shop"]);

        Assert.Equal(["prj_broken", "prj_shop"], state.Applications.Select(a => a.Id));
        Assert.Equal(LiveReadState.CouldNotRead, state.Applications[0].State);
        Assert.Contains("500", state.Applications[0].Reason);
        Assert.Equal(LiveReadState.Found, state.Applications[1].State);
        Assert.NotEmpty(state.Applications[1].Domains);
    }

    [Fact]
    public async Task ProjectBodyThatDoesNotParse_IsCouldNotRead_NotNotFound()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}v9/projects/prj_shop").Respond("application/json", "<html>");

        var app = Assert.Single((await ReadAsync(handler, ["prj_shop"])).Applications);

        Assert.Equal(LiveReadState.CouldNotRead, app.State);
        Assert.False(string.IsNullOrWhiteSpace(app.Reason));
    }

    [Fact]
    public async Task ProjectWithNoProductionAddressYet_IsFound_WithEmptyDomainsAndAReason()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}v9/projects/prj_new")
            .Respond("application/json", """{"id":"prj_new","name":"fresh","alias":[]}""");
        handler.When(HttpMethod.Get, $"{Api}v9/projects/prj_new/domains*")
            .Respond("application/json", """{"domains":[]}""");
        handler.When(HttpMethod.Get, $"{Api}v6/deployments*")
            .Respond("application/json", """{"deployments":[]}""");

        var app = Assert.Single((await ReadAsync(handler, ["prj_new"])).Applications);

        // Not the resolver's "fresh.vercel.app" guess: a guessed address is not something Vercel reported.
        Assert.Equal(LiveReadState.Found, app.State);
        Assert.Empty(app.Domains);
        Assert.Equal("Vercel did not report a production address yet", app.Reason);
    }

    [Fact]
    public async Task ProjectWhoseDomainWalkThrows_IsCouldNotRead_NotFoundWithNoAddress()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}v9/projects/prj_shop")
            .Respond("application/json", """{"id":"prj_shop","name":"shop","alias":[]}""");
        handler.When(HttpMethod.Get, $"{Api}v9/projects/prj_shop/domains*")
            .Throw(new HttpRequestException("connection reset"));
        handler.When(HttpMethod.Get, $"{Api}v6/deployments*")
            .Respond("application/json", """{"deployments":[]}""");

        var app = Assert.Single((await ReadAsync(handler, ["prj_shop"])).Applications);

        // Found with no domains reads as "this project has no address"; a walk that never finished
        // is "could not look", and a consumer that checks only State must be able to tell the two apart.
        Assert.Equal(LiveReadState.CouldNotRead, app.State);
        Assert.Empty(app.Domains);
        Assert.Contains("could not read its production addresses", app.Reason);
    }

    [Fact]
    public async Task DatabaseId_IsCouldNotRead_BecauseVercelHostsNone()
    {
        var handler = new MockHttpMessageHandler();
        handler.Fallback.Respond(req => throw new InvalidOperationException($"Unexpected request {req.RequestUri}"));

        var state = await ReadAsync(handler, [], ["db_1"]);

        var db = Assert.Single(state.Databases);
        Assert.Equal("db_1", db.Id);
        Assert.Equal(LiveReadState.CouldNotRead, db.State);
        Assert.Equal("Vercel does not host databases; DeployAt cannot read this one from Vercel", db.Reason);
        Assert.Null(db.InternalUrl);
        Assert.Null(db.Engine);
    }

    [Fact]
    public void RegisteredVercelProvider_ReadsLiveState()
    {
        var services = new ServiceCollection().AddDeploymentProviders().BuildServiceProvider();
        var providers = services.GetRequiredService<IProviderFactory>();

        Assert.NotNull(providers.GetProvider("vercel") as IProviderAppReconciler);
    }
}
