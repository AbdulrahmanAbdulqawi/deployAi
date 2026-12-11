using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

internal static class CoolifyApiSupport
{
    internal static CoolifySession ParseSession(ProviderCredentials credentials)
    {
        var payload = CoolifyCredentialStorage.TryParse(credentials.Token);
        if (payload is null ||
            string.IsNullOrWhiteSpace(payload.InstanceUrl) ||
            string.IsNullOrWhiteSpace(payload.ApiToken))
        {
            throw new DeployAIException(
                "coolify_credentials_invalid",
                "Your Coolify connection is missing the instance URL or API token. Reconnect in settings.");
        }

        return new CoolifySession(
            payload.InstanceUrl,
            payload.ApiToken,
            payload.Shared,
            payload.Shared ? payload.Limits : null,
            payload.Shared ? payload.DestinationUuid : null);
    }

    /// <summary>
    /// Coolify's own convention for a domain-free app: <c>{uuid}.{server-ip}.sslip.io</c>, which
    /// resolves to the IP encoded in the hostname with no DNS record needed. Only meaningful when
    /// the instance itself is addressed by a raw IP (every Coolify instance DeployAI has deployed
    /// through so far) — a hostname-addressed instance has no IP to encode, so this returns null
    /// rather than guess.
    /// </summary>
    internal static string? TryBuildSslipDomain(string instanceUrl, string applicationUuid)
    {
        var address = TryReadInstanceAddress(instanceUrl);
        return address is null ? null : $"http://{applicationUuid}.{address}.sslip.io";
    }

    /// <summary>
    /// The IPv4 address a Coolify instance is reached at, or null when it is addressed by hostname.
    /// A weaker answer than the server's own <c>ip</c> field — it is the address of the control
    /// plane, which is only the address of the workload because every instance DeployAI has
    /// deployed through runs both on one box. Used as a fallback when the servers API cannot say.
    /// </summary>
    internal static string? TryReadInstanceAddress(string instanceUrl) =>
        Uri.TryCreate(instanceUrl, UriKind.Absolute, out var uri)
            ? TryReadPublicAddress(uri.Host)
            : null;

    /// <summary>
    /// The address if it is one a stranger's DNS record could point at, and null otherwise.
    /// </summary>
    /// <remarks>
    /// Coolify reports its own localhost server's <c>ip</c> as <c>host.docker.internal</c>, and a
    /// live instance returned exactly that. Passing it through told the user to point an A record
    /// at a Docker hostname, and left the DNS check comparing real resolved addresses against a
    /// string no record could ever match — so a domain configured perfectly would have waited out
    /// its deadline and then been reported as the user's mistake. Loopback and private ranges fail
    /// the same way, and a certificate authority cannot reach any of them either.
    /// </remarks>
    internal static string? TryReadPublicAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !System.Net.IPAddress.TryParse(value.Trim(), out var address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return null;
        }

        var octets = address.GetAddressBytes();
        var isPrivate =
            System.Net.IPAddress.IsLoopback(address) ||
            octets[0] == 10 ||
            (octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31) ||
            (octets[0] == 192 && octets[1] == 168) ||
            (octets[0] == 169 && octets[1] == 254) ||
            octets[0] == 0;

