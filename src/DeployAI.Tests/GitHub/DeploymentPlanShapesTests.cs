using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Tests.GitHub;

/// <summary>
/// The plan's shapes and wording, now that they live in <see cref="DeploymentPlanShapes"/> rather than on
/// the classifier. Deleting <c>RepositoryClassifierTests</c> (plan item 1.43) took the only direct test of
/// <c>BuildPlainSummary</c> with it, while production still writes every detected plan's summary through
/// it — and the same change taught it to call a Django, FastAPI or Flask server "a Python server".
/// </summary>
public class DeploymentPlanShapesTests
{
    private static readonly DatabaseRequirementProfile NoDatabase = new(false, false, []);
    private static readonly DatabaseRequirementProfile Postgres = new(true, false, ["DefaultConnection"]);

    [Fact]
    public void BuildPlainSummary_Monorepo_MentionsWebsiteServerAndDatabase()
    {
        var summary = DeploymentPlanShapes.BuildPlainSummary(
            "angular", "dotnet", null, Postgres, hasWebsite: true, hasServer: true, preferCoolify: false);

        Assert.Equal(
            "Looks like an app with an Angular website and a .NET API. We'll put your site on fast global hosting "
            + "and your server on a host that keeps it running. We also found it needs a database, so we'll set that up too.",
            summary);
    }

    [Fact]
    public void BuildPlainSummary_OnCoolify_SaysEverythingGoesToTheServer()
    {
        var summary = DeploymentPlanShapes.BuildPlainSummary(
            "vite", "node", null, NoDatabase, hasWebsite: true, hasServer: true, preferCoolify: true);

        Assert.Equal("Looks like an app with a Vite web app and a Node server. We'll deploy everything to your Coolify server.", summary);
    }

    [Theory]
    [InlineData("python")]
    [InlineData("django")]
    [InlineData("fastapi")]
    [InlineData("flask")]
    public void BuildPlainSummary_DescribesEveryPythonFramework_AsAPythonServer(string framework)
    {
        var summary = DeploymentPlanShapes.BuildPlainSummary(
            null, framework, null, NoDatabase, hasWebsite: false, hasServer: true, preferCoolify: true);

        Assert.Equal("Looks like a Python server. We'll run it on your Coolify server.", summary);
    }

    [Theory]
    [InlineData("go", "a Go server")]
    [InlineData("rust", "a Rust server")]
    [InlineData("docker", "a containerized service")]
    [InlineData(null, "a server")]
    public void BuildPlainSummary_DescribesOtherServers(string? framework, string described)
    {
        var summary = DeploymentPlanShapes.BuildPlainSummary(
            null, framework, null, NoDatabase, hasWebsite: false, hasServer: true, preferCoolify: true);

        Assert.Equal($"Looks like {described}. We'll run it on your Coolify server.", summary);
    }

    [Fact]
    public void ResolvePlanKind_AStaticSiteAndADotnetServer_OnCoolify_IsCompose()
    {
        DeploymentPlanPart[] parts =
        [
            new("website", ProviderNameValues.Coolify, Framework: "vite"),
            new("server", ProviderNameValues.Coolify, Framework: "dotnet"),
        ];

        Assert.Equal(DeploymentPlanKind.CoolifyCompose, DeploymentPlanShapes.ResolvePlanKind(parts, true, true, preferCoolify: true));
    }

    [Fact]
    public void ResolvePlanKind_ASiteAndAServerComposeDoesNotCover_OnCoolify_IsFullStack()
    {
        DeploymentPlanPart[] parts =
        [
            new("website", ProviderNameValues.Coolify, Framework: "vite"),
            new("server", ProviderNameValues.Coolify, Framework: "flask"),
        ];

        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, DeploymentPlanShapes.ResolvePlanKind(parts, true, true, preferCoolify: true));
    }

    [Fact]
    public void ResolvePlanKind_KeysOffTheResolvedProviders_NotThePreference()
    {
        DeploymentPlanPart[] coolifyServer =
        [
            new("website", ProviderNameValues.Vercel, Framework: "vite"),
            new("server", ProviderNameValues.Coolify, Framework: "docker"),
        ];
        DeploymentPlanPart[] legacy =
        [
            new("website", ProviderNameValues.Vercel, Framework: "vite"),
            new("server", ProviderNameValues.Railway, Framework: "node"),
        ];

        Assert.Equal(DeploymentPlanKind.CoolifySingle, DeploymentPlanShapes.ResolvePlanKind(coolifyServer, true, true, preferCoolify: false));
        Assert.Equal(DeploymentPlanKind.Default, DeploymentPlanShapes.ResolvePlanKind(legacy, true, true, preferCoolify: false));
    }

    [Theory]
    [InlineData(null, null, true, true)]
    [InlineData("node", null, false, false)]
    [InlineData("node", "api/Dockerfile", false, true)]
    [InlineData("docker", null, false, true)]
    [InlineData("DOCKER", null, false, true)]
    public void ShouldUseCoolifyForServer_ByDefault_OrWheneverItBuildsFromADockerfile(
        string? framework, string? dockerfilePath, bool preferCoolify, bool expected)
    {
        Assert.Equal(expected, DeploymentPlanShapes.ShouldUseCoolifyForServer(framework, dockerfilePath, preferCoolify));
    }
}
