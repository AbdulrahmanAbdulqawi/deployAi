using System.Text.RegularExpressions;
using DeployAI.Core.Deployments;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services;

/// <summary>
/// Readiness rules for a <see cref="DeploymentPlanKind.CoolifyCompose"/> plan.
///
/// Deliberately not a variant of <see cref="SplitOriginReadinessEvaluator"/>: that one hard-requires
/// write-api-env.mjs and api-base.interceptor.ts, which a single-origin app must NOT have — the SPA
/// calls relative /api paths that nginx proxies in-network, so there is no API base URL to inject.
/// Running the split-origin rules against a compose repo would emit Blocking findings demanding
/// files the app is correct to omit, and DeploymentOrchestrator refuses to publish on Blocking.
/// </summary>
internal static class SingleOriginComposeReadinessEvaluator
{
    internal const string ComposeFileName = "docker-compose.coolify.yml";

    /// <summary>
    /// Fallback names, in priority order. The Coolify-specific file wins because a repo's plain
    /// docker-compose.yml is usually the local dev stack (host ports, bind mounts, a dev database)
    /// and deploying it would publish ports Traefik expects to own.
    /// </summary>
    private static readonly string[] ComposeFileCandidates =
    [
        ComposeFileName,
        "docker-compose.coolify.yaml",
        "docker-compose.yml",
        "docker-compose.yaml"
    ];

    internal static IReadOnlyList<string> BuildReadinessFilePaths(
        DeploymentPlanPart websitePart,
        DeploymentPlanPart serverPart)
    {
        var clientPrefix = Prefix(websitePart.RootDirectory);

        return
        [
            ..ComposeFileCandidates,
            $"{clientPrefix}Dockerfile",
            $"{clientPrefix}nginx.conf",
            $"{ServerBuildPrefix(serverPart)}Dockerfile",
            $"{ServerSourcePrefix(serverPart)}Controllers/HealthController.cs"
        ];
    }

    internal static IReadOnlyList<string> BuildAllScanPaths(
        DeploymentPlanPart websitePart,
        DeploymentPlanPart serverPart)
    {
        return
        [
            ..BuildReadinessFilePaths(websitePart, serverPart),
            $"{ServerSourcePrefix(serverPart)}Program.cs",
            "docs/DEPLOYMENT.md"
        ];
    }

    /// <summary>
    /// Where <c>docker build</c> actually runs for the api service — what compose's own
    /// <c>build:</c> context points at, and where its Dockerfile must sit.
    /// </summary>
    /// <remarks>
    /// Not the same directory as <see cref="ServerSourcePrefix"/> whenever the api's Dockerfile
    /// builds a nested project from a wider context — Mirqab's does: root-context multi-stage
    /// build, source three levels down at <c>src/Mirqab.Api</c>. Before <c>ServiceDirectory</c>
    /// could point somewhere other than the build root, using it here and for Program.cs/
    /// Controllers both happened to agree. Making ServiceDirectory answer "where is the source"
    /// correctly is what split them: the Dockerfile has to be looked for at the build root, or a
    /// deploy whose Dockerfile has always lived at the repository root gets told it is missing one.
    /// </remarks>
    private static string ServerBuildPrefix(DeploymentPlanPart serverPart) => Prefix(serverPart.RootDirectory);

    /// <summary>Where the api service's Dockerfile sits: at the root of its build context.</summary>
    internal static string ApiDockerfilePath(DeploymentPlanPart serverPart) => $"{ServerBuildPrefix(serverPart)}Dockerfile";

    /// <summary>Where the server's own source lives — Program.cs, Controllers, appsettings.json.</summary>
    private static string ServerSourcePrefix(DeploymentPlanPart serverPart) =>
        Prefix(serverPart.ServiceDirectory ?? serverPart.RootDirectory);

