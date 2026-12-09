using System.Text.RegularExpressions;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Java;

/// <summary>What the Java detector concluded about one <c>pom.xml</c> or <c>build.gradle(.kts)</c> unit.</summary>
/// <param name="Role">What it deploys as; <c>null</c> when it does not deploy or could not be decided.</param>
/// <param name="Framework">The framework slug (<c>spring-boot</c>, <c>java</c>) with what named it.</param>
/// <param name="RuntimeVersion">The Java release the build pins.</param>
/// <param name="InstallCommand">Not applicable: Maven and Gradle download dependencies as part of the build.</param>
/// <param name="BuildCommand">The package build, through the wrapper when one is committed.</param>
/// <param name="StartCommand">The jar the build produces, run with <c>java -jar</c>.</param>
/// <param name="Port">8080, Spring Boot's own default.</param>
/// <param name="HealthPath">Actuator's <c>/actuator/health</c> when the actuator starter is a dependency, as Defaulted.</param>
/// <param name="ReleaseCommand">
/// Not applicable when Flyway or Liquibase is a dependency (Spring Boot runs it at startup); <c>null</c>
/// otherwise, so a declaration or the pipeline's "nothing declares one" stands.
/// </param>
/// <param name="Confidence">How sure the role is: 0 when the role is a placeholder for <paramref name="Question"/>.</param>
/// <param name="Question">A role question for a plain Gradle <c>application</c>, which may or may not serve HTTP.</param>
/// <param name="NotDeployedKind">What the unit is when it serves nothing.</param>
/// <param name="NotDeployedReason">Why it does not deploy, in words a user can read.</param>
/// <param name="Undecided">
/// Why the unit is neither deployed nor called something else: its build file could not be read or
/// parsed (the map's own reason, word for word, for a read failure), or it is one module of a multi-module
/// build DeployAt cannot build on its own.
/// </param>
internal sealed record JavaUnitDetection(
    UnitRole? Role,
    DetectedValue<string> Framework,
    DetectedValue<string> RuntimeVersion,
    DetectedValue<string> InstallCommand,
    DetectedValue<string> BuildCommand,
    DetectedValue<string> StartCommand,
    DetectedValue<int> Port,
    DetectedValue<string> HealthPath,
    DetectedValue<string>? ReleaseCommand,
    double Confidence,
    Ambiguity? Question = null,
    UnitKind? NotDeployedKind = null,
    string? NotDeployedReason = null,
    string? Undecided = null);

/// <summary>
/// The Java detector (plan item 2.13; doc 14 Phase 2): single-module Spring Boot apps on Maven and Gradle,
/// a Gradle <c>application</c> whose role is a question, and libraries and parent builds that serve
/// nothing. Pure: reads only the snapshot — the unit's build file, the <c>settings.gradle*</c> beside or
/// above it, a parent <c>pom.xml</c> it names, and from the tree listing <c>mvnw</c> and <c>gradlew</c>.
/// </summary>
/// <remarks>
/// <para>
/// Before this <c>pom.xml</c> and <c>build.gradle</c> were never read: a Spring Boot repository planned
/// nothing, without even "DeployAt cannot detect Java".
/// </para>
/// <para>
/// A Java server builds on Nixpacks' Java provider. That behaviour is the provider's and has not been
/// watched on Coolify yet, so the builder, build and start are <see cref="DetectionStatus.Defaulted"/>:
/// nothing here is sent to Coolify in place of what Nixpacks does itself.
/// </para>
/// <para>
/// A multi-module build is never deployed wrong: building one module needs the parent's reactor (Maven) or
/// the settings' project graph (Gradle), which a Nixpacks build of the module's own directory does not
/// have. The parent says what it is; each module stays undecided with why.
/// </para>
/// </remarks>
internal static class JavaUnitDetector
{
    /// <summary>The detector name on every <see cref="Evidence"/> this detector writes.</summary>
    public const string Detector = "java-detector";

    internal const string SpringBoot = "spring-boot";

    internal const string PlainJava = "java";

    internal const string MavenWrapperBuild = "./mvnw -DskipTests package";

    internal const string MavenBuild = "mvn -DskipTests package";

    internal const string GradleWrapperBuild = "./gradlew build -x test";

    internal const string GradleBuild = "gradle build -x test";

