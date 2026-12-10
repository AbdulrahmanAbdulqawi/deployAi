using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Tests.Services;

public class SingleOriginComposeReadinessEvaluatorTests
{
    private static readonly DeploymentPlanPart Website =
        new("website", "coolify", "client", null, null, null, null, null, "angular", null, null);

    private static readonly DeploymentPlanPart Server =
        new("server", "coolify", "src/api", "src/api", null, null, null, null, "dotnet", null, null);

    /// <summary>
    /// Mirqab's actual shape: a root-context multi-stage Dockerfile whose build root and whose
    /// application source are two different directories. Every other fixture in this file keeps
    /// them equal, which is exactly why the Dockerfile-path bug this guards against went unnoticed
    /// the first time — RootDirectory and ServiceDirectory agreeing is the case that hides it.
    /// </summary>
    private static readonly DeploymentPlanPart RootBuildServer =
        new("server", "coolify", "", "src/Mirqab.Api", null, null, null, null, "docker", "Dockerfile", null);

    [Fact]
    public void Evaluate_RootContextDockerfile_LooksForItAtTheBuildRootNotTheSourceDirectory()
    {
        // The regression this guards: making ServiceDirectory correctly answer "where is the
        // source" (src/Mirqab.Api) meant a lookup that used to coincidentally agree with
        // RootDirectory started asking for src/Mirqab.Api/Dockerfile — which does not exist, because
        // compose's `build: ./` context is the repository root and that is where the Dockerfile
        // Coolify actually uses has always lived.
        var files = BuildCompleteFiles();
        files.Remove("src/api/Dockerfile");
        files["Dockerfile"] = files["client/Dockerfile"]; // any non-empty content; only presence matters here
        files.Remove("src/api/Controllers/HealthController.cs");
        files["src/Mirqab.Api/Controllers/HealthController.cs"] =
            "[Route(\"api/health\")] public class HealthController { }";

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, RootBuildServer, files);

