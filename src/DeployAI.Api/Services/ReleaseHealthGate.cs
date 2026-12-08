using System.Text.RegularExpressions;
using DeployAI.Core.Deployments;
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
/// missing client as unhealthy. A guess at either fails every deploy instead. So the gate is on only
/// for an image DeployAt generated and the target actually builds from, on a path DeployAt knows
/// exists; everything else is turned off and told why.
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
    public static ReleaseHealthGateDecision Decide(
        DeployTargetConfig config, ServerDockerfileResult? build, bool dockerfileStepFailed = false)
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
        if (build.Outcome == DockerfileProvisionOutcome.UserOwned || config.BuildContextDirectory is null)
        {
            return Off(
                "it builds from your own Dockerfile, and DeployAt cannot know which path your app "
                + "answers on or whether the image has curl or wget to check it. A HEALTHCHECK in your "
                + "Dockerfile is still used.");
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