    /// <summary>
    /// The jar Maven packages. The form that would carry the routed port, <c>java -Dserver.port=$PORT -jar …</c>,
    /// is refused by Coolify's API (a <c>$</c> outside single quotes, <c>CoolifyCommandRules</c>), so the
    /// start is the plain one and only ever <see cref="DetectionStatus.Defaulted"/>.
    /// </summary>
    internal const string MavenStart = "java -jar target/*.jar";

    /// <summary>The jar Gradle's <c>bootJar</c> writes; Defaulted for the same reason as <see cref="MavenStart"/>.</summary>
    internal const string GradleStart = "java -jar build/libs/*.jar";

    internal const int SpringPort = 8080;

    internal const string ActuatorHealth = "/actuator/health";

    internal const string ParentBuildReason = "the parent build of a multi-module project";

    internal const string ModuleReason = "DeployAt cannot build one module of a multi-module JVM build yet";

    internal const string WorkerReason = "a Spring Boot app with no web starter serves no HTTP";

    internal const string MigrationsAtStartup = "Spring Boot runs Flyway or Liquibase itself at startup";

    /// <summary>Starters that bring an embedded web server with them.</summary>
    private static readonly string[] WebStarters =
    [
        "spring-boot-starter-web", "spring-boot-starter-webflux", "spring-boot-starter-jersey",
        "spring-boot-starter-websocket", "spring-boot-starter-data-rest",
    ];

    private const string Actuator = "spring-boot-starter-actuator";

    private static readonly string[] GradleSettingsFiles = ["settings.gradle", "settings.gradle.kts"];

    private static readonly Regex GradleSpringBootPlugin = new(
        """(?:\bid\s*\(?\s*|\bplugin\s*[:=]\s*)["']org\.springframework\.boot["']""", RegexOptions.CultureInvariant);

    private static readonly Regex GradleApplicationPlugin = new(
        """(?:\bid\s*\(?\s*|\bplugin\s*[:=]\s*)["']application["']|^\s*application\s*$""",
        RegexOptions.CultureInvariant | RegexOptions.Multiline);

    // include 'api', ':core' — include(":api", ":web") — never includeBuild, which composes a separate build.
    private static readonly Regex GradleInclude = new(
        """\binclude\b\s*\(?((?:\s*["'][^"']+["']\s*,?)+)""", RegexOptions.CultureInvariant);

    private static readonly Regex Quoted = new("""["']([^"']+)["']""", RegexOptions.CultureInvariant);

    private static readonly Regex[] GradleJavaVersions =
    [
        new(@"JavaLanguageVersion\.of\(\s*(\d+)\s*\)", RegexOptions.CultureInvariant),
        new(@"\bjvmToolchain\(\s*(\d+)\s*\)", RegexOptions.CultureInvariant),
        new("""\bsourceCompatibility\s*=\s*(?:JavaVersion\.VERSION_)?["']?(\d+(?:[._]\d+)?)""", RegexOptions.CultureInvariant),
    ];

    private static readonly Regex BlockComment = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex LineComment = new(@"(?<!:)//[^\n]*", RegexOptions.CultureInvariant);

    /// <summary>Detects <paramref name="unit"/>, a directory holding a Maven or Gradle build file.</summary>
    public static JavaUnitDetection Detect(Unit unit, RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (!snapshot.TryReadText(unit.ManifestPath, out var text))
            return Undecided(SnapshotManifests.UnreadReason(snapshot, unit.ManifestPath));

        return RepositoryPath.FileName(unit.ManifestPath) == "pom.xml"
            ? Maven(unit, snapshot, text)
            : Gradle(unit, snapshot, text);
    }

    // ---- Maven ------------------------------------------------------------------------------------