        Assert.DoesNotContain(issues, issue => issue.Path == "Dockerfile" && issue.Severity == DeploymentFileSeverity.Blocking);
        Assert.DoesNotContain(issues, issue => issue.Path == "src/Mirqab.Api/Dockerfile");
    }

    [Fact]
    public void Evaluate_RootContextDockerfile_StillLooksForSourceFilesUnderTheServiceDirectory()
    {
        var files = BuildCompleteFiles();
        files.Remove("src/api/Dockerfile");
        files["Dockerfile"] = files["client/Dockerfile"];
        files.Remove("src/api/Controllers/HealthController.cs");
        // Deliberately not added: Controllers/HealthController.cs must be missing at the *source*
        // directory, src/Mirqab.Api, or this assertion cannot tell the fix from a lookup that
        // stopped checking anywhere at all.

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, RootBuildServer, files);

        Assert.Contains(issues, issue => issue.Path == "src/Mirqab.Api/Controllers/HealthController.cs");
    }

    [Fact]
    public void Evaluate_CompleteRepo_IsReady()
    {
        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, BuildCompleteFiles());

        Assert.True(SingleOriginComposeReadinessEvaluator.IsReady(issues));
        Assert.DoesNotContain(issues, issue => issue.Severity == DeploymentFileSeverity.Blocking);
    }

    // The whole point of the separate evaluator: these files are correct to be absent, and the
    // split-origin rules would have blocked publishing over them.
    [Fact]
    public void Evaluate_DoesNotRequireSplitOriginScaffolding()
    {
        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, BuildCompleteFiles());

        Assert.DoesNotContain(issues, issue =>
            issue.Path.Contains("write-api-env", StringComparison.OrdinalIgnoreCase) ||
            issue.Path.Contains("api-base.interceptor", StringComparison.OrdinalIgnoreCase) ||
            issue.Path.Equals("railway.toml", StringComparison.OrdinalIgnoreCase) ||
            issue.Path.EndsWith("vercel.json", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Evaluate_MissingComposeFile_Blocks()
    {
        var files = BuildCompleteFiles();
        files.Remove("docker-compose.coolify.yml");

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.Contains(issues, issue =>
            issue.Path == "docker-compose.coolify.yml" &&
            issue.Severity == DeploymentFileSeverity.Blocking);
        Assert.False(SingleOriginComposeReadinessEvaluator.IsReady(issues));
    }

    // A repo's plain docker-compose.yml is usually the local dev stack, but if it is the only
    // compose file present we evaluate it rather than demanding a Coolify-specific name.
    [Fact]
    public void Evaluate_AcceptsPlainDockerComposeYml_WhenCoolifyFileAbsent()
    {
        var files = BuildCompleteFiles();
        files["docker-compose.yml"] = files["docker-compose.coolify.yml"];
        files.Remove("docker-compose.coolify.yml");

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.True(SingleOriginComposeReadinessEvaluator.IsReady(issues));
    }

    // The finding has to name a file DeployAI can write. It named the file it inspected, and nothing
    // has a template called docker-compose.yml — so the lookup missed, the generator skipped it in
    // silence, and the PR arrived without the one file the deployment cannot proceed without.
    // Rewriting the repo's own docker-compose.yml would be wrong anyway: that is the dev stack.
    [Fact]
    public void Evaluate_RejectedDevComposeFile_AsksForTheCoolifyFileInstead()
    {
        var files = BuildCompleteFiles();
        files.Remove("docker-compose.coolify.yml");
        // Mirqab's actual file: a local dev stack that publishes host ports and names neither service.
        files["docker-compose.yml"] = """
            services:
              db:
                image: postgres:16
                ports:
                  - "5432:5432"
            """;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.Contains(issues, issue =>
            issue.Path == "docker-compose.coolify.yml" &&
            issue.Severity == DeploymentFileSeverity.Blocking);
        Assert.DoesNotContain(issues, issue => issue.Path == "docker-compose.yml");
        // And it still says which file it rejected, or the reason reads as if nothing was there.
        Assert.Contains(issues, issue => issue.Reason.Contains("docker-compose.yml", StringComparison.Ordinal));
    }

    // Mirqab's real client/Dockerfile, committed to master by a deploy of the *website* shape. Every
    // file in that repository passed readiness and the deployment still could not serve a request:
    // the image listened on 3000 while compose exposed 80, and the nginx.conf carrying the /api
    // proxy was never copied in. Presence was the whole check, and presence is exactly what a
    // Dockerfile written for another shape has.
    private const string StandaloneWebsiteDockerfile = """
        FROM node:22-alpine AS build
        WORKDIR /app
        RUN npm run build

        FROM nginx:alpine
        COPY --from=build /app/dist/client/browser /usr/share/nginx/html
        RUN printf '%s' 'server { listen 3000; root /usr/share/nginx/html; }' > /etc/nginx/conf.d/default.conf
        EXPOSE 3000
        CMD ["nginx", "-g", "daemon off;"]
        """;

    [Fact]
    public void Evaluate_WebDockerfileThatNeverCopiesNginxConf_Blocks()
    {
        var files = BuildCompleteFiles();
        files["client/Dockerfile"] = StandaloneWebsiteDockerfile;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.Contains(issues, issue =>
            issue.Path == "client/Dockerfile" &&
            issue.Severity == DeploymentFileSeverity.Blocking &&
            issue.Reason.Contains("nginx.conf", StringComparison.OrdinalIgnoreCase));
        Assert.False(SingleOriginComposeReadinessEvaluator.IsReady(issues));
    }

    [Fact]
    public void Evaluate_WebDockerfileListeningOnAnotherPort_Blocks()
    {
        var files = BuildCompleteFiles();
        files["client/Dockerfile"] = StandaloneWebsiteDockerfile;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.Contains(issues, issue =>
            issue.Path == "client/Dockerfile" &&
            issue.Severity == DeploymentFileSeverity.Blocking &&
            issue.Reason.Contains("502", StringComparison.Ordinal));
    }

    [Fact]
    public void Evaluate_TheWebDockerfileThisPlanGenerates_IsAccepted()
    {
        // The other half of the rule. What the compose template emits must pass, or the check just
        // blocks every deploy and gets switched off.
        var files = BuildCompleteFiles();
        files["client/Dockerfile"] = """
            FROM node:22-alpine AS build
            WORKDIR /src
            RUN npm run build

            FROM nginx:alpine
            COPY nginx.conf /etc/nginx/conf.d/default.conf
            COPY --from=build /src/dist/client/browser /usr/share/nginx/html
            EXPOSE 80
            """;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.DoesNotContain(issues, issue => issue.Path == "client/Dockerfile");
        Assert.True(SingleOriginComposeReadinessEvaluator.IsReady(issues));
    }

    [Fact]
    public void Evaluate_WebDockerfileWithNoExposeAtAll_IsLeftAlone()
    {
        // "Declares no port" and "declares the wrong port" are different answers, and only the
        // second is evidence of a mismatch. Guessing the first blocks deploys that would work.
        var files = BuildCompleteFiles();
        files["client/Dockerfile"] = """
            FROM nginx:alpine
            COPY nginx.conf /etc/nginx/conf.d/default.conf
            COPY dist /usr/share/nginx/html
            """;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.DoesNotContain(issues, issue => issue.Path == "client/Dockerfile");
    }

    [Fact]
    public void Evaluate_ComposePublishingHostPorts_Blocks()
    {
        var files = BuildCompleteFiles();
        files["docker-compose.coolify.yml"] = """
            services:
              api:
                build: ./src/api
                restart: unless-stopped
              web:
                build: ./client
                ports:
                  - "80:80"
                restart: unless-stopped
            """;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.Contains(issues, issue =>
            issue.Path == "docker-compose.coolify.yml" &&
            issue.Severity == DeploymentFileSeverity.Blocking &&
            issue.Reason.Contains("host ports", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Evaluate_NginxWithoutApiProxy_Blocks()
    {
        var files = BuildCompleteFiles();
        files["client/nginx.conf"] = """
            server {
              listen 80;
              client_max_body_size 25m;
              location / {
                try_files $uri $uri/ /index.html;
              }
            }
            """;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.Contains(issues, issue =>
            issue.Path == "client/nginx.conf" &&
            issue.Severity == DeploymentFileSeverity.Blocking &&
            issue.Reason.Contains("proxy_pass", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Evaluate_NginxWithoutSpaFallback_Blocks()
    {
        var files = BuildCompleteFiles();
        files["client/nginx.conf"] = """
            server {
              listen 80;
              client_max_body_size 25m;
              location /api/ {
                proxy_pass http://api:8080;
              }
            }
            """;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.Contains(issues, issue =>
            issue.Path == "client/nginx.conf" &&
            issue.Severity == DeploymentFileSeverity.Blocking &&
            issue.Reason.Contains("SPA fallback", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Evaluate_MissingPerServiceDockerfiles_Blocks()
    {
        var files = BuildCompleteFiles();
        files.Remove("client/Dockerfile");
        files.Remove("src/api/Dockerfile");

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.Contains(issues, issue => issue.Path == "client/Dockerfile" && issue.Severity == DeploymentFileSeverity.Blocking);
        Assert.Contains(issues, issue => issue.Path == "src/api/Dockerfile" && issue.Severity == DeploymentFileSeverity.Blocking);
    }

    // Missing health endpoint is worth flagging (verification uses it) but must not stop a deploy.
    [Fact]
    public void Evaluate_MissingHealthController_IsRecommendedNotBlocking()
    {
        var files = BuildCompleteFiles();
        files.Remove("src/api/Controllers/HealthController.cs");

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.Contains(issues, issue =>
            issue.Path == "src/api/Controllers/HealthController.cs" &&
            issue.Severity == DeploymentFileSeverity.Recommended);
        Assert.True(SingleOriginComposeReadinessEvaluator.IsReady(issues));
    }

    // Applyat (2026-12-10): a minimal-API app with MapHealthChecks("/health") was handed a
    // Controllers/HealthController.cs it never routes — dead code committed to its history, and
    // readiness counted it as the health endpoint the app already had.
    [Theory]
    [InlineData("app.MapHealthChecks(\"/health\");")]
    [InlineData("builder.Services.AddControllers(); app.MapControllers(); app.MapHealthChecks(\"/healthz\");")]
    [InlineData("builder.Services.AddControllers(); app.MapControllers(); app.MapGet(\"/api/health\", () => Results.Ok());")]
    [InlineData("var app = builder.Build(); app.MapGet(\"/api/items\", () => Results.Ok()); app.Run();")]
    public void Evaluate_AnAppThatWouldNeverRouteAHealthController_IsNotAskedForOne(string program)
    {
        var files = BuildCompleteFiles();
        files.Remove("src/api/Controllers/HealthController.cs");
        files["src/api/Program.cs"] = program;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.DoesNotContain(issues, issue => issue.Path == "src/api/Controllers/HealthController.cs");
    }

    [Fact]
    public void Evaluate_NginxWithoutBodySizeLimit_IsRecommendedNotBlocking()
    {
        var files = BuildCompleteFiles();
        files["client/nginx.conf"] = """
            server {
              listen 80;
              location /api/ {
                proxy_pass http://api:8080;
              }
              location / {
                try_files $uri $uri/ /index.html;
              }
            }
            """;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.Contains(issues, issue =>
            issue.Path == "client/nginx.conf" &&
            issue.Severity == DeploymentFileSeverity.Recommended &&
            issue.Reason.Contains("client_max_body_size", StringComparison.OrdinalIgnoreCase));
        Assert.True(SingleOriginComposeReadinessEvaluator.IsReady(issues));
    }

    /// <summary>
    /// The rule that used to live here required services literally named `api` and `web`, Blocking,
    /// and <c>DeploymentOrchestrator</c> refuses to publish on Blocking. reel-hub's are `api`,
    /// `worker`, `web` and `db`; a repository calling them `storefront` and `orders` was refused
    /// for its naming with nothing wrong with it. What the rule was reaching for — can the proxy
    /// reach what it routes to — is structural, and is asked of the graph instead.
    /// </summary>
    [Fact]
    public void Evaluate_AcceptsAComposeFileWhoseServicesAreNamedAnythingAtAll()
    {
        var files = BuildCompleteFiles();
        files["docker-compose.coolify.yml"] = """
            services:
              orders:
                build: ./src/api
                restart: unless-stopped
              storefront:
                build: ./client
                expose:
                  - "80"
                depends_on:
                  - orders
                restart: unless-stopped
            """;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.True(
            SingleOriginComposeReadinessEvaluator.IsReady(issues),
            "Refused for its service names:\n  " + string.Join(
                "\n  ",
                issues.Where(i => i.Severity == DeploymentFileSeverity.Blocking).Select(i => i.Reason)));
    }

    /// <summary>
    /// The file checks answer "is it there and does it say the right things". This is the other
    /// half: what the deployment those files describe would actually do. Routing traffic to a
    /// service that listens on nothing is the case worth blocking — the deploy reports success and
    /// every request fails.
    /// </summary>
    [Fact]
    public void Evaluate_AlsoJudgesTheDeploymentTheComposeFileDescribes_WhenItCouldBeRead()
    {
        var files = BuildCompleteFiles();

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(
            Website, Server, files, ScanRoutingTo("web", servesAPort: false));

        Assert.Contains(issues, issue =>
            issue.Severity == DeploymentFileSeverity.Blocking &&
            issue.Reason.Contains("nowhere to send", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The same files, with a deployment that works, stay ready — so the structural pass is adding
    /// judgement rather than refusing everything it is handed.
    /// </summary>
    [Fact]
    public void Evaluate_SaysNothingExtra_WhenTheDeploymentTheComposeFileDescribesWorks()
    {
        var files = BuildCompleteFiles();

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(
            Website, Server, files, ScanRoutingTo("web", servesAPort: true));

        Assert.True(SingleOriginComposeReadinessEvaluator.IsReady(issues));
    }

    /// <summary>
    /// No scan at all is not the same as a scan that found nothing wrong: the file checks still
    /// stand on their own, and nothing structural is claimed either way.
    /// </summary>
    [Fact]
    public void Evaluate_WithoutAScan_JudgesTheFilesAlone()
    {
        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, BuildCompleteFiles());

        Assert.True(SingleOriginComposeReadinessEvaluator.IsReady(issues));
        Assert.DoesNotContain(issues, issue =>
            issue.Reason.Contains("nowhere to send", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A repository that already has a compose file is not one DeployAI is generating files for,
    /// so "this path holds no file" is not a finding about it — the compose file says where each
    /// service's Dockerfile is, and it is often not where the guess looks.
    ///
    /// reel-hub is both halves of that at once: its api builds from the repository root with
    /// <c>dockerfile: ReelHub.Server/Dockerfile</c>, and its web renders <c>nginx.conf.template</c>
    /// with envsubst at container start rather than shipping an <c>nginx.conf</c>. It has been
    /// serving for weeks, and the path rules refused it twice over.
    /// </summary>
    [Fact]
    public void Evaluate_DoesNotDemandFilesAtGuessedPaths_WhenTheRepositoryAlreadyHasAComposeFile()
    {
        var files = BuildCompleteFiles();
        files.Remove("src/api/Dockerfile");   // named by compose's `dockerfile:` key instead
        files.Remove("client/nginx.conf");    // rendered from a template at container start

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(
            Website, Server, files, ScanRoutingTo("web", servesAPort: true));

        Assert.True(
            SingleOriginComposeReadinessEvaluator.IsReady(issues),
            "Refused a working compose deployment for files at guessed paths:\n  " + string.Join(
                "\n  ",
                issues.Where(i => i.Severity == DeploymentFileSeverity.Blocking)
                      .Select(i => $"{i.Path}: {i.Reason}")));
    }

    /// <summary>
    /// Dropping the presence checks must not drop the content ones. A web Dockerfile that exists
    /// and was written for a standalone site — nginx on its own port, its config inlined, no /api
    /// proxy — is the Mirqab incident, and it is still wrong when a compose file is present.
    /// </summary>
    [Fact]
    public void Evaluate_StillRefusesAWebImageThatCannotServeTheDeployment_WhenAComposeFileExists()
    {
        var files = BuildCompleteFiles();
        files["client/Dockerfile"] = StandaloneWebsiteDockerfile;

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(
            Website, Server, files, ScanRoutingTo("web", servesAPort: true));

        Assert.False(SingleOriginComposeReadinessEvaluator.IsReady(issues));
    }

    /// <summary>
    /// With no compose file, the path checks are what tell the generator which files to write, so
    /// they must keep blocking — that is the setup flow.
    /// </summary>
    [Fact]
    public void Evaluate_StillAsksForTheFilesItWouldGenerate_WhenThereIsNoComposeFileYet()
    {
        var files = BuildCompleteFiles();
        files.Remove("docker-compose.coolify.yml");
        files.Remove("client/Dockerfile");

        var issues = SingleOriginComposeReadinessEvaluator.Evaluate(Website, Server, files);

        Assert.False(SingleOriginComposeReadinessEvaluator.IsReady(issues));
        Assert.Contains(issues, issue =>
            issue.Path == "client/Dockerfile" && issue.Severity == DeploymentFileSeverity.Blocking);
    }

    private static RepositoryGraphScan ScanRoutingTo(string serviceId, bool servesAPort)
    {
        var graph = new DeploymentGraph(
            [
                new ServiceNode(
                    serviceId,
                    ServiceCapability.StaticSite | ServiceCapability.ReverseProxy,
                    // ExistingPath: the repository has this one. Content would mean DeployAI could
                    // write it and has not, which is a different answer and a blocking one.
                    ServiceSource.FromBuild("client", new DockerfileSpec(null, "Dockerfile", 80)),
                    Ports: servesAPort ? [80] : [])
            ],
            [],
            [new IngressRule(serviceId)]);

        return new RepositoryGraphScan(
            graph,
            "docker-compose.coolify.yml",
            IsInconclusive: false,
            UnreadableDirectories: [],
            Reason: null,
            Compose: new ComposeFile([], [], IsInconclusive: false, ParseError: null));
    }

    private static Dictionary<string, string?> BuildCompleteFiles() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["docker-compose.coolify.yml"] = """
            services:
              api:
                build: ./src/api
                volumes:
                  - appdata:/data
                restart: unless-stopped
              web:
                build: ./client
                expose:
                  - "80"
                depends_on:
                  - api
                restart: unless-stopped
            volumes:
              appdata:
            """,
        // A complete repo's web image has to carry the proxy config and listen where compose routes,
        // so the fixture says both. It used to be a single FROM line, which is how a Dockerfile
        // belonging to another deployment shape counted as complete.
        ["client/Dockerfile"] = """
            FROM node:22-alpine AS build
            RUN npm run build

            FROM nginx:alpine
            COPY nginx.conf /etc/nginx/conf.d/default.conf
            COPY --from=build /src/dist /usr/share/nginx/html
            EXPOSE 80
            """,
        ["src/api/Dockerfile"] = "FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build",
        ["client/nginx.conf"] = """
            server {
              listen 80;
              client_max_body_size 25m;
              location /api/ {
                proxy_pass http://api:8080;
              }
              location / {
                try_files $uri $uri/ /index.html;
              }
            }
            """,
        ["src/api/Controllers/HealthController.cs"] = "[Route(\"api/health\")] public class HealthController { }",
        ["src/api/Program.cs"] = "builder.Services.AddCors(); builder.Services.AddControllers(); app.MapControllers();",
        ["docs/DEPLOYMENT.md"] = "# Deployment"
    };
}
