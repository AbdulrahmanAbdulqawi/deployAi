using System.Text.RegularExpressions;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;

namespace DeployAI.Api.Services;

/// <summary>
/// What the config sync sends for a release's health check, and the deploy-log line that says
/// whether the release is gated.
/// </summary>
/// <param name="HealthCheck">The check to turn on, or null to turn it off.</param>
/// <param name="LogLine">One sentence for the deploy log the user reads.</param>
public sealed record ReleaseHealthGateDecision(ApplicationHealthCheck? HealthCheck, string LogLine);

/// <summary>
/// Decides whether a Coolify release waits for the new container to prove it works before it
/// replaces the old one (doc 14, DD-9).
/// </summary>
/// <remarks>
/// Coolify's health check is off by default, and with it off a new container counts as healthy as
/// soon as it starts: one that crashes seconds later has already replaced the version that worked.
/// Turning it on is only safe where DeployAt knows two things -- a path the app answers on, and that
/// the image carries curl or wget, because Coolify runs the check inside the container and treats a
/// missing client as unhealthy. A guess at either fails every deploy instead. So the gate is on for
/// an image DeployAt generated and the target actually builds from, on a path DeployAt knows exists;
/// for a Nixpacks image on a path the repository declares (render.yaml, railway.json, deployat.json)
/// or the user set, once the orchestrator has put curl into its build (plan item 2.7); and for the
/// user's own Dockerfile only on a path the user set, since only the user can vouch for what that
/// image contains. Everything else is turned off and told why.
/// <para>
/// A user's own Dockerfile with no path the user set is gated by its own HEALTHCHECK when its final
/// stage declares one (plan item 2.17): with Coolify's check off, Coolify waits for Docker to report
/// the new container healthy, and since Coolify 4.5.1 an enabled Coolify check would replace the
/// Dockerfile's (docs/research/coolify-api.md, section 4). The log used to say "A HEALTHCHECK in your
/// Dockerfile is still used" to every such app, whether or not its Dockerfile had one -- a promise of
/// protection made to apps that had none.
/// </para>
/// </remarks>
public static class ReleaseHealthGate
{
    private const string NotGated =
        "This release is not health-gated: Coolify switches traffic to the new container as soon as "
        + "it starts, even if it crashes moments later, because ";

    /// <param name="config">The target as the config sync will send it.</param>
    /// <param name="build">What this deploy's Dockerfile step answered; null when it answered nothing.</param>
    /// <param name="dockerfileStepFailed">The step threw, so <paramref name="build"/> is null because
    /// DeployAt could not look -- not because there was nothing to find.</param>
    /// <param name="unit">The unit detection bound to the target at the commit being built, when it
    /// bound one: where a declared or user-set health path comes from.</param>
    /// <param name="sentBuildPack">The build pack the config sync sends for this deploy, when it sends
    /// one from the unit (<see cref="CoolifyBuildPackValues"/>).</param>
    /// <param name="sentPort">The port the config sync sends, when it sends one.</param>
    /// <remarks>
    /// A Nixpacks decision that comes back on assumes curl is in the image: the caller must make sure
    /// of it (NIXPACKS_APT_PKGS) or replace the decision with <see cref="WithoutCurl"/>.
    /// </remarks>
    public static ReleaseHealthGateDecision Decide(
        DeployTargetConfig config,
        ServerDockerfileResult? build,
        bool dockerfileStepFailed = false,
        DeployableUnit? unit = null,
        string? sentBuildPack = null,
        string? sentPort = null)
    {
        // Plan item 3.16: a worker listens on nothing, so an HTTP check on its port would fail every
        // release, and the unit it shares with its server declares the server's path, not the worker's.
        // Off with the reconciler's own reason, so this sync and the reconcile say the same thing.
        if (DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Worker))
        {
            return new ReleaseHealthGateDecision(null,
                $"This worker has no health check: {ReconcilePlanner.WorkerHealthOffReason}.");
        }

        var onDeployAtsImage = DecideOnDeployAtsImage(config, build, dockerfileStepFailed);
        if (onDeployAtsImage.HealthCheck is not null || unit is null)
        {
            return onDeployAtsImage;
        }