    private static JavaUnitDetection Maven(Unit unit, RepositorySnapshot snapshot, string text)
    {
        var root = unit.AppRoot;
        var manifest = unit.ManifestPath;
        if (PomFile.Parse(text) is not { } pom)
            return Undecided($"Could not parse '{manifest}' as XML, so the Java app at {Label(root)} is neither deployed nor called a library.");

        if (pom.Modules.Count > 0 || string.Equals(pom.Packaging, "pom", StringComparison.Ordinal))
            return NotDeployed(UnitKind.Tooling, ParentBuildReason);

        if (MavenParentInRepository(snapshot, root, manifest, pom) is { } parent)
            return Undecided($"the Java app at {Label(root)} is a module of the Maven build at {parent}: {ModuleReason}, so it is not deployed");

        var artifacts = pom.Dependencies.Select(d => d.ArtifactId).ToHashSet(StringComparer.Ordinal);
        var springFact = pom.Parent is { ArtifactId: "spring-boot-starter-parent" }
            ? "the pom's parent is spring-boot-starter-parent"
            : pom.Plugins.Contains("spring-boot-maven-plugin")
                ? "the pom builds with spring-boot-maven-plugin"
                : pom.Dependencies.FirstOrDefault(d => d.GroupId == "org.springframework.boot" || d.ArtifactId.StartsWith("spring-boot-starter", StringComparison.Ordinal)) is { } dependency
                    ? $"the pom depends on {dependency.ArtifactId}"
                    : null;
        if (springFact is null)
            return NotDeployed(UnitKind.Library,
                "a Java library on Maven: no Spring Boot, so nothing here runs as a server DeployAt knows how to start");

        var framework = DetectedValue<string>.Detected(SpringBoot, 0.9,
            new Evidence(manifest, springFact, Detector, EvidenceTiers.OwnManifest));
        var runtime = MavenRuntime(manifest, pom);
        var wrapper = At(root, "mvnw");
        var build = SnapshotManifests.FileExists(snapshot, wrapper)
            ? DetectedValue<string>.Defaulted(MavenWrapperBuild, "the repository commits the Maven wrapper; Nixpacks' Java provider packages the jar with it",
                new Evidence(wrapper, "mvnw is the Maven wrapper", Detector, EvidenceTiers.ConfigFileOnly))
            : DetectedValue<string>.Defaulted(MavenBuild, "no Maven wrapper is committed; Nixpacks' Java provider packages the jar with Maven");

        return Spring(
            framework,
            runtime,
            build,
            DetectedValue<string>.Defaulted(MavenStart, StartReason("target"), framework.Evidence?.ToArray() ?? []),
            WebStarters.FirstOrDefault(artifacts.Contains),
            artifacts.Contains(Actuator),
            artifacts.Any(a => a.Contains("flyway", StringComparison.Ordinal) || a.Contains("liquibase", StringComparison.Ordinal)),
            manifest);
    }

    private static DetectedValue<string> MavenRuntime(string manifest, PomFile pom)
    {
        foreach (var property in new[] { "java.version", "maven.compiler.release" })
        {
            if (pom.Properties.TryGetValue(property, out var value) && value.Length > 0 && !value.Contains("${", StringComparison.Ordinal))
                return DetectedValue<string>.Detected(value, 0.9,
                    new Evidence(manifest, $"the pom's {property} property is {value}", Detector, EvidenceTiers.OwnManifest));
        }

        return DetectedValue<string>.NotApplicable(
            "nothing pins a Java version (java.version or maven.compiler.release in the pom), so the builder chooses one");
    }

    /// <summary>
    /// The repository path of the parent pom <paramref name="pom"/> inherits from, when it is in the
    /// repository; <c>null</c> for a parent fetched from a repository (Spring Initializr's
    /// <c>&lt;relativePath/&gt;</c>) or none. A parent pom that was read and names another artifact is not
    /// this pom's parent.
    /// </summary>
    private static string? MavenParentInRepository(RepositorySnapshot snapshot, string root, string manifest, PomFile pom)
    {
        if (pom.Parent is not { } parent || parent.RelativePath is "")
            return null;
        if (SnapshotManifests.ResolveLocalDirectory(root, parent.RelativePath ?? "../pom.xml") is not { } resolved)
            return null;

        var path = resolved.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? resolved : At(resolved, "pom.xml");
        if (path == manifest || !SnapshotManifests.FileExists(snapshot, path))
            return null;
        if (snapshot.TryReadText(path, out var text) && PomFile.Parse(text)?.ArtifactId is { } artifactId
            && parent.ArtifactId is { } named && !string.Equals(artifactId, named, StringComparison.Ordinal))
            return null;
        return path;
    }

    // ---- Gradle -----------------------------------------------------------------------------------