    internal static IReadOnlyList<MissingDeploymentFile> BuildRegenerationTargets(
        IReadOnlyList<DeploymentPlanPart> parts)
    {
        var website = SplitOriginDetection.FindWebsitePart(parts);
        var server = SplitOriginDetection.FindServerPart(parts);
        if (website is null || server is null || !SplitOriginDetection.PlanUsesSingleOriginCompose(parts))
        {
            return [];
        }

        return BuildAllScanPaths(website, server)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new MissingDeploymentFile(
                path,
                "Regenerate single-origin compose deployment setup and verify wiring.",
                DeploymentFileSeverity.Recommended))
            .ToArray();
    }

    /// <param name="structure">What the repository's compose file actually describes, when it could
    /// be read. The file checks below answer "is the file there and does it say the right things";
    /// this answers "does the deployment it describes work" — a service nothing can build, a proxy
    /// pointed at something that listens on nothing. Null when no graph scan ran, in which case the
    /// file checks stand alone, exactly as before.</param>
    internal static IReadOnlyList<MissingDeploymentFile> Evaluate(
        DeploymentPlanPart websitePart,
        DeploymentPlanPart serverPart,
        IReadOnlyDictionary<string, string?> fileContentsByPath,
        RepositoryGraphScan? structure = null)
    {
        var missing = new List<MissingDeploymentFile>();
        var clientPrefix = Prefix(websitePart.RootDirectory);
        var webDockerfilePath = $"{clientPrefix}Dockerfile";
        var nginxPath = $"{clientPrefix}nginx.conf";
        var apiDockerfilePath = $"{ServerBuildPrefix(serverPart)}Dockerfile";
        var healthControllerPath = $"{ServerSourcePrefix(serverPart)}Controllers/HealthController.cs";
        var programPath = $"{ServerSourcePrefix(serverPart)}Program.cs";

        // The file the structure came from is the file judged. Searching the root candidates here as
        // well judged two files in one answer: detection named deploy/docker-compose.yml, the graph
        // was built from it, and the root dev stack's host ports still blocked the deploy — while a
        // repository whose only compose file was nested was told it had none (review of plan 1.34).
        // The root search stays for the case with no structure to go on.
        string? composePath;
        string? composeText;
        if (structure is { HasCompose: true, ComposeText: { } structureText })
        {
            composePath = structure.ComposePath;
            composeText = structureText;
        }
        else
        {
            composePath = ComposeFileCandidates.FirstOrDefault(
                candidate => !IsMissing(fileContentsByPath, candidate));
            composeText = composePath is null ? null : fileContentsByPath[composePath];
        }

        if (composePath is null || composeText is null)
        {
            missing.Add(new MissingDeploymentFile(
                ComposeFileName,
                "A Docker Compose file is required — it is the single resource Coolify deploys for this app.",
                DeploymentFileSeverity.Blocking));
        }
        else
        {
            missing.AddRange(EvaluateComposeFile(composePath, composeText));

            if (structure is { HasCompose: true })
            {
                missing.AddRange(ComposeGraphReadinessEvaluator.Evaluate(
                    structure.Graph,
                    structure.Compose!,
                    ComposeFileName,
                    structure.UnreadableDirectories));
            }
        }

        // These three paths are guesses — where DeployAI *would* write each file. They are what
        // tells the generator what to produce, so they block while the repository has no compose
        // file. Once it has one, the compose file itself says where each service builds from and
        // which Dockerfile it uses, and the guesses are wrong as often as not: reel-hub's api
        // builds from the repository root with `dockerfile: ReelHub.Server/Dockerfile`, and its web
        // renders nginx.conf.template with envsubst at container start rather than shipping an
        // nginx.conf. It had been serving for weeks, and these rules refused it twice over.
        // The graph answers the real question — can every service be built — above.
        var repositoryDescribesItsOwnDeployment = structure is { HasCompose: true };

        if (IsMissing(fileContentsByPath, webDockerfilePath))
        {
            if (!repositoryDescribesItsOwnDeployment)
            {
                missing.Add(new MissingDeploymentFile(
                    webDockerfilePath,
                    "The web service builds from this directory, so it needs its own Dockerfile.",
                    DeploymentFileSeverity.Blocking));
            }
        }
        else
        {
            // A file that is present and wrong is a different claim from one that is absent, so
            // the content checks run either way — this is the Mirqab guard, and it still applies
            // to a repository that brought its own compose file.
            missing.AddRange(EvaluateWebDockerfile(webDockerfilePath, fileContentsByPath[webDockerfilePath]!));
        }

        if (IsMissing(fileContentsByPath, apiDockerfilePath) && !repositoryDescribesItsOwnDeployment)
        {
            missing.Add(new MissingDeploymentFile(
                apiDockerfilePath,
                "The api service builds from this directory, so it needs its own Dockerfile.",
                DeploymentFileSeverity.Blocking));
        }

        if (IsMissing(fileContentsByPath, nginxPath))
        {
            if (!repositoryDescribesItsOwnDeployment)
            {
                missing.Add(new MissingDeploymentFile(
                    nginxPath,
                    "nginx.conf is what makes this single-origin: it serves the SPA and proxies /api to the api service.",
                    DeploymentFileSeverity.Blocking));
            }
        }
        else
        {
            missing.AddRange(EvaluateNginxConf(nginxPath, fileContentsByPath[nginxPath]!));
        }

        if (IsMissing(fileContentsByPath, healthControllerPath)
            && WouldRouteAHealthController(fileContentsByPath.GetValueOrDefault(programPath)))
        {
            missing.Add(new MissingDeploymentFile(
                healthControllerPath,
                "A health endpoint lets us confirm the API came up behind the proxy after deploy.",
                DeploymentFileSeverity.Recommended));
        }

        if (!IsMissing(fileContentsByPath, programPath) &&
            UsesWideOpenCors(fileContentsByPath[programPath]))
        {
            missing.Add(new MissingDeploymentFile(
                programPath,
                "Program.cs uses AllowAnyOrigin(). A single-origin app is same-origin for its own SPA, so CORS should be restricted to the site origin.",
                DeploymentFileSeverity.Recommended));
        }

        if (IsMissing(fileContentsByPath, "docs/DEPLOYMENT.md"))
        {
            missing.Add(new MissingDeploymentFile(
                "docs/DEPLOYMENT.md",
                "Document the compose env vars that must be set in Coolify.",
                DeploymentFileSeverity.Recommended));
        }

        return missing;
    }

    internal static bool IsReady(IReadOnlyList<MissingDeploymentFile> issues) =>
        issues.All(issue => issue.Severity != DeploymentFileSeverity.Blocking);

    private static IEnumerable<MissingDeploymentFile> EvaluateComposeFile(string path, string content)
    {
        // Findings are reported against the file DeployAI can write, which is not always the file it
        // inspected. A repo's own docker-compose.yml is usually its local dev stack, so the remedy
        // for a rejected one is to *add* docker-compose.coolify.yml beside it — never to rewrite the
        // developer's environment. Naming the inspected path instead produced a required file no
        // generator could satisfy: nothing has a template called docker-compose.yml, the lookup
        // missed, and the one file the whole deployment depends on was dropped without a word.
        var reportedPath = ComposeFileName;
        var about = string.Equals(path, ComposeFileName, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $"`{path}` cannot be used as-is: ";

        // There used to be a Blocking rule here requiring services literally named `api` and `web`.
        // It refused correct repositories for their naming — reel-hub's are `api`, `worker`, `web`
        // and `db`, and any repo calling them `storefront` and `orders` was turned away with nothing
        // wrong with it — and DeploymentOrchestrator refuses to publish on Blocking. The question it
        // was reaching for (does the proxy reach what it routes to) is structural, and
        // ComposeGraphReadinessEvaluator answers it from the graph instead of from names.
        if (PublishesHostPorts(content))
        {
            yield return new MissingDeploymentFile(
                reportedPath,
                $"{about}it publishes host ports. Coolify's Traefik terminates TLS and routes the domain itself; use `expose` on web instead.",
                DeploymentFileSeverity.Blocking);
        }

        if (!content.Contains("restart:", StringComparison.OrdinalIgnoreCase))
        {
            yield return new MissingDeploymentFile(
                reportedPath,
                $"{about}services should set `restart: unless-stopped` so they survive a host reboot.",
                DeploymentFileSeverity.Recommended);
        }
    }

    /// <summary>
    /// A web Dockerfile that exists is not necessarily this deployment's web Dockerfile.
    /// </summary>
    /// <remarks>
    /// Presence used to be the whole check, and presence is exactly what a Dockerfile written for a
    /// different shape has. Mirqab carried one generated by <c>SsrFrontendDockerfile</c> for a
    /// standalone website: nginx on 3000, its own config written inline with <c>printf</c>, and no
    /// <c>/api/</c> proxy — correct for a site deployed alone, wrong for a compose service. The
    /// compose run then emitted an nginx.conf that nothing copied, and the compose file exposed 80
    /// while the image listened on 3000. Every file individually passed; the deployment could not
    /// have served a request. Both symptoms had already been seen live on this app: 502 from the
    /// port mismatch, 405 on login from the absent proxy.
    /// </remarks>
    private static IEnumerable<MissingDeploymentFile> EvaluateWebDockerfile(string path, string content)
    {
        if (!content.Contains("nginx.conf", StringComparison.OrdinalIgnoreCase))
        {
            yield return new MissingDeploymentFile(
                path,
                "This Dockerfile never copies nginx.conf, so the /api proxy config never reaches the image. It was most likely generated for a standalone website, where there is no API to proxy to.",
                DeploymentFileSeverity.Blocking);
        }

        if (ExposesPortOtherThan80(content))
        {
            yield return new MissingDeploymentFile(
                path,
                "The compose file routes the domain to port 80 on the web service, and this image listens on a different port. The container runs, the deploy reports success, and every request gets a 502 from the proxy.",
                DeploymentFileSeverity.Blocking);
        }

        // Applyat, deploy 077ba0de: a file this template wrote before it learned the pinned npm and the
        // fallback; npm ci refused a lockfile written by a newer npm. The correction travels with the gap.
        if (DeploymentTemplates.ComposeWebDockerfile.Refresh(content) is { } refreshed)
        {
            yield return new MissingDeploymentFile(
                path,
                "DeployAt wrote this Dockerfile before it learned to install the npm your package.json asks for, so the install fails when the lockfile was written by a newer npm. DeployAt updates the install step and leaves the rest of the file as it is.",
                DeploymentFileSeverity.Blocking,
                refreshed);
        }
    }

    /// <summary>
    /// Whether the image declares a port, and none of the ports it declares is 80. A Dockerfile
    /// with no EXPOSE at all is left alone — that is a different judgement, and guessing it wrong
    /// blocks a deploy that would have worked.
    /// </summary>
    private static bool ExposesPortOtherThan80(string content)
    {
        var exposed = Regex.Matches(content, @"^\s*EXPOSE\s+(\d+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
            .Select(match => match.Groups[1].Value)
            .ToArray();

        return exposed.Length > 0 && !exposed.Contains("80");
    }

    private static IEnumerable<MissingDeploymentFile> EvaluateNginxConf(string path, string content)
    {
        if (!content.Contains("proxy_pass", StringComparison.OrdinalIgnoreCase) ||
            !content.Contains("/api", StringComparison.OrdinalIgnoreCase))
        {
            yield return new MissingDeploymentFile(
                path,
                "nginx.conf must proxy_pass /api/ to the api service, or the SPA's relative API calls will 404 against the static bundle.",
                DeploymentFileSeverity.Blocking);
        }

        if (!content.Contains("try_files", StringComparison.OrdinalIgnoreCase) ||
            !content.Contains("index.html", StringComparison.OrdinalIgnoreCase))
        {
            yield return new MissingDeploymentFile(
                path,
                "nginx.conf needs a SPA fallback (`try_files $uri $uri/ /index.html`) or deep links will 404 on refresh.",
                DeploymentFileSeverity.Blocking);
        }

        if (!content.Contains("client_max_body_size", StringComparison.OrdinalIgnoreCase))
        {
            yield return new MissingDeploymentFile(
                path,
                "nginx defaults to a 1 MB request body. Set client_max_body_size to match the API's own upload limit.",
                DeploymentFileSeverity.Recommended);
        }
    }

    /// <summary>
    /// A top-level `ports:` mapping in compose. Matched loosely rather than by parsing YAML,
    /// consistent with how the split-origin evaluator inspects file contents.
    /// </summary>
    private static bool PublishesHostPorts(string content) =>
        content
            .Split('\n')
            .Any(line => line.TrimStart().StartsWith("ports:", StringComparison.OrdinalIgnoreCase));

    private static bool DeclaresService(string content, string serviceName) =>
        content
            .Split('\n')
            .Any(line => line.TrimEnd().TrimEnd(':').Trim().Equals(serviceName, StringComparison.OrdinalIgnoreCase) &&
                         line.TrimEnd().EndsWith(":", StringComparison.Ordinal));

    /// <summary>
    /// Whether a generated <c>Controllers/HealthController.cs</c> would be served: the app maps controllers
    /// and declares no health endpoint of its own. An unread Program.cs is the old answer, yes.
    /// </summary>
    /// <remarks>
    /// Applyat (2026-12-10) is a minimal API with <c>MapHealthChecks("/health")</c>; its setup PR added a
    /// controller nothing routes, and readiness then reported the health endpoint as handled.
    /// </remarks>
    internal static bool WouldRouteAHealthController(string? programCs)
    {
        if (programCs is null)
        {
            return true;
        }

        if (OwnHealthEndpoint.IsMatch(programCs))
        {
            return false;
        }

        return ServesControllers.IsMatch(programCs);
    }

    private static readonly Regex OwnHealthEndpoint = new(
        @"\bMapHealthChecks\s*\(|\bMap(?:Get|Methods)\s*\(\s*@?""[^""]*health",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ServesControllers = new(
        @"\b(?:AddControllers|AddControllersWithViews|AddMvc|MapControllers|MapControllerRoute|MapDefaultControllerRoute)\b",
        RegexOptions.CultureInvariant);

    private static bool UsesWideOpenCors(string? programCs) =>
        !string.IsNullOrWhiteSpace(programCs) &&
        programCs.Contains("AllowAnyOrigin()", StringComparison.Ordinal);

    private static bool IsMissing(IReadOnlyDictionary<string, string?> files, string path) =>
        !files.TryGetValue(path, out var content) || string.IsNullOrWhiteSpace(content);

    private static string Prefix(string? root)
    {
        var normalized = root?.Trim().Trim('/') ?? string.Empty;
        return string.IsNullOrEmpty(normalized) ? string.Empty : $"{normalized}/";
    }
}
