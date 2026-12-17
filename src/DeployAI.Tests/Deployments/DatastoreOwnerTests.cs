using DeployAI.Core.Deployments;
using Xunit;

namespace DeployAI.Tests.Deployments;

/// <summary>
/// A Next.js app with its own API routes and Prisma (2026-12-15) was planned as a website, and every
/// datastore path asked only for "the server": no Postgres, no Redis, no bucket, and an app that would stop
/// for a DATABASE_URL nobody could create. One rule now answers which deployable owns an app's data.
/// </summary>
public class DatastoreOwnerTests
{
    private static DeployTargetConfig Config(string json) => DeployTargetConfig.Parse(json);

    private static readonly DeployTargetConfig NextSite = Config("""{"role":"website","framework":"next"}""");
    private static readonly DeployTargetConfig ViteSite = Config("""{"role":"website","framework":"vite"}""");
    private static readonly DeployTargetConfig Api = Config("""{"role":"server","framework":"node"}""");
    private static readonly DeployTargetConfig Compose =
        Config("""{"role":"website","framework":"angular","composeFileLocation":"docker-compose.yml"}""");
    private static readonly DeployTargetConfig Postgres = Config("""{"role":"database","databaseEngine":"postgres"}""");

    private static DeployTargetConfig? Owner(params DeployTargetConfig[] configs) => DatastoreOwner.Pick(configs, c => c);

    [Fact]
    public void AServerRenderedSiteAlone_OwnsTheData() =>
        Assert.Same(NextSite, Owner(Postgres, NextSite));

    [Fact]
    public void AServer_OwnsTheData_OverAServerRenderedSiteBesideIt() =>
        Assert.Same(Api, Owner(NextSite, Api));

    [Fact]
    public void AComposeApp_OwnsTheData() =>
        Assert.Same(Compose, Owner(Compose));

    [Fact]
    public void AStaticSiteAlone_OwnsNothing() =>
        Assert.Null(Owner(ViteSite, Postgres));

    [Fact]
    public void AnAstroSite_OwnsTheData_OnlyWhenItStartsAServer()
    {
        Assert.Null(Owner(Config("""{"role":"website","framework":"astro"}""")));
        Assert.NotNull(Owner(Config("""{"role":"website","framework":"astro","startCommand":"node ./dist/server/entry.mjs"}""")));
    }
}