    private static JavaUnitDetection Gradle(Unit unit, RepositorySnapshot snapshot, string text)
    {
        var root = unit.AppRoot;
        var manifest = unit.ManifestPath;
        var script = StripComments(text);

        if (GradleBuildPosition(snapshot, root) is { } position)
            return position;

        var spring = GradleSpringBootPlugin.IsMatch(script);
        var application = !spring && GradleApplicationPlugin.IsMatch(script);
        if (!spring && !application)
            return NotDeployed(UnitKind.Library,
                "a Java library on Gradle: no Spring Boot or application plugin, so nothing here runs as a server DeployAt knows how to start");

        var runtime = GradleRuntime(manifest, script);
        var wrapper = At(root, "gradlew");
        var build = SnapshotManifests.FileExists(snapshot, wrapper)
            ? DetectedValue<string>.Defaulted(GradleWrapperBuild, "the repository commits the Gradle wrapper; Nixpacks' Java provider builds the jar with it",
                new Evidence(wrapper, "gradlew is the Gradle wrapper", Detector, EvidenceTiers.ConfigFileOnly))
            : DetectedValue<string>.Defaulted(GradleBuild, "no Gradle wrapper is committed; Nixpacks' Java provider builds the jar with Gradle");
        var start = DetectedValue<string>.Defaulted(GradleStart, StartReason("build/libs"),
            new Evidence(manifest, "the Gradle build writes its jar to build/libs", Detector, EvidenceTiers.OwnManifest));

        if (application)
            return PlainApplication(root, manifest, runtime, build, start);

        var framework = DetectedValue<string>.Detected(SpringBoot, 0.9,
            new Evidence(manifest, "the build applies the org.springframework.boot plugin", Detector, EvidenceTiers.OwnManifest));
        return Spring(
            framework,
            runtime,
            build,
            start with { Evidence = framework.Evidence },
            WebStarters.FirstOrDefault(s => Regex.IsMatch(script, Regex.Escape(s) + @"(?![\w-])")),
            script.Contains(Actuator, StringComparison.Ordinal),
            script.Contains("flyway", StringComparison.Ordinal) || script.Contains("liquibase", StringComparison.Ordinal),
            manifest);
    }

    /// <summary>
    /// Where the Gradle build at <paramref name="root"/> sits: <c>null</c> when it is a single-project build
    /// of its own; the parent build when its own settings include subprojects; undecided when the nearest
    /// settings above it lists it as a subproject, or could not be read to say.
    /// </summary>
    private static JavaUnitDetection? GradleBuildPosition(RepositorySnapshot snapshot, string root)
    {
        for (string? directory = root; directory is not null; directory = RepositoryPath.Parent(directory))
        {
            var settings = GradleSettingsFiles.Select(f => At(directory, f)).FirstOrDefault(p => SnapshotManifests.FileExists(snapshot, p));
            if (settings is null)
            {
                if (directory.Length == 0)
                    break;
                continue;
            }

            if (!snapshot.TryReadText(settings, out var text))
                return Undecided(
                    $"Could not read '{settings}', so whether the Java app at {Label(root)} is one module of a multi-module Gradle build is unknown; it is not deployed");

            var includes = Includes(StripComments(text));
            if (directory == root)
                return includes.Count > 0 ? NotDeployed(UnitKind.Tooling, ParentBuildReason) : null;

            // The nearest settings above defines the build this directory belongs to, as Gradle's own search does.
            return includes.Contains(RepositoryPath.RelativeTo(root, directory) ?? root)
                ? Undecided($"the Java app at {Label(root)} is a subproject of the Gradle build at {settings}: {ModuleReason}, so it is not deployed")
                : null;
        }

        return null;
    }

