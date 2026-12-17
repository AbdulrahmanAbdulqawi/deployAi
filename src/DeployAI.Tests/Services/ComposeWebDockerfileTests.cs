using DeployAI.Api.Services;
using DeployAI.Api.Services.DeploymentTemplates;
using DeployAI.Core.Deployments;

namespace DeployAI.Tests.Services;

/// <summary>
/// Applyat's live run (2026-12-10), deploy 077ba0de: the compose web Dockerfile DeployAt wrote ran a bare
/// <c>npm ci</c> on node:22's npm 10, against a lockfile npm 11.8.0 wrote (package.json pins it with
/// <c>packageManager</c>), and npm ci refused it as out of sync. The standalone website generator had
/// handled both halves of this since earlier that day; the compose template never got the same handling.
/// </summary>
public class ComposeWebDockerfileTests
{
    // Applyat's web/Dockerfile exactly as setup PR #3 wrote it.
    private const string ApplyatWebDockerfile = """
        # Built with ./web as the context, so every COPY below is relative to that
        # directory — not to the repository root.
        FROM node:22-alpine AS build
        WORKDIR /src
        COPY package*.json ./
        RUN npm ci
        COPY . .
        RUN npm run build

        FROM nginx:alpine
        COPY nginx.conf /etc/nginx/conf.d/default.conf
        COPY --from=build /src/dist/web/browser /usr/share/nginx/html
        EXPOSE 80
        """;

    [Fact]
    public void A_file_the_template_wrote_gets_the_pinned_npm_and_the_fallback_and_nothing_else()
    {
        var refreshed = ComposeWebDockerfile.Refresh(ApplyatWebDockerfile);

        Assert.NotNull(refreshed);
        Assert.Equal(
            ApplyatWebDockerfile.Replace("RUN npm ci\n", ComposeWebDockerfile.InstallBlock.Replace("\r\n", "\n"), StringComparison.Ordinal),
            refreshed);
        Assert.Contains("RUN npm ci || npm install", refreshed);
        Assert.Contains("packageManager", refreshed);
        Assert.Null(ComposeWebDockerfile.Refresh(refreshed));
    }

    [Fact]
    public void A_users_own_Dockerfile_is_never_touched()
    {
        Assert.Null(ComposeWebDockerfile.Refresh("FROM node:22\nCOPY package*.json ./\nRUN npm ci\nCOPY . .\n"));
        Assert.Null(ComposeWebDockerfile.Refresh(null));
    }

    [Fact]
    public void The_template_writes_the_same_install_block_so_a_new_file_needs_no_correction()
    {
        var catalog = new DeploymentTemplateCatalog();
        var definition = catalog.FindTemplateById("single-origin.compose.coolify.web-dockerfile");
        Assert.NotNull(definition);
        var rendered = DeploymentTemplateRenderer.Render(
            catalog.ReadTemplateContent(definition.ResourcePath),
            DeploymentTemplateRenderer.BuildVariables(
                new DeploymentPlanPart("website", "coolify", RootDirectory: "web", Framework: "angular"),
                new DeploymentPlanPart("server", "coolify", RootDirectory: "", Framework: "dotnet")));

        Assert.Contains(ComposeWebDockerfile.InstallBlock.Replace("\r\n", "\n"), rendered.Replace("\r\n", "\n"));
        Assert.Null(ComposeWebDockerfile.Refresh(rendered));
    }

    [Fact]
    public void Readiness_blocks_on_the_old_file_and_carries_its_correction()
    {
        var website = new DeploymentPlanPart("website", "coolify", RootDirectory: "web", Framework: "angular");
        var server = new DeploymentPlanPart("server", "coolify", RootDirectory: "", Framework: "dotnet");
        var files = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["web/Dockerfile"] = ApplyatWebDockerfile,
        };

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(website, server, files);

        var stale = Assert.Single(issues, issue => issue.Path == "web/Dockerfile" && issue.Replacement is not null);
        Assert.Equal(DeploymentFileSeverity.Blocking, stale.Severity);
        Assert.Equal(ComposeWebDockerfile.Refresh(ApplyatWebDockerfile), stale.Replacement);
    }
}