        // Sent from the unit only where the target records no DeployAt Dockerfile build
        // (CoolifyUnitBuild.From), so Nixpacks here is the image Coolify builds, whatever the
        // Dockerfile step said about a file Coolify will not use.
        if (IsPack(sentBuildPack, CoolifyBuildPackValues.Nixpacks))
        {
            return DecideOnNixpacks(config, unit, sentPort);
        }

        if (BuildsFromTheUsersDockerfile(config, build, unit, sentBuildPack))
        {
            return DecideOnTheUsersDockerfile(config, build, unit, sentPort) ?? onDeployAtsImage;
        }

        return onDeployAtsImage;
    }

    /// <summary>
    /// The decision for a Nixpacks release whose image DeployAt could not make sure has curl: off,
    /// with <paramref name="why"/>. Gating an image that may lack curl fails every release.
    /// </summary>
    public static ReleaseHealthGateDecision WithoutCurl(string why) => Off(why);

    private static ReleaseHealthGateDecision DecideOnNixpacks(DeployTargetConfig config, DeployableUnit unit, string? sentPort)
    {
        // A defaulted "/" or a path read off a framework's conventions is a guess, and a guess fails
        // every release of an app that does not serve it.
        if (TrustedPath(unit) is not { } path)
        {
            return Off(
                "DeployAt knows no path this app answers on; declare one (render.yaml healthCheckPath or "
                + "Settings) to gate releases.");
        }

        if (PortOf(sentPort, config, unit, build: null) is not { } port)
        {
            return Off(
                $"DeployAt knows the path GET {path.Value} ({path.Source}) but not the port this app listens "
                + "on, so Coolify would check the wrong one. Set the port in Settings to gate releases.");
        }

        return On(path, port, caveat: null);
    }

    private static bool BuildsFromTheUsersDockerfile(
        DeployTargetConfig config, ServerDockerfileResult? build, DeployableUnit unit, string? sentBuildPack) =>
        (IsPack(sentBuildPack, CoolifyBuildPackValues.Dockerfile)
         && unit.Build.Builder.Status is DetectionStatus.Detected or DetectionStatus.UserSet
         && unit.Build.Builder.Value == Builder.UserDockerfile)
        || (build is not null
            && (build.Outcome == DockerfileProvisionOutcome.UserOwned || config.BuildContextDirectory is null));

    /// <summary>Null when the unit names no path, so today's reason stands.</summary>
    private static ReleaseHealthGateDecision? DecideOnTheUsersDockerfile(
        DeployTargetConfig config, ServerDockerfileResult? build, DeployableUnit unit, string? sentPort)
    {
        var health = unit.Run.HealthPath;
        if (health.Status == DetectionStatus.UserSet && !string.IsNullOrWhiteSpace(health.Value))
        {
            var path = new TrustedHealthPath(health.Value!, "you set it in Settings");
            if (PortOf(sentPort, config, unit, build) is not { } port)
            {
                // Coolify's check goes out off, so a HEALTHCHECK the Dockerfile declares still gates the
                // release; saying "not health-gated" would be wrong for that image.
                var noPort = $"you set GET {path.Value} as the health path, but DeployAt knows no port this app "
                    + "listens on, so Coolify would check the wrong one. Set the port in Settings too.";
                return build?.Healthcheck == DockerfileHealthcheck.Declared
                    ? new ReleaseHealthGateDecision(
                        null,
                        OnTheDockerfilesHealthcheck(DockerfileHealthcheck.Declared).LogLine
                        + " Your health path is not used yet: " + noPort)
                    : Off(noPort);
            }

            return On(
                path,
                port,
                "Because this app builds from your own Dockerfile, your image must contain curl or wget for "
                + "Coolify to run this check."
                + (build?.Healthcheck == DockerfileHealthcheck.Declared
                    ? " Coolify's check replaces your Dockerfile's HEALTHCHECK (Coolify 4.5.1 and later)."
                    : string.Empty));
        }

        // A declared path cannot turn Coolify's check on (no one vouches for curl in the image), but
        // the Dockerfile's own HEALTHCHECK still gates the release; "not gated" would be wrong here.
        if (build?.Healthcheck == DockerfileHealthcheck.Declared)
        {
            return OnTheDockerfilesHealthcheck(build.Healthcheck);
        }

        if (DeclaredIn(health) is not null)
        {
            return Off(
                "it builds from your own Dockerfile: the path is declared, but DeployAt cannot tell whether "
                + "your image has curl or wget; set it as your health path in Settings to turn the check on.");
        }

        return null;
    }

    private sealed record TrustedHealthPath(string Value, string Source);

    /// <summary>A path the user set or the repository states outright; never one detection inferred.</summary>
    private static TrustedHealthPath? TrustedPath(DeployableUnit unit)
    {
        var health = unit.Run.HealthPath;
        if (string.IsNullOrWhiteSpace(health.Value))
        {
            return null;
        }

        if (health.Status == DetectionStatus.UserSet)
        {
            return new TrustedHealthPath(health.Value!, "you set it in Settings");
        }

        return DeclaredIn(health) is { } file ? new TrustedHealthPath(health.Value!, $"declared in {file}") : null;
    }

    /// <summary>The file that states the path, when a config file does (the explicit-config tier).</summary>
    private static string? DeclaredIn(DetectedValue<string> health) =>
        health.Status == DetectionStatus.Detected && !string.IsNullOrWhiteSpace(health.Value)
            ? (health.Evidence ?? []).FirstOrDefault(e => e.Tier >= EvidenceTiers.ExplicitConfig)?.Path
            : null;

    private static string? PortOf(string? sentPort, DeployTargetConfig config, DeployableUnit unit, ServerDockerfileResult? build)
    {
        if (!string.IsNullOrWhiteSpace(sentPort))
        {
            return sentPort.Trim();
        }

        if (!string.IsNullOrWhiteSpace(config.ExposedPort))
        {
            return config.ExposedPort.Trim();
        }

        var port = unit.Run.Port;
        if (port.Status is DetectionStatus.Detected or DetectionStatus.UserSet && port.Value > 0)
        {
            return port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return build is { ExposedPort: > 0 }
            ? build.ExposedPort.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
    }

    private static ReleaseHealthGateDecision On(TrustedHealthPath path, string port, string? caveat) =>
        new(
            new ApplicationHealthCheck(path.Value, port),
            $"Health-gated release: the current version keeps serving until GET {path.Value} ({path.Source}) "
            + $"on port {port} answers inside the new container. If it never does, the new version is "
            + "removed and the current one stays live." + (caveat is null ? string.Empty : " " + caveat));

    private static bool IsPack(string? sent, string pack) =>
        string.Equals(sent?.Trim(), pack, StringComparison.OrdinalIgnoreCase);

    private static ReleaseHealthGateDecision DecideOnDeployAtsImage(
        DeployTargetConfig config, ServerDockerfileResult? build, bool dockerfileStepFailed)
    {
        // Three different absences share a null build, and each used to be told to the user as the
        // third. Coolify keeps building whatever Dockerfile the target records, so a step that failed
        // or answered nothing on this deploy says nothing about whether the image is DeployAt's.
        if (build is null)
        {
            if (dockerfileStepFailed)
            {
                return Off(
                    "DeployAt's step that prepares this app's Dockerfile failed on this deploy, so it could "
                    + "not confirm what the image contains or a path the app answers on. The next deploy "
                    + "checks again.");
            }

            if (config.BuildContextDirectory is not null)
            {
                return Off(
                    "DeployAt could not confirm on this deploy that the app still builds from DeployAt's "
                    + "Dockerfile (the repository may not have been readable in full), so it cannot vouch "
                    + "for a path the app answers on. The next deploy checks again.");
            }

            return Off(
                "DeployAt did not generate the image this app builds from, so it knows no path the app "
                + "answers on and cannot tell whether the image can run a check.");
        }

        // BuildContextDirectory is what records that the target builds from DeployAt's Dockerfile. A
        // server whose scan found the user's Dockerfile elsewhere still has the provisioner write
        // DeployAt's beside the project -- but Coolify builds the user's, so what DeployAt put in its
        // own image says nothing about the one that runs.
        if (build.Outcome == DockerfileProvisionOutcome.UserOwned)
        {
            return OnTheDockerfilesHealthcheck(build.Healthcheck);
        }

        if (config.BuildContextDirectory is null)
        {
            // This path never reads the file Coolify builds, so "the next deploy checks again" would be
            // a promise repeated on every deploy; name the file that went unread instead.
            var unread = string.IsNullOrWhiteSpace(config.DockerfilePath)
                ? "the Dockerfile this target builds from"
                : $"the Dockerfile this target builds from ({config.DockerfilePath})";
            return Off(
                $"DeployAt did not read {unread}, so it cannot tell whether it declares a HEALTHCHECK; "
                + "set a health path in Settings to gate releases.");
        }

        if (string.IsNullOrWhiteSpace(build.HealthCheckPath))
        {
            return build.HealthEndpoint switch
            {
                HealthEndpointStatus.Unreadable => Off(
                    "DeployAt could not read the repository to confirm the health endpoint "
                    + $"(GET {GeneratedHealthEndpoint.Path}) on this deploy. The next deploy checks again."),
                HealthEndpointStatus.NotServedToTheCheck => Off(
                    $"the health endpoint is there, but the check could not get a 2xx or 3xx from it: "
                    + $"{build.HealthEndpointDetail ?? "the app would refuse the request"}."),
                _ => Off(
                    $"the app has no health endpoint DeployAt knows of. DeployAt's setup adds GET "
                    + $"{GeneratedHealthEndpoint.Path} ({GeneratedHealthEndpoint.ControllerFile}); once it is in "
                    + "the repository, the next deploy is gated on it.")
            };
        }

        var port = string.IsNullOrWhiteSpace(config.ExposedPort)
            ? build.ExposedPort.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : config.ExposedPort!;

        return new ReleaseHealthGateDecision(
            new ApplicationHealthCheck(build.HealthCheckPath!, port),
            $"Health-gated release: the current version keeps serving until GET {build.HealthCheckPath} "
            + $"on port {port} answers inside the new container. If it never does, the new version is "
            + "removed and the current one stays live.");
    }

    /// <summary>
    /// A user's own Dockerfile with no path the user set: Coolify's check stays off, and what gates the
    /// release is whatever the Dockerfile itself says about Docker's HEALTHCHECK.
    /// </summary>
    /// <remarks>
    /// Off rather than on for <see cref="DockerfileHealthcheck.Declared"/>: with Coolify's check off,
    /// Coolify waits for <c>docker inspect</c> to report the new container healthy and keeps the old one
    /// if it turns unhealthy; turned on, Coolify 4.5.1 and later run their own check instead of the
    /// user's.
    /// </remarks>
    private static ReleaseHealthGateDecision OnTheDockerfilesHealthcheck(DockerfileHealthcheck healthcheck) =>
        healthcheck switch
        {
            DockerfileHealthcheck.Declared => new ReleaseHealthGateDecision(
                null,
                "Health-gated release by your Dockerfile's HEALTHCHECK: Coolify's own check is off, so it "
                + "waits for Docker to report the new container healthy before replacing the current one; "
                + "if it never does, the current version stays live."),
            DockerfileHealthcheck.DisabledByNone => Off(
                "your Dockerfile turns its health check off (HEALTHCHECK NONE), and DeployAt cannot know which "
                + "path your app answers on or whether the image has curl or wget to check it. Declare a "
                + "HEALTHCHECK, or set a health path in Settings."),
            DockerfileHealthcheck.Absent => Off(
                "your Dockerfile declares no HEALTHCHECK (one inherited from a base image is not visible to "
                + "DeployAt); add one, or set a health path in Settings."),
            _ => Off(
                "DeployAt could not read your Dockerfile at the commit being built, so it cannot tell whether "
                + "it declares a HEALTHCHECK. The next deploy checks again.")
        };

    private static ReleaseHealthGateDecision Off(string reason) => new(null, NotGated + reason);
}