    private static HashSet<string> Includes(string settings) =>
        GradleInclude.Matches(settings)
            .SelectMany(m => Quoted.Matches(m.Groups[1].Value))
            .Select(q => q.Groups[1].Value.TrimStart(':').Replace(':', '/'))
            .Where(p => p.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    private static DetectedValue<string> GradleRuntime(string manifest, string script)
    {
        foreach (var pattern in GradleJavaVersions)
        {
            if (pattern.Match(script) is { Success: true } match)
            {
                var version = match.Groups[1].Value.Replace('_', '.');
                return DetectedValue<string>.Detected(version, 0.9,
                    new Evidence(manifest, $"the Gradle build targets Java {version}", Detector, EvidenceTiers.OwnManifest));
            }
        }

        return DetectedValue<string>.NotApplicable(
            "nothing pins a Java version (a toolchain or sourceCompatibility in the Gradle build), so the builder chooses one");
    }

    /// <summary>
    /// A Gradle <c>application</c> with no Spring Boot: a <c>main</c> that may serve HTTP, consume a queue, or
    /// run once. Deployed as a placeholder at confidence 0 so the role question has a unit to answer for.
    /// </summary>
    private static JavaUnitDetection PlainApplication(
        string root, string manifest, DetectedValue<string> runtime, DetectedValue<string> build, DetectedValue<string> start)
    {
        var reason = $"the Gradle build at {Label(root)} applies the application plugin with no Spring Boot, so whether it serves HTTP is unknown";
        var evidence = new Evidence(manifest, "the build applies the application plugin", Detector, EvidenceTiers.OwnManifest);
        return new JavaUnitDetection(
            UnitRole.Server,
            DetectedValue<string>.Detected(PlainJava, 0.7, evidence),
            runtime,
            NoInstall,
            build,
            start,
            DetectedValue<int>.Defaulted(SpringPort, "a plain Java application's port is its own code's choice; 8080 stands until the role is answered"),
            DetectedValue<string>.NotApplicable("DeployAt knows no health endpoint for a plain Java application"),
            null,
            0,
            new Ambiguity(SpecOverrideFields.Role, root,
                [DeploymentPartRoles.Server, nameof(UnitRole.Worker).ToLowerInvariant(), nameof(UnitRole.Job).ToLowerInvariant()],
                reason));
    }

    // ---- Spring Boot ------------------------------------------------------------------------------

    private static JavaUnitDetection Spring(
        DetectedValue<string> framework,
        DetectedValue<string> runtime,
        DetectedValue<string> build,
        DetectedValue<string> start,
        string? webStarter,
        bool actuator,
        bool migrations,
        string manifest)
    {
        var release = migrations
            ? DetectedValue<string>.NotApplicable(MigrationsAtStartup + ", so no separate release command runs")
            : null;

        if (webStarter is null)
        {
            var why = $"{WorkerReason}: no spring-boot-starter-web or -webflux in its dependencies";
            return new JavaUnitDetection(
                UnitRole.Worker, framework, runtime, NoInstall, build, start,
                DetectedValue<int>.NotApplicable(why),
                DetectedValue<string>.NotApplicable(why),
                release,
                framework.Confidence);
        }

        var health = actuator
            ? DetectedValue<string>.Defaulted(ActuatorHealth,
                "Spring Boot Actuator serves /actuator/health; Defaulted, so a deploy's health gate waits only on a path the repository declares or the user sets",
                new Evidence(manifest, $"the build depends on {Actuator}", Detector, EvidenceTiers.OwnManifest))
            : DetectedValue<string>.NotApplicable($"no {Actuator} dependency, so DeployAt knows no health endpoint for this app");

        return new JavaUnitDetection(
            UnitRole.Server,
            framework with
            {
                Evidence = [.. framework.Evidence ?? [], new Evidence(manifest, $"the build depends on {webStarter}", Detector, EvidenceTiers.OwnManifest)],
            },
            runtime,
            NoInstall,
            build,
            start,
            DetectedValue<int>.Defaulted(SpringPort,
                "Spring Boot listens on 8080 unless server.port or SERVER_PORT says otherwise. It does not read the PORT DeployAI sets, "
                + "and the start that would pass it (-Dserver.port=$PORT) cannot be sent to Coolify, which refuses a '$' in a start command, so the port stays 8080"),
            health,
            release,
            framework.Confidence);
    }

    private static string StartReason(string directory) =>
        $"the jar the build writes to {directory}; Nixpacks' Java provider starts it itself, and this is what it runs";

    private static DetectedValue<string> NoInstall { get; } =
        DetectedValue<string>.NotApplicable("the build downloads the dependencies itself; there is no separate install");

    // ---- Helpers ----------------------------------------------------------------------------------

    private static string StripComments(string text) =>
        LineComment.Replace(BlockComment.Replace(text.Replace("\r", "", StringComparison.Ordinal), " "), "");

    private static string At(string root, string relative) => RepositoryPath.Combine(root, relative)!;

    private static string Label(string root) => string.IsNullOrEmpty(root) ? "the repository root" : $"'{root}'";

    private static JavaUnitDetection NotDeployed(UnitKind kind, string reason) =>
        Undecided(null) with { NotDeployedKind = kind, NotDeployedReason = reason };

    private static JavaUnitDetection Undecided(string? why) =>
        new(null,
            DetectedValue<string>.NotApplicable("no Spring Boot app or Java application DeployAI recognises"),
            DetectedValue<string>.NotApplicable("nothing to run"),
            DetectedValue<string>.NotApplicable("nothing to install"),
            DetectedValue<string>.NotApplicable("nothing to build"),
            DetectedValue<string>.NotApplicable("nothing to start"),
            DetectedValue<int>.NotApplicable("nothing listens"),
            DetectedValue<string>.NotApplicable("nothing serves HTTP"),
            null,
            0,
            Undecided: why);
}
