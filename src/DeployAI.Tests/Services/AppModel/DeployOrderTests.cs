using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Data.Entities;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// Plan item 3.10: a run's targets deploy in the order the reference graph gives, not by role and
/// provider name. The old rank put every server before every website and broke ties by target id, so a
/// service that read another's address could deploy first and start with nothing to read.
/// </summary>
public class DeployOrderTests
{
    private static readonly Guid First = Id(1);
    private static readonly Guid Second = Id(2);
    private static readonly Guid Third = Id(3);

    [Fact]
    public void WithNoServicesOrBindings_TheServerDeploysBeforeTheWebsite()
    {
        var website = Target(First, "website", "coolify");
        var server = Target(Second, "server", "coolify");

        var result = DeployOrder.Order([website, server], [], [First, Second]);

        Assert.Equal([Second, First], result.DeployTargetIds);
        Assert.Empty(result.BrokenCycles);
    }

    [Fact]
    public void AWorkerThatReadsTheApisPrivateUrl_DeploysAfterTheApi()
    {
        var worker = Service("worker", ServiceKindValues.Worker, Bindings(("API_URL", "${{api.PRIVATE_URL}}")));
        var api = Service("api", ServiceKindValues.Private);
        var workerTarget = Target(First, "server", "coolify", worker);
        var apiTarget = Target(Second, "server", "coolify", api);

        var result = DeployOrder.Order([workerTarget, apiTarget], [worker, api], [First, Second]);

        Assert.Equal([Second, First], result.DeployTargetIds);
    }

    [Fact]
    public void AWebsiteThatReadsTheApisPublicUrl_DeploysAfterThePrivateApi_EvenWhenItsIdSortsFirst()
    {
        // No role on either target: the old rank tied them at "coolify, no role" and the id put the website first.
        var web = Service("web", ServiceKindValues.Static, Bindings(("NEXT_PUBLIC_API_URL", "${{api.PUBLIC_URL}}")));
        var api = Service("api", ServiceKindValues.Private);
        var webTarget = Target(First, null, "coolify", web);
        var apiTarget = Target(Second, null, "coolify", api);

        var result = DeployOrder.Order([webTarget, apiTarget], [web, api], [First, Second]);

        Assert.Equal([Second, First], result.DeployTargetIds);
    }

    [Fact]
    public void AReferenceOutranksTheKindRank()
    {
        // A private API ranks before a web service, but this one reads the web service's address.
        var api = Service("api", ServiceKindValues.Private, Bindings(("AUTH_URL", "${{auth.PUBLIC_URL}}")));
        var auth = Service("auth", ServiceKindValues.Web);
        var apiTarget = Target(First, "server", "coolify", api);
        var authTarget = Target(Second, "server", "coolify", auth);

        var result = DeployOrder.Order([apiTarget, authTarget], [api, auth], [First, Second]);

        Assert.Equal([Second, First], result.DeployTargetIds);
    }

    [Fact]
    public void ASplitOriginCycle_DeploysTheApiFirst_AndIsReportedOnce()
    {
        var web = Service("web", ServiceKindValues.Static, Bindings(("API_URL", "${{api.PUBLIC_URL}}")));
        var api = Service("api", ServiceKindValues.Web, Bindings(("Cors__Origins__0", "${{web.PUBLIC_ORIGINS}}")));
        var webTarget = Target(First, "website", "coolify", web);
        var apiTarget = Target(Second, "server", "coolify", api);

        var result = DeployOrder.Order([webTarget, apiTarget], [web, api], [First, Second]);

        Assert.Equal([Second, First], result.DeployTargetIds);
        var cycle = Assert.Single(result.BrokenCycles);
        Assert.Equal(["api", "web"], cycle);
    }

    [Fact]
    public void TheCycleLine_NamesBothMembersInDeployOrder()
    {
        Assert.Equal(
            "api and web read each other's addresses, so DeployAt deploys api first; " +
            "on a first deploy api picks up web's address from its next deploy.",
            DeployOrder.CycleLine(["api", "web"]));
    }

    [Fact]
    public void MalformedBindings_FallBackToTheKindRank_AndNeverThrow()
    {
        var web = Service("web", ServiceKindValues.Static, "{not json");
        var api = Service("api", ServiceKindValues.Private, "[{\"key\":");
        var webTarget = Target(First, "website", "coolify", web);
        var apiTarget = Target(Second, "server", "coolify", api);

        var result = DeployOrder.Order([webTarget, apiTarget], [web, api], [First, Second]);

        Assert.Equal([Second, First], result.DeployTargetIds);
        Assert.Empty(result.BrokenCycles);
    }

    [Fact]
    public void ATargetWithNoService_StillOrders()
    {
        var web = Service("web", ServiceKindValues.Static);
        var webTarget = Target(First, "website", "coolify", web);
        var serverTarget = Target(Second, "server", "coolify");

        var result = DeployOrder.Order([webTarget, serverTarget], [web], [First, Second]);

        Assert.Equal([Second, First], result.DeployTargetIds);
    }

    [Fact]
    public void AServerRenderedWebsite_StillDeploysAfterTheServer_WhenNeitherReadsTheOther()
    {
        // An SSR website's service is Web, the same kind as the server; "app" sorts before "server".
        var app = Service("app", ServiceKindValues.Web);
        var server = Service("server", ServiceKindValues.Web);
        var appTarget = Target(First, "website", "coolify", app);
        var serverTarget = Target(Second, "server", "coolify", server);

        var result = DeployOrder.Order([appTarget, serverTarget], [app, server], [First, Second]);

        Assert.Equal([Second, First], result.DeployTargetIds);
    }

    [Fact]
    public void RoleLessTargetsWithNoService_KeepTheOldProviderOrder()
    {
        var vercel = Target(First, null, "vercel");
        var coolify = Target(Second, null, "coolify");
        var railway = Target(Third, null, "railway");

        var result = DeployOrder.Order([vercel, coolify, railway], [], [First, Second, Third]);

        Assert.Equal([Third, Second, First], result.DeployTargetIds);
    }

    [Fact]
    public void TwoTargetsOfOneService_KeepTheirIdOrder()
    {
        var api = Service("api", ServiceKindValues.Web);
        var a = Target(Second, "server", "coolify", api);
        var b = Target(First, "server", "coolify", api);

        var result = DeployOrder.Order([a, b], [api], [Second, First]);

        Assert.Equal([First, Second], result.DeployTargetIds);
    }

    private static Guid Id(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    private static Service Service(string name, string kind, string envBindingsJson = "[]") => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Kind = kind,
        EnvBindingsJson = envBindingsJson
    };

    private static DeployTarget Target(Guid id, string? role, string provider, Service? service = null) => new()
    {
        Id = id,
        ProviderName = provider,
        ServiceId = service?.Id,
        ConfigJson = role is null ? "{}" : $$"""{"role":"{{role}}"}"""
    };

    private static string Bindings(params (string Key, string Value)[] references) =>
        System.Text.Json.JsonSerializer.Serialize(
            references.Select(r => new { key = r.Key, source = "reference", value = r.Value, buildTime = false, secret = false, why = "test" }));
}
