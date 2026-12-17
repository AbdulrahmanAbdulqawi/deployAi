using DeployAI.Api.Services;
using DeployAI.Api.Services.DeploymentTemplates;
using DeployAI.Core.Deployments;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services;

public class DeploymentFileGeneratorSelectorTests
{
    /// <summary>A Vercel site with a Railway server — split origin, so the AI/template choice applies.</summary>
    private static readonly DeploymentPlanPart[] SplitOriginParts =
    [
        new("website", "vercel", RootDirectory: "client", Framework: "angular"),
        new("server", "railway", RootDirectory: "server", Framework: "dotnet")
    ];

    /// <summary>Both halves on one Coolify server — one compose resource, one origin.</summary>
    private static readonly DeploymentPlanPart[] ComposeParts =
    [
        new("website", "coolify", RootDirectory: "client", Framework: "angular", ComposeFileLocation: "docker-compose.coolify.yml"),
        new("server", "coolify", RootDirectory: "server", Framework: "dotnet")
    ];

    /// <summary>
    /// Owner decision D-L (plan 4.26): who writes the deployment files is not a user decision.
    /// The Troubleshoot switch read off on every device that had never touched it, so with a key
    /// configured most setups still went to the templates because a checkbox said so. The selector
    /// takes no choice any more: whether a key is configured is the only thing that decides.
    /// </summary>
    [Fact]
    public async Task SelectAsync_UsesClaude_WhenAKeyIsConfigured()
    {
        var (selector, hybrid, _, _, _) = CreateSelector(apiKey: "sk-test");

        var selection = await selector.SelectAsync(SplitOriginParts, reportActivity: null);

        Assert.Same(hybrid, selection.Generator);
        Assert.Equal(DeploymentFileGeneratorSelector.AiMode, selection.Mode);
    }

    [Fact]
    public async Task SelectAsync_UsesTheTemplates_WhenNoKeyIsConfigured()
    {
        var (selector, _, template, _, _) = CreateSelector(apiKey: "");
        var messages = new List<string>();

        var selection = await selector.SelectAsync(
            SplitOriginParts,
            reportActivity: message =>
            {
                messages.Add(message);
                return Task.CompletedTask;
            });

        Assert.Same(template, selection.Generator);
        Assert.Equal(DeploymentFileGeneratorSelector.TemplateMode, selection.Mode);
        // No key is the policy, not a failure the user could act on: the line says who writes the
        // files, never that something is missing or switched off.
        Assert.DoesNotContain(messages, m => m.Contains("not configured", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(messages, m => m.Contains("template", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A compose deployment's files are topology — which services exist, what builds them, where
    /// the proxy sends traffic — and that is read off the repository, not written prose-first.
    /// Both of the other paths have cost this shape a file: the AI path dropped <c>nginx.conf</c>
    /// for its extension, and the template path can only produce the literal framework pair it has
    /// templates for.
    /// </summary>
    [Theory]
    [InlineData("sk-test")]
    [InlineData("")]
    public async Task SelectAsync_BuildsAComposePlanFromTheGraph_WhetherOrNotAKeyIsConfigured(string apiKey)
    {
        var (selector, _, _, graph, _) = CreateSelector(apiKey);

        var selection = await selector.SelectAsync(ComposeParts, reportActivity: null);

        Assert.Same(graph, selection.Generator);
        Assert.Equal(DeploymentFileGeneratorSelector.GraphMode, selection.Mode);
    }

    private static (
        DeploymentFileGeneratorSelector Selector,
        HybridDeploymentFileGenerator Hybrid,
        TemplateDeploymentFileGenerator Template,
        GraphComposeFileGenerator Graph,
        AnthropicMessageClient Anthropic) CreateSelector(string apiKey)
    {
        var options = Options.Create(new AnthropicOptions { ApiKey = apiKey });
        var anthropic = new AnthropicMessageClient(new HttpClient(), options);
        var gitHub = new Mock<IGitHubService>().Object;
        var catalog = new DeploymentTemplateCatalog();
        var resolver = new DeploymentTemplateResolver(catalog);
        var scaffolder = new DeploymentFileScaffolder(resolver);
        var fileFetcher = new DeploymentSetupFileFetcher(gitHub);
        var hybrid = new HybridDeploymentFileGenerator(
            anthropic,
            gitHub,
            scaffolder,
            fileFetcher,
            resolver);
        var template = new TemplateDeploymentFileGenerator(scaffolder, fileFetcher);
        var graph = new GraphComposeFileGenerator(
            new FrameworkAdapterFactory([new AngularAdapter(), new DotnetAdapter()]),
            template,
            new Mock<DeployAI.Api.Services.Detection.IDetectionService>().Object,
            gitHub,
            new EnvVarDetector(),
            new DatabaseRequirementDetector());
        var selector = new DeploymentFileGeneratorSelector(hybrid, template, graph, anthropic);
        return (selector, hybrid, template, graph, anthropic);
    }
}