/// <summary>
/// The health endpoint DeployAt's setup PR adds to a .NET server, and how to tell whether a
/// repository has it.
/// </summary>
public static class GeneratedHealthEndpoint
{
    /// <summary>The route the generated <c>HealthController</c> serves.</summary>
    public const string Path = "/api/v1/health";

    /// <summary>Where the setup PR writes it, relative to the server's source directory.</summary>
    public const string ControllerFile = "Controllers/HealthController.cs";

    /// <summary>The host Coolify's check is sent to inside the container.</summary>
    public const string CheckHost = "127.0.0.1";

    // Comments are stripped before matching: a route mentioned in a comment, or an [Authorize] left
    // commented out, is not what the app serves.
    private static readonly Regex Comments = new(
        @"//[^\n]*|/\*.*?\*/", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex RouteAttribute = new(
        @"\[\s*(?:Route|HttpGet)\s*\(\s*""/?api/v1/(?:health|\[controller\])/?""\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AuthorizeAttribute = new(@"\[\s*Authorize\b", RegexOptions.CultureInvariant);

    private static readonly Regex AllowAnonymousAttribute = new(@"\[\s*AllowAnonymous\b", RegexOptions.CultureInvariant);

    private static readonly Regex AppWideSignIn = new(
        @"\bFallbackPolicy\s*=|\bSetFallbackPolicy\s*\(|\bMapControllers\s*\(\s*\)\s*\.\s*RequireAuthorization\s*\(",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Why the controller file would not answer the check with 2xx or 3xx; null when it would.
    /// </summary>
    /// <remarks>
    /// The route must be the attribute itself, not text somewhere in the file. A controller marked
    /// <c>[Authorize]</c> without <c>[AllowAnonymous]</c> answers the check with 401, and Coolify passes
    /// only 2xx and 3xx -- a release that could never go live.
    /// </remarks>
    public static string? WhyTheControllerRefuses(string controllerPath, string controllerSource)
    {
        var code = Comments.Replace(controllerSource, string.Empty);
        if (!RouteAttribute.IsMatch(code))
        {
            return $"{controllerPath} does not route GET {Path}";
        }

        return AuthorizeAttribute.IsMatch(code) && !AllowAnonymousAttribute.IsMatch(code)
            ? $"{controllerPath} requires sign-in ([Authorize] without [AllowAnonymous]), so the check gets 401"
            : null;
    }

    /// <summary>Whether the controller opts out of authorization, which an app-wide policy does not override.</summary>
    public static bool AllowsAnonymous(string controllerSource) =>
        AllowAnonymousAttribute.IsMatch(Comments.Replace(controllerSource, string.Empty));

    /// <summary>
    /// Why Program.cs would turn the check into a 401 for every endpoint; null when it would not.
    /// </summary>
    /// <remarks>
    /// An authorization fallback policy, or <c>MapControllers().RequireAuthorization()</c>, makes every
    /// endpoint without <c>[AllowAnonymous]</c> require sign-in -- the generated controller included.
    /// </remarks>
    public static string? WhyProgramRefuses(string programPath, string? programSource) =>
        programSource is not null && AppWideSignIn.IsMatch(Comments.Replace(programSource, string.Empty))
            ? $"{programPath} requires sign-in for every endpoint (an authorization fallback policy or "
              + "RequireAuthorization on the controllers), so the check gets 401"
            : null;

    /// <summary>
    /// The <c>AllowedHosts</c> an appsettings file sets, or null when it sets none.
    /// </summary>
    /// <exception cref="System.Text.Json.JsonException">The file is not JSON DeployAt can read.</exception>
    public static string? AllowedHosts(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return null;
        }

        using var document = System.Text.Json.JsonDocument.Parse(
            settingsJson,
            new System.Text.Json.JsonDocumentOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

        if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, "AllowedHosts", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }

    /// <summary>
    /// Whether ASP.NET Core's host filtering admits a request addressed to <see cref="CheckHost"/>.
    /// A list naming only the app's domains answers the check with 400.
    /// </summary>
    public static bool AdmitsTheCheck(string? allowedHosts) =>
        string.IsNullOrWhiteSpace(allowedHosts) ||
        allowedHosts
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(host => host == "*" || string.Equals(host, CheckHost, StringComparison.Ordinal));
}