        return isPrivate ? null : address.ToString();
    }

    /// <summary>
    /// Seconds before a failing check counts against the new container. Long enough for a .NET app
    /// to start and apply its EF migrations in the entrypoint, which DeployAt's generated image does
    /// before the app listens.
    /// </summary>
    internal const int HealthCheckStartPeriodSeconds = 60;

    /// <summary>Seconds between checks.</summary>
    internal const int HealthCheckIntervalSeconds = 10;

    /// <summary>
    /// Seconds one check may take. Render's figure (doc research/render.md 9.2): a readiness path
    /// that needs longer than this is not one a proxy should route on.
    /// </summary>
    internal const int HealthCheckTimeoutSeconds = 5;

    /// <summary>
    /// Checks after the start period before the new container is declared unhealthy: with the
    /// interval, three minutes on top of the start period, four in all. Coolify's own defaults
    /// (5 s start, 5 s apart, 10 tries) give up on an app inside a minute, which a cold .NET start
    /// with a migration can outlast, and a release that times out on a working app is a failed deploy.
    /// </summary>
    internal const int HealthCheckRetries = 18;

    /// <summary>
    /// Writes the application's health check into a config-sync body: on, on the given path and
    /// port, when DeployAt knows one; explicitly off when it does not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Coolify's check is off by default, and off means a new container counts as healthy the moment
    /// it starts: one that crashes two seconds later has already replaced the version that worked
    /// (docs/research/coolify-api.md section 4). On, Coolify's rolling update keeps the old container
    /// serving until the new one passes, and removes the new one if it never does.
    /// </para>
    /// <para>
    /// Off is sent rather than omitted. Omitting leaves whatever the application had, and a check left
    /// on by an earlier sync or a person -- on a path nothing now vouches for, in an image that may have
    /// no curl or wget to run it -- fails every deploy with the old version still serving and no line
    /// in DeployAt's log to say why. Coolify runs the check inside the container with curl, falling
    /// back to wget; with neither the container is unhealthy by definition.
    /// </para>
    /// <para>
    /// The host is IPv4 loopback rather than Coolify's default <c>localhost</c>. In an alpine image
    /// busybox wget can resolve localhost to <c>::1</c>, and the nginx stage DeployAt generates for a
    /// static site listens on IPv4 only, so a working site would fail its check. 2xx and 3xx pass;
    /// <c>health_check_return_code</c> and <c>health_check_type</c> (http is the default, and the field
    /// is missing from Coolify's API spec) are left at Coolify's defaults.
    /// </para>
    /// </remarks>
    internal static void ApplyHealthCheck(IDictionary<string, object?> body, ApplicationHealthCheck? healthCheck)
    {
        if (healthCheck is null ||
            string.IsNullOrWhiteSpace(healthCheck.Path) ||
            string.IsNullOrWhiteSpace(healthCheck.Port))
        {
            body["health_check_enabled"] = false;
            return;
        }

        body["health_check_enabled"] = true;
        body["health_check_path"] = "/" + healthCheck.Path.Trim().TrimStart('/');
        body["health_check_port"] = healthCheck.Port.Trim();
        body["health_check_host"] = "127.0.0.1";
        body["health_check_method"] = "GET";
        body["health_check_scheme"] = "http";
        body["health_check_interval"] = HealthCheckIntervalSeconds;
        body["health_check_timeout"] = HealthCheckTimeoutSeconds;
        body["health_check_retries"] = HealthCheckRetries;
        body["health_check_start_period"] = HealthCheckStartPeriodSeconds;
    }

    /// <summary>
    /// Puts DeployAt's container limits (plan item 6.3, D-T) on an application or database create or
    /// update body, when <paramref name="session"/> is DeployAt's own servers. Coolify's default for both
    /// is "0", unlimited, so on a box every DeployAt user shares one tenant could starve the rest. On a
    /// Coolify the user connected the body is left alone: its limits are theirs.
    /// </summary>
    /// <remarks>
    /// Only <c>limits_cpus</c> and <c>limits_memory</c>. Swap, reservation, shares and cpuset stay at
    /// Coolify's defaults: D-T names a CPU and a memory ceiling and nothing else. No version gate: the
    /// fields are in every v4 release DeployAt supports (docs/research/coolify-api.md §2.1, Limits row).
    /// Not for a compose application, whose services take their limits from the compose file.
    /// </remarks>
    /// <returns>Whether limits were written.</returns>
    internal static bool ApplyContainerLimits(IDictionary<string, object?> body, CoolifySession session)
    {
        if (session.Limits is not { } limits)
        {
            return false;
        }

        body["limits_cpus"] = limits.Cpus;
        body["limits_memory"] = limits.Memory;
        return true;
    }

    /// <summary>
    /// Writes a health check that runs <paramref name="command"/> inside the container, for a
    /// service with no port to probe (a worker). Same timing as <see cref="ApplyHealthCheck"/>, so a
    /// worker that takes a migration's worth of time to start is not declared dead in its first minute.
    /// </summary>
    /// <remarks>
    /// <c>health_check_type</c> is missing from Coolify's API spec but present in its controller's
    /// allowed fields; whether a live PATCH accepts <c>cmd</c> is unconfirmed (plan item 3.13).
    /// </remarks>
    internal static void ApplyCommandHealthCheck(IDictionary<string, object?> body, string command)
    {
        body["health_check_enabled"] = true;
        body["health_check_type"] = "cmd";
        body["health_check_command"] = command;
        body["health_check_interval"] = HealthCheckIntervalSeconds;
        body["health_check_timeout"] = HealthCheckTimeoutSeconds;
        body["health_check_retries"] = HealthCheckRetries;
        body["health_check_start_period"] = HealthCheckStartPeriodSeconds;
    }

    internal static string? ParseErrorMessage(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            var message = document.RootElement.TryGetProperty("message", out var messageElement) &&
                          messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString()
                : null;

            // Coolify answers a rejected body with a bare "Validation failed." plus a separate
            // `errors` map naming the fields. Without the map the message says nothing at all
            // about what to change.
            if (document.RootElement.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Object)
            {
                var details = errors
                    .EnumerateObject()
                    .Select(field => $"{field.Name}: {DescribeFieldErrors(field.Value)}")
                    .ToList();

                if (details.Count > 0)
                {
                    return string.IsNullOrWhiteSpace(message)
                        ? string.Join("; ", details)
                        : $"{message} {string.Join("; ", details)}";
                }
            }

            if (!string.IsNullOrWhiteSpace(message))
            {
                return message;
            }
        }
        catch (JsonException)
        {
            // Fall through to raw body.
        }

        return responseBody.Length > 300 ? responseBody[..300] : responseBody;
    }

    private static string DescribeFieldErrors(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            return string.Join(", ", value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()));
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
    }

    internal static Uri BuildApiUri(CoolifySession session, string path)
    {
        var baseUri = new Uri($"{session.InstanceUrl.TrimEnd('/')}/api/v1/");
        return new Uri(baseUri, path.TrimStart('/'));
    }

    /// <summary>Ensures a directory path has a leading slash, as Coolify's API requires for base_directory/publish_directory.</summary>
    internal static string NormalizeDirectoryPath(string path)
    {
        var trimmed = path.Trim();
        return trimmed.StartsWith('/') ? trimmed : $"/{trimmed}";
    }

    internal static string NormalizeGitHubRepoUrl(string gitHubRepoFullName)
    {
        var trimmed = gitHubRepoFullName.Trim();
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("git@", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            throw new DeployAIException(
                "coolify_invalid_repo",
                "GitHub repository must be in owner/repo format.");
        }

        return $"https://github.com/{parts[0]}/{parts[1]}";
    }

    internal static string ResolveBuildPack(CreateProviderProjectRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.CoolifyBuildPack) &&
            CoolifyBuildPackValues.TryParse(request.CoolifyBuildPack, out var explicitPack))
        {
            return CoolifyBuildPackValues.ToApiValue(explicitPack);
        }

        // Checked before the Dockerfile branch: a compose app's services have their own
        // Dockerfiles, but compose is what Coolify deploys, so it wins.
        if (!string.IsNullOrWhiteSpace(request.ComposeFileLocation))
        {
            return CoolifyBuildPackValues.DockerCompose;
        }

        if (!string.IsNullOrWhiteSpace(request.DockerfilePath) ||
            string.Equals(request.Framework, "docker", StringComparison.OrdinalIgnoreCase))
        {
            return CoolifyBuildPackValues.Dockerfile;
        }

        // Two independent reasons an output directory does not make something "static", and both
        // must hold for it to be one.
        //
        // Coolify's static build pack does not build. Its generated image is literally
        // `FROM nginx / WORKDIR /usr/share/nginx/html / COPY . .` — the repository is copied in
        // as-is. Anything with a build command must go through Nixpacks, which installs and builds
        // and then serves the output; sending Angular here publishes package.json and src/.
        //
        // And an SSR framework (Next, Nuxt, SvelteKit, Remix) has an output dir (.next, .output,
        // build) but ships a Node server, so serving that output as static files gets a blank page
        // and no server-rendered routes.
        if (!string.IsNullOrWhiteSpace(request.OutputDirectory) &&
            string.IsNullOrWhiteSpace(request.BuildCommand) &&
            !IsServerRenderedFrontend(request.Framework))
        {
            return CoolifyBuildPackValues.Static;
        }

        return CoolifyBuildPackValues.Nixpacks;
    }

    /// <summary>
    /// Field-based form, for the config sync that runs before every deploy. Its precedence differs
    /// from the create form's in one place: the explicit pack is not first.
    /// </summary>
    /// <remarks>
    /// Order: compose location, then a Dockerfile build DeployAt recorded on the target
    /// (<paramref name="buildContextDirectory"/> and <paramref name="dockerfilePath"/> both set), then
    /// the explicit pack, then a Dockerfile path or the <c>docker</c> framework, then static, then
    /// Nixpacks. The explicit pack is the wizard's <c>coolifyBuildPack</c>, derived at creation before
    /// any provisioner ran. A provisioner that later moved the app onto DeployAt's Dockerfile -- a
    /// Next.js site whose Nixpacks build could not see its environment, a .NET server -- made its
    /// decision after that one, and letting the creation-time answer win would undo it on every
    /// deploy, the same way re-deriving the directory from the configured root undid the recorded
    /// build context (D9/D11). The create form keeps the explicit pack first: there it is the choice
    /// being made, and nothing has been recorded yet.
    /// </remarks>
    internal static string ResolveBuildPack(
        string? coolifyBuildPack,
        string? dockerfilePath,
        string? framework,
        string? outputDirectory,
        string? buildCommand,
        string? composeFileLocation = null,
        string? buildContextDirectory = null)
    {
        // Same precedence as the create path above, and for the same reason: a compose app's
        // services have their own Dockerfiles and its website half has a framework and a build
        // command, so every rule below would answer confidently and wrongly. This overload had no
        // compose parameter at all, which is why a compose application was re-described as a plain
        // Angular site on the config sync before every deploy — Nixpacks, `npm run build` at the
        // repo root, and the API and database in the compose file never built.
        if (!string.IsNullOrWhiteSpace(composeFileLocation))
        {
            return CoolifyBuildPackValues.DockerCompose;
        }

        // A recorded DeployAt Dockerfile build. Both halves are required: a build context alone can
        // be left on a target that no longer has a Dockerfile to build from.
        if (!string.IsNullOrWhiteSpace(buildContextDirectory) &&
            !string.IsNullOrWhiteSpace(dockerfilePath))
        {
            return CoolifyBuildPackValues.Dockerfile;
        }

        if (!string.IsNullOrWhiteSpace(coolifyBuildPack) &&
            CoolifyBuildPackValues.TryParse(coolifyBuildPack, out var explicitPack))
        {
            return CoolifyBuildPackValues.ToApiValue(explicitPack);
        }

        if (!string.IsNullOrWhiteSpace(dockerfilePath) ||
            string.Equals(framework, "docker", StringComparison.OrdinalIgnoreCase))
        {
            return CoolifyBuildPackValues.Dockerfile;
        }

        // Two independent reasons an output directory does not imply "static", and both must hold
        // for it to be one. The static build pack skips the build step and copies the tree as-is,
        // so anything with a build command needs nixpacks to compile first. And an SSR framework
        // ships a Node server, so serving its output as static files gets a blank page.
        if (!string.IsNullOrWhiteSpace(outputDirectory) &&
            string.IsNullOrWhiteSpace(buildCommand) &&
            !IsServerRenderedFrontend(framework))
        {
            return CoolifyBuildPackValues.Static;
        }

        return CoolifyBuildPackValues.Nixpacks;
    }

    /// <summary>
    /// A frontend that ships its own server, so serving its build output as static files gets a
    /// blank page.
    /// </summary>
    /// <remarks>
    /// This kept its own list — next, nextjs, nuxt, sveltekit, remix — while
    /// <see cref="DeployAI.Core.Deployments.SsrFrontendFrameworks"/> held a longer one that also
    /// covers Angular, Vite, React, Vue, Svelte and Astro. Two lists answering one question drift,
    /// and this pair already had: an Angular app was "server-rendered" to the half of the code that
    /// generates a Dockerfile for it and "not server-rendered" to the half that picks a build pack.
    /// It never surfaced only because the static branch also requires an empty build command, and an
    /// Angular app always has one. Deferring to the shared list removes the second answer rather
    /// than waiting for a repository that exposes the difference.
    /// </remarks>
    private static bool IsServerRenderedFrontend(string? framework) =>
        DeployAI.Core.Deployments.SsrFrontendFrameworks.Inlines(framework);

    /// <summary>
    /// Deleting a Coolify resource leaves its volumes, generated configuration and networks behind
    /// unless it is asked to remove them. For a database that means the data volume — and the disk
    /// it occupies — survives the delete, so an app removed from DeployAI keeps costing storage
    /// with nothing referencing it. Sent explicitly rather than trusting the API's defaults, which
    /// differ between Coolify versions.
    /// </summary>
    internal const string ResourceCleanupQuery =
        "?delete_configurations=true&delete_volumes=true&docker_cleanup=true&delete_connected_networks=true";

    internal static bool IsComposeBuildPack(string buildPack) =>
        string.Equals(buildPack, CoolifyBuildPackValues.DockerCompose, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc cref="DeployAI.Core.Deployments.SsrFrontendFrameworks.Inlines" />
    internal static bool InlinesBuildTimeEnvironment(string? framework) =>
        DeployAI.Core.Deployments.SsrFrontendFrameworks.Inlines(framework);

    /// <summary>
    /// The container port Coolify's proxy routes to. Null for compose, where the compose file
    /// declares its own ports and a single number is meaningless.
    /// </summary>
    internal static string? ResolveExposedPort(string buildPack, CreateProviderProjectRequest request) =>
        ResolveExposedPort(buildPack, request.ExposedPort, request.Framework);

    /// <summary>
    /// Field-based form, for callers that hold a config-update request rather than a create
    /// request. Both go through the same rules so a later config sync cannot resolve a different
    /// port than the one the application was created with.
    /// </summary>
    internal static string? ResolveExposedPort(string buildPack, string? exposedPort, string? framework)
    {
        if (IsComposeBuildPack(buildPack))
        {
            return null;
        }

        // An explicit port (e.g. from the Dockerfile's EXPOSE that we generated) wins over guessing
        // — the framework is often just "docker" for a Dockerfile build, which the switch below
        // can't map to a real port.
        if (!string.IsNullOrWhiteSpace(exposedPort))
        {
            return exposedPort.Trim();
        }

        if (string.Equals(buildPack, CoolifyBuildPackValues.Static, StringComparison.OrdinalIgnoreCase))
        {
            return "80";
        }

        // .NET containers listen on 8080 by default. The previous blanket "3000" silently
        // pointed the proxy at a port nothing was listening on.
        var frameworkPort = framework?.Trim().ToLowerInvariant() switch
        {
            "dotnet" or "aspnet" or "aspnetcore" => "8080",
            "python" or "django" or "flask" or "fastapi" => "8000",
            "go" or "rust" => "8080",
            // Deno.serve and Fresh listen on 8000 and Deno.serve ignores PORT (plan item 2.23): falling
            // through to 3000 routed a Deno app to a port nothing served.
            "deno" or "fresh" => "8000",
            _ => null
        };

        if (frameworkPort is not null)
        {
            return frameworkPort;
        }

        // A Dockerfile build's framework is usually just "docker", or absent entirely, so the map
        // above cannot resolve it — and falling through to 3000 points the proxy at a port nothing
        // is listening on. .NET 8+ images are the dominant Dockerfile shape here and listen on
        // 8080. An explicit port, read from the EXPOSE line we generate, still wins above this.
        return string.Equals(buildPack, CoolifyBuildPackValues.Dockerfile, StringComparison.OrdinalIgnoreCase)
            ? "8080"
            : "3000";
    }

    /// <param name="Shared">Several DeployAt users share this Coolify (plan item 6.1): a resource found by name
    /// is reused only when it is provably in the same environment.</param>
    /// <param name="Limits">The container limits of DeployAt's own servers (plan item 6.3); null on any Coolify
    /// the user connected, whose limits DeployAt never touches.</param>
    /// <param name="DestinationUuid">On a shared Coolify, the user's own destination (plan item 6.2): where a
    /// resource goes when nothing beside it says otherwise.</param>
    internal sealed record CoolifySession(
        string InstanceUrl,
        string ApiToken,
        bool Shared = false,
        ContainerLimits? Limits = null,
        string? DestinationUuid = null)
    {
        /// <summary>
        /// The destination a new resource is created on, or null to let Coolify use the server's default.
        /// <paramref name="alongside"/> is the destination of the resource it is made beside (the sibling a
        /// worker or preview copies, the app a database serves), when that is known.
        /// </summary>
        /// <remarks>
        /// On a Coolify the user brought nothing changes: an application names the destination its caller
        /// gave, and a database names none, as before. On DeployAt's shared Coolify every create names one
        /// (plan item 6.2). Beside an existing resource it is that resource's, because containers reach each
        /// other by name only on one network: a database for an app made before 6.2 (still on the network
        /// every user shares) placed on the user's new network is one the app can never open. Otherwise it
        /// is the user's own. With neither the create is refused, never sent without one: with a network
        /// per user the server has several, and Coolify either rejects the create or puts it on the network
        /// everyone shares.
        /// </remarks>
        public string? DestinationFor(string? alongside, bool isDatabase)
        {
            var beside = string.IsNullOrWhiteSpace(alongside) ? null : alongside.Trim();
            if (!Shared)
            {
                return isDatabase ? null : beside;
            }

            return beside ?? DestinationUuid ?? throw new DeployAIException(
                ProviderDestinationErrorCodes.Missing,
                "DeployAt could not set up your private network on its servers, so it did not create anything there. Try again in a few minutes.");
        }

        /// <summary>
        /// Whether a resource in <paramref name="resourceEnvironment"/> may be reused for an app in
        /// <paramref name="appEnvironment"/>. On a Coolify the user brought, an environment either side did
        /// not report cannot rule it out. On a shared one it must: matching by name alone handed tenant B
        /// tenant A's database.
        /// </summary>
        public bool MayReuseAcross(int? resourceEnvironment, int? appEnvironment) =>
            Shared
                ? resourceEnvironment is not null && resourceEnvironment == appEnvironment
                : resourceEnvironment is null || appEnvironment is null || resourceEnvironment == appEnvironment;
    }
}
