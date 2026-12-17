using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Data.Entities;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// Plan item 3.46: what each deploy target watches, so a push rebuilds only the services whose build can
/// see what changed, and "could not tell" is never turned into a skip.
/// </summary>
public class WatchPathsTests
{
    private static Service NewService(string name, string? unitPath, string kind = "web", IReadOnlyList<EnvBinding>? env = null) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Kind = kind,
        UnitPath = unitPath,
        EnvBindingsJson = StoredBindings.Serialize(env ?? [])
    };

    private static DeployTargetConfig Config(string role, string? buildContext = null, string? dockerfile = null, string? compose = null) => new()
    {
        Role = role,
        BuildContextDirectory = buildContext,
        DockerfilePath = dockerfile,
        ComposeFileLocation = compose
    };

    [Fact]
    public void AChangeUnderApi_AffectsTheApiOnly()
    {
        var api = WatchPaths.For(Config("server"), NewService("api", "api"));
        var web = WatchPaths.For(Config("website"), NewService("web", "client"));
        string[] changed = ["api/src/Program.cs"];

        Assert.True(WatchPaths.Affected(api, changed).Affected);
        var webDecision = WatchPaths.Affected(web, changed);
        Assert.False(webDecision.Affected);
        Assert.Equal("nothing under client/ changed", webDecision.Reason);
    }

    [Fact]
    public void AFolderThatOnlySharesAPrefix_IsNotUnderIt()
    {
        var api = WatchPaths.For(Config("server"), NewService("api", "api"));

        Assert.False(WatchPaths.Affected(api, ["api-docs/readme.md"]).Affected);
    }

    [Theory]
    [InlineData("package-lock.json")]
    [InlineData("pnpm-lock.yaml")]
    [InlineData("Directory.Build.props")]
    [InlineData("App.sln")]
    [InlineData("docker-compose.prod.yml")]
    public void ASharedRootFile_AffectsEveryService(string path)
    {
        var api = WatchPaths.For(Config("server"), NewService("api", "api"));
        var web = WatchPaths.For(Config("website"), NewService("web", "client"));

        Assert.True(WatchPaths.Affected(api, [path]).Affected);
        Assert.True(WatchPaths.Affected(web, [path]).Affected);
    }

    [Fact]
    public void ARootFileThatIsNotShared_AffectsNoService()
    {
        var api = WatchPaths.For(Config("server"), NewService("api", "api"));

        Assert.False(WatchPaths.Affected(api, ["README.md", "docs/setup.md"]).Affected);
    }

    [Fact]
    public void TheBuildContext_WinsOverTheUnit_AndTheDockerfileOutsideItIsWatched()
    {
        var api = WatchPaths.For(Config("server", buildContext: "src", dockerfile: "docker/api.Dockerfile"), NewService("api", "src/Api"));

        Assert.True(WatchPaths.Affected(api, ["src/Shared/Money.cs"]).Affected);
        Assert.True(WatchPaths.Affected(api, ["docker/api.Dockerfile"]).Affected);
        Assert.False(WatchPaths.Affected(api, ["client/app.ts"]).Affected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData(".")]
    public void ARootBuildContext_WatchesEverything(string context)
    {
        var set = WatchPaths.For(Config("server", buildContext: context), NewService("api", "api"));

        Assert.True(set.Everything);
        Assert.True(WatchPaths.Affected(set, ["docs/readme.md"]).Affected);
    }

    /// <summary>With no decided build context the provider builds from the root directory, so that is what is read.</summary>
    [Fact]
    public void WithNoBuildContext_TheRootDirectoryIsWatched_AndARootOneMeansEverything()
    {
        var atRoot = Config("server");
        atRoot.RootDirectory = "/";
        var inApi = Config("server");
        inApi.RootDirectory = "/api";

        Assert.True(WatchPaths.For(atRoot, NewService("api", "api")).Everything);
        var set = WatchPaths.For(inApi, NewService("api", "api"));
        Assert.False(set.Everything);
        Assert.False(WatchPaths.Affected(set, ["client/app.ts"]).Affected);
    }

    [Fact]
    public void ARootUnit_WatchesEverything()
    {
        Assert.True(WatchPaths.For(Config("server"), NewService("api", "")).Everything);
    }

    [Fact]
    public void AnUnknownUnit_WatchesEverything()
    {
        Assert.True(WatchPaths.For(Config("server"), NewService("api", null)).Everything);
        Assert.True(WatchPaths.For(Config("server"), null).Everything);
    }

    [Fact]
    public void AComposeTarget_WatchesEverything()
    {
        Assert.True(WatchPaths.For(Config("server", compose: "docker-compose.yml"), NewService("app", "api")).Everything);
    }

    [Fact]
    public void ADependencyNeverDeployed_IsPulledIn_Transitively()
    {
        var db = NewService("cache", "cache", "private");
        var api = NewService("api", "api", env: [Ref("CACHE_URL", "${{cache.PRIVATE_URL}}")]);
        var web = NewService("web", "client", env: [Ref("API_URL", "${{api.PUBLIC_URL}}")]);
        var (targets, ids) = TargetsFor(web, api, db);

        var deployed = new HashSet<Guid> { ids[web], ids[api] };
        var result = WatchPaths.WithDependencies([ids[web]], targets, [web, api, db], deployed);
        Assert.Equal(new[] { ids[web] }.ToHashSet(), result.ToHashSet());

        var onlyWebDeployed = new HashSet<Guid> { ids[web] };
        result = WatchPaths.WithDependencies([ids[web]], targets, [web, api, db], onlyWebDeployed);
        Assert.Equal(new[] { ids[web], ids[api], ids[db] }.ToHashSet(), result.ToHashSet());
    }

    [Fact]
    public void AWebsiteReadingTheApisPublicUrl_IsNotRedeployed_ByAnApiChange()
    {
        var api = NewService("api", "api");
        var web = NewService("web", "client", env: [Ref("API_URL", "${{api.PUBLIC_URL}}")]);
        var (targets, ids) = TargetsFor(web, api);

        var result = WatchPaths.WithDependencies([ids[api]], targets, [web, api], new HashSet<Guid> { ids[web], ids[api] });

        Assert.Equal([ids[api]], result);
    }

    private static EnvBinding Ref(string key, string value) =>
        new(key, ValueSource.Reference, value, false, false, "test");

    private static (IReadOnlyList<DeployTarget> Targets, Dictionary<Service, Guid> Ids) TargetsFor(params Service[] services)
    {
        var ids = new Dictionary<Service, Guid>();
        var targets = new List<DeployTarget>();
        foreach (var service in services)
        {
            var target = new DeployTarget { Id = Guid.NewGuid(), ServiceId = service.Id, ProviderName = "coolify", ConfigJson = """{"role":"server"}""" };
            ids[service] = target.Id;
            targets.Add(target);
        }

        return (targets, ids);
    }
}
