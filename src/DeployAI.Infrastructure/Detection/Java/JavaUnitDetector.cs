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
/// <param name="BuildsFromRoot">
/// Set for a module of a multi-module build (plan item 2.27): why it builds from the build's root, which
/// settles the Nixpacks builder so the config sync sends base directory, build and start.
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
    string? Undecided = null,
    Evidence? BuildsFromRoot = null);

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
/// A module of a multi-module build (plan item 2.27) needs the parent's reactor (Maven) or the settings'
/// project graph (Gradle), which a Nixpacks build of the module's own directory does not have. So it builds
/// from the root <see cref="JvmWorkspaceMapper"/> found, with a build command that selects the module, and
/// runs the jar by its literal name — never <c>*.jar</c>, which also matches Gradle's <c>-plain.jar</c>,
/// a jar with no main class. Those commands are Detected, not Defaulted: Nixpacks'
/// own build at the root would package every module and start none of them. A module DeployAt cannot place
/// in its build — its parent unread, or a parent that is not the aggregator listing it — stays undecided.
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

    /// <summary>
    /// A module whose parent build is not an aggregator listing it (plan item 2.27 builds those from the
    /// root): DeployAt has no root to build it from.
    /// </summary>
    internal const string ModuleReason = "its parent build does not list it as a module, so DeployAt has no root to build it from";

    internal const string SpringBootMavenPlugin = "spring-boot-maven-plugin";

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

    // version = '0.3.1' / version = "0.3.1" — a literal only: "$x", a property, or a call names no jar.
    private static readonly Regex GradleVersion = new(
        """^\s*(?:project\.)?version\s*=\s*["']([^"'$\s]+)["']\s*$""", RegexOptions.CultureInvariant | RegexOptions.Multiline);

    private static readonly Regex GradleSharedBlock = new(@"\b(?:allprojects|subprojects)\s*\{", RegexOptions.CultureInvariant);

    private static readonly Regex GradleArchiveOverride = new(
        @"\b(?:archiveFileName|archiveBaseName|archiveVersion|archiveClassifier|archivesBaseName|archivesName)\b", RegexOptions.CultureInvariant);

    /// <summary>
    /// The characters Coolify's API accepts in an unquoted command word (<c>CoolifyCommandRules</c> in the
    /// Coolify provider, which Infrastructure cannot reference). A jar name outside it is refused with a 422 at
    /// deploy time, so the start is Inconclusive instead.
    /// </summary>
    private static readonly Regex CoolifyAcceptedCommand = new(
        @"^[a-zA-Z0-9._\-/=:@,+\[\]{}#%^~*?! ]+$", RegexOptions.CultureInvariant);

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

        var workspace = unit.WorkspaceRootPath is { } workspaceRoot && workspaceRoot != unit.AppRoot
            ? JvmWorkspaceMapper.Read(snapshot, workspaceRoot)
            : null;
        if (workspace is { Missing.Count: > 0 })
            // The mapper already said which module and whether it is absent or unseen; this only names the unit.
            return Undecided($"the Java app at {Label(unit.AppRoot)} is a module of the build at '{workspace.Manifest}', which lists a module "
                             + "DeployAt could not find, so it is not deployed");

        return RepositoryPath.FileName(unit.ManifestPath) == "pom.xml"
            ? Maven(unit, snapshot, text, workspace)
            : Gradle(unit, snapshot, text, workspace);
    }

    // ---- Maven ------------------------------------------------------------------------------------

    private static JavaUnitDetection Maven(Unit unit, RepositorySnapshot snapshot, string text, JvmWorkspace? workspace)
    {
        var root = unit.AppRoot;
        var manifest = unit.ManifestPath;
        if (PomFile.Parse(text) is not { } pom)
            return Undecided($"Could not parse '{manifest}' as XML, so the Java app at {Label(root)} is neither deployed nor called a library.");

        if (pom.Modules.Count > 0 || string.Equals(pom.Packaging, "pom", StringComparison.Ordinal))
            return NotDeployed(UnitKind.Tooling, ParentBuildReason);

        if (workspace is null && MavenParentInRepository(snapshot, root, manifest, pom) is { } parent)
            return snapshot.TryReadText(parent, out _)
                ? Undecided($"the Java app at {Label(root)} is a module of the Maven build at {parent}: {ModuleReason}, so it is not deployed")
                : Undecided($"Could not read '{parent}', the parent pom of the Java app at {Label(root)}, so which multi-module build it belongs to is unknown; it is not deployed");

        var artifacts = pom.Dependencies.Select(d => d.ArtifactId).ToHashSet(StringComparer.Ordinal);
        var springFact = pom.Parent is { ArtifactId: "spring-boot-starter-parent" }
            ? "the pom's parent is spring-boot-starter-parent"
            : pom.Plugins.Contains(SpringBootMavenPlugin)
                ? "the pom builds with spring-boot-maven-plugin"
                : pom.Dependencies.FirstOrDefault(d => d.GroupId == "org.springframework.boot" || d.ArtifactId.StartsWith("spring-boot-starter", StringComparison.Ordinal)) is { } dependency
                    ? $"the pom depends on {dependency.ArtifactId}"
                    : null;
        if (springFact is null)
            return NotDeployed(UnitKind.Library,
                "a Java library on Maven: no Spring Boot, so nothing here runs as a server DeployAt knows how to start");

        var framework = DetectedValue<string>.Detected(SpringBoot, 0.9,
            new Evidence(manifest, springFact, Detector, EvidenceTiers.OwnManifest));
        var webStarter = WebStarters.FirstOrDefault(artifacts.Contains);
        var actuator = artifacts.Contains(Actuator);
        var migrations = artifacts.Any(a => a.Contains("flyway", StringComparison.Ordinal) || a.Contains("liquibase", StringComparison.Ordinal));

        if (workspace is not null)
            return MavenModule(unit, snapshot, pom, workspace, framework, webStarter, actuator, migrations);

        var runtime = MavenRuntime((manifest, pom));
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
            webStarter,
            actuator,
            migrations,
            manifest);
    }

    /// <summary>
    /// A Spring Boot module of a Maven reactor (plan item 2.27), built from the root with <c>-pl &lt;module&gt; -am</c>
    /// so the modules it depends on build first, and started from the jar its artifactId and version name.
    /// </summary>
    private static JavaUnitDetection MavenModule(
        Unit unit, RepositorySnapshot snapshot, PomFile pom, JvmWorkspace workspace, DetectedValue<string> framework,
        string? webStarter, bool actuator, bool migrations)
    {
        var manifest = unit.ManifestPath;
        var module = RepositoryPath.RelativeTo(unit.AppRoot, workspace.Root) ?? unit.AppRoot;
        var rootPom = snapshot.TryReadText(workspace.Manifest, out var rootText) ? PomFile.Parse(rootText) : null;
        var listed = new Evidence(workspace.Manifest, $"the aggregator pom builds module {module}", Detector, EvidenceTiers.ExplicitConfig);

        // A shared module that depends on a Spring starter (data-jpa, validation) is a library, not an app:
        // without the Boot plugin its jar has no main class, and a "worker" started from it crash-loops.
        if (!pom.Plugins.Contains(SpringBootMavenPlugin) && rootPom?.Plugins.Contains(SpringBootMavenPlugin) != true)
            return NotDeployed(UnitKind.Library,
                $"a Spring library module of the Maven build at '{workspace.Manifest}': nothing applies {SpringBootMavenPlugin} to it, so it packages no runnable jar");

        Evidence? starterEvidence = null;
        if (webStarter is null)
        {
            var reached = MavenSiblingStarter(snapshot, workspace, manifest, pom);
            if (reached.Unread is { } unread)
                return Undecided($"Could not read '{unread}', a module of the Maven build at '{workspace.Manifest}' that the Java app at {Label(unit.AppRoot)} "
                                 + "may depend on, so whether it serves HTTP is unknown; it is not deployed");
            if (reached.Starter is { } starter)
            {
                webStarter = starter;
                starterEvidence = new Evidence(reached.From!, $"{module} depends on this module, which depends on {starter}", Detector, EvidenceTiers.OwnManifest);
            }
        }

        // The root's plugins reach every module, the shared libraries too: a module with no plugin of its own and
        // no web starter is as likely a library as a worker, and a worker started from a library crash-loops.
        if (webStarter is null && !pom.Plugins.Contains(SpringBootMavenPlugin))
            return Undecided($"the Java app at {Label(unit.AppRoot)} gets {SpringBootMavenPlugin} only from the root build at '{workspace.Manifest}', "
                             + "which applies it to every module, and has no web starter, so whether it is an app or a shared library is unknown; it is not deployed");

        var wrapper = At(workspace.Root, "mvnw");
        var hasWrapper = SnapshotManifests.FileExists(snapshot, wrapper);
        var build = Settled(
            $"{(hasWrapper ? "./mvnw" : "mvn")} -pl {module} -am -DskipTests package",
            hasWrapper
                ? [listed, new Evidence(wrapper, "mvnw is the Maven wrapper", Detector, EvidenceTiers.ConfigFileOnly)]
                : [listed]);

        var start = MavenModuleJar(manifest, module, pom) is { } jar
            ? Settled($"java -jar {jar.Path}", [new Evidence(manifest, jar.Fact, Detector, EvidenceTiers.OwnManifest)])
            : DetectedValue<string>.Inconclusive(MavenModuleJarUnknown(module, pom));

        var runtime = rootPom is null ? MavenRuntime((manifest, pom)) : MavenRuntime((manifest, pom), (workspace.Manifest, rootPom));
        return Spring(framework, runtime, build, start, webStarter, actuator, migrations, manifest, starterEvidence) with { BuildsFromRoot = listed };
    }

    /// <summary>
    /// A web starter the module reaches through the sibling modules it depends on, followed transitively:
    /// <c>api → web-common → spring-boot-starter-web</c> serves HTTP as surely as a direct dependency.
    /// <c>Unread</c> names a sibling that could not be read — it may be the one that brings the starter.
    /// </summary>
    private static (string? Starter, string? From, string? Unread) MavenSiblingStarter(
        RepositorySnapshot snapshot, JvmWorkspace workspace, string manifest, PomFile pom)
    {
        var siblings = new Dictionary<string, (string Manifest, PomFile Pom)>(StringComparer.Ordinal);
        string? unread = null;
        foreach (var member in workspace.Members.Where(m => m.Manifest != manifest && RepositoryPath.FileName(m.Manifest) == "pom.xml"))
        {
            if (!snapshot.TryReadText(member.Manifest, out var text) || PomFile.Parse(text) is not { } sibling)
                unread ??= member.Manifest;
            else if (sibling.ArtifactId is { } artifactId)
                siblings.TryAdd(artifactId, (member.Manifest, sibling));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<PomFile>([pom]);
        while (queue.Count > 0)
        {
            foreach (var dependency in queue.Dequeue().Dependencies)
            {
                if (!siblings.TryGetValue(dependency.ArtifactId, out var sibling) || !seen.Add(dependency.ArtifactId))
                    continue;
                if (WebStarters.FirstOrDefault(sibling.Pom.Dependencies.Select(d => d.ArtifactId).Contains) is { } starter)
                    return (starter, sibling.Manifest, null);
                queue.Enqueue(sibling.Pom);
            }
        }

        return (null, null, unread);
    }

    /// <summary>The jar <c>package</c> writes for a module, when the pom names it literally.</summary>
    private static (string Path, string Fact)? MavenModuleJar(string manifest, string module, PomFile pom)
    {
        if (pom.Packaging is { } packaging && packaging != "jar")
            return null;
        if (pom.FinalName is { } finalName)
            return IsLiteral(finalName) ? ($"{module}/target/{finalName}.jar", $"the pom's finalName is {finalName}") : null;

        var version = pom.Version ?? pom.Parent?.Version;
        if (pom.ArtifactId is not { } artifactId || version is null || !IsLiteral(version) || !IsLiteral(artifactId))
            return null;
        return ($"{module}/target/{artifactId}-{version}.jar",
            $"the module's artifactId is {artifactId} and its version {version}{(pom.Version is null ? ", inherited from its parent" : "")}");
    }

    private static string MavenModuleJarUnknown(string module, PomFile pom)
    {
        var prefix = $"the name of the jar the module {module} packages is not written in the repository";
        if (pom.Packaging is { } packaging && packaging != "jar")
            return $"{prefix}: its packaging is {packaging}, not jar";
        if (pom.FinalName is { } finalName)
            return $"{prefix}: its finalName is {finalName}";
        var version = pom.Version ?? pom.Parent?.Version;
        return version is null
            ? $"{prefix}: neither the module nor its <parent> declares a version"
            : $"{prefix}: its version is {version}, a property Maven resolves at build time";
    }

    private static DetectedValue<string> MavenRuntime(params (string Manifest, PomFile Pom)[] poms)
    {
        foreach (var (manifest, pom) in poms)
        {
            foreach (var property in new[] { "java.version", "maven.compiler.release" })
            {
                if (pom.Properties.TryGetValue(property, out var value) && value.Length > 0 && !value.Contains("${", StringComparison.Ordinal))
                    return DetectedValue<string>.Detected(value, 0.9,
                        new Evidence(manifest, $"the pom's {property} property is {value}", Detector, EvidenceTiers.OwnManifest));
            }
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

    private static JavaUnitDetection Gradle(Unit unit, RepositorySnapshot snapshot, string text, JvmWorkspace? workspace)
    {
        var root = unit.AppRoot;
        var manifest = unit.ManifestPath;
        var script = StripComments(text);

        if (workspace is null && GradleBuildPosition(snapshot, root) is { } position)
            return position;

        // Boot applied in the root's allprojects/subprojects reaches this subproject as surely as its own plugins block.
        var shared = workspace?.RootBuildFile is { } rootBuild && snapshot.TryReadText(rootBuild, out var rootText)
            ? string.Join('\n', SharedBlocks(StripComments(rootText)))
            : "";
        var spring = GradleSpringBootPlugin.IsMatch(script) || GradleSpringBootPlugin.IsMatch(shared);
        var application = !spring && (GradleApplicationPlugin.IsMatch(script) || GradleApplicationPlugin.IsMatch(shared));
        if (!spring && !application)
            return NotDeployed(UnitKind.Library,
                "a Java library on Gradle: no Spring Boot or application plugin, so nothing here runs as a server DeployAt knows how to start");

        if (workspace is not null)
        {
            // A plain application subproject builds with installDist and starts from a generated script whose
            // name DeployAt has not verified; it is not deployed on a guess.
            if (application)
                return Undecided($"the Java app at {Label(root)} is a plain Gradle application in the multi-module build at '{workspace.Manifest}': "
                                 + "DeployAt builds only Spring Boot subprojects of a multi-module build yet, so it is not deployed");
            return GradleSubproject(unit, snapshot, script, shared, workspace);
        }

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
            WebStarterIn(script),
            script.Contains(Actuator, StringComparison.Ordinal),
            script.Contains("flyway", StringComparison.Ordinal) || script.Contains("liquibase", StringComparison.Ordinal),
            manifest);
    }

    /// <summary>
    /// A Spring Boot subproject of a multi-project Gradle build (plan item 2.27), built from the root with its
    /// own <c>bootJar</c> task and started from the jar <c>bootJar</c> names: the project's name (its directory)
    /// and the literal version its build or the root build sets.
    /// </summary>
    private static JavaUnitDetection GradleSubproject(Unit unit, RepositorySnapshot snapshot, string script, string shared, JvmWorkspace workspace)
    {
        var manifest = unit.ManifestPath;
        var ownBoot = GradleSpringBootPlugin.IsMatch(script);
        var combined = script + "\n" + shared;
        var webStarter = WebStarterIn(combined);
        Evidence? starterEvidence = null;
        if (webStarter is null)
        {
            var reached = GradleSiblingStarter(snapshot, workspace, combined);
            if (reached.Unread is { } unread)
                return Undecided($"Could not read '{unread}', a subproject the Java app at {Label(unit.AppRoot)} depends on, "
                                 + "so whether it serves HTTP is unknown; it is not deployed");
            if (reached.Starter is { } starter)
            {
                webStarter = starter;
                starterEvidence = new Evidence(reached.From!, $"the subproject depends on this one, which depends on {starter}", Detector, EvidenceTiers.OwnManifest);
            }
        }

        // As for a Maven module: Boot from the root reaches the shared libraries too, so without a web starter
        // or a Boot plugin of its own the subproject is a question, not a worker that crash-loops.
        if (!ownBoot && webStarter is null)
            return Undecided($"the Java app at {Label(unit.AppRoot)} gets the Spring Boot plugin only from the root build at '{workspace.RootBuildFile}', "
                             + "which applies it to every subproject, and has no web starter, so whether it is an app or a shared library is unknown; it is not deployed");
        var path = RepositoryPath.RelativeTo(unit.AppRoot, workspace.Root) ?? unit.AppRoot;
        var task = ":" + path.Replace('/', ':') + ":bootJar";
        var listed = new Evidence(workspace.Manifest, $"the settings include the subproject {path}", Detector, EvidenceTiers.ExplicitConfig);

        var wrapper = At(workspace.Root, "gradlew");
        var hasWrapper = SnapshotManifests.FileExists(snapshot, wrapper);
        var build = Settled(
            $"{(hasWrapper ? "./gradlew" : "gradle")} {task} -x test",
            hasWrapper
                ? [listed, new Evidence(wrapper, "gradlew is the Gradle wrapper", Detector, EvidenceTiers.ConfigFileOnly)]
                : [listed]);

        var rootScript = workspace.RootBuildFile is { } rootBuild && snapshot.TryReadText(rootBuild, out var rootText)
            ? StripComments(rootText)
            : null;
        var name = RepositoryPath.FileName(unit.AppRoot);
        (string File, string Value)? version =
            GradleVersion.Match(script) is { Success: true } own ? (manifest, own.Groups[1].Value)
            : rootScript is not null && SharedVersion(rootScript) is { } inherited ? (workspace.RootBuildFile!, inherited)
            : null;

        DetectedValue<string> start;
        if (GradleArchiveOverride.IsMatch(script) || (rootScript is not null && GradleArchiveOverride.IsMatch(rootScript)))
            start = DetectedValue<string>.Inconclusive(
                $"the build renames the jar the subproject {path} writes (an archive name setting), so DeployAt does not know which file to run");
        else if (version is { } v)
            start = Settled($"java -jar {path}/build/libs/{name}-{v.Value}.jar",
                [new Evidence(v.File, $"the build sets version = '{v.Value}', and the project is named {name}", Detector, EvidenceTiers.OwnManifest)]);
        else
            start = DetectedValue<string>.Inconclusive(
                $"neither the subproject {path} nor the root build sets a literal version, so the name of the jar bootJar writes is not "
                + "known from the repository (a version in gradle.properties or computed at build time is not read)");

        var runtime = GradleRuntime(manifest, script);
        if (runtime.Status != DetectionStatus.Detected && rootScript is not null)
            runtime = GradleRuntime(workspace.RootBuildFile!, rootScript);
        var framework = DetectedValue<string>.Detected(SpringBoot, 0.9, ownBoot
            ? new Evidence(manifest, "the build applies the org.springframework.boot plugin", Detector, EvidenceTiers.OwnManifest)
            : new Evidence(workspace.RootBuildFile!, "the root build applies the org.springframework.boot plugin to its subprojects", Detector, EvidenceTiers.OwnManifest));
        return Spring(
            framework,
            runtime,
            build,
            start,
            webStarter,
            combined.Contains(Actuator, StringComparison.Ordinal),
            combined.Contains("flyway", StringComparison.Ordinal) || combined.Contains("liquibase", StringComparison.Ordinal),
            manifest,
            starterEvidence) with { BuildsFromRoot = listed };
    }

    private static readonly Regex GradleProjectDependency = new(
        """\bproject\s*\(\s*(?:path\s*[:=]\s*)?["']:?([^"']+)["']""", RegexOptions.CultureInvariant);

    private static string? WebStarterIn(string script) =>
        WebStarters.FirstOrDefault(s => Regex.IsMatch(script, Regex.Escape(s) + @"(?![\w-])"));

    /// <summary>
    /// A web starter a subproject reaches through the <c>project(':x')</c> dependencies it declares, followed
    /// transitively through the subprojects of the same build. <c>Unread</c> names one it depends on that could
    /// not be read.
    /// </summary>
    private static (string? Starter, string? From, string? Unread) GradleSiblingStarter(RepositorySnapshot snapshot, JvmWorkspace workspace, string script)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>([script]);
        while (queue.Count > 0)
        {
            foreach (Match dependency in GradleProjectDependency.Matches(queue.Dequeue()))
            {
                var directory = RepositoryPath.Combine(workspace.Root, dependency.Groups[1].Value.Replace(':', '/'));
                if (directory is null || !seen.Add(directory)
                    || workspace.Members.FirstOrDefault(m => m.Directory == directory) is not { } member)
                    continue;
                if (!snapshot.TryReadText(member.Manifest, out var text))
                    return (null, null, member.Manifest);
                var sibling = StripComments(text);
                if (WebStarterIn(sibling) is { } starter)
                    return (starter, member.Manifest, null);
                queue.Enqueue(sibling);
            }
        }

        return (null, null, null);
    }

    /// <summary>
    /// A command DeployAt will send as Detected, or Inconclusive when Coolify's API would refuse it — a
    /// command it cannot send is not a settled answer, it is a 422 in the middle of a deploy.
    /// </summary>
    private static DetectedValue<string> Settled(string command, Evidence[] evidence) =>
        IsCoolifyAccepted(command)
            ? DetectedValue<string>.Detected(command, 0.9, evidence)
            : DetectedValue<string>.Inconclusive(
                $"'{command}' has characters Coolify's API refuses in a command, so DeployAt cannot send it", evidence);

    /// <summary>Whether Coolify's API would accept <paramref name="command"/>; never looser than <c>CoolifyCommandRules</c>.</summary>
    internal static bool IsCoolifyAccepted(string command) =>
        command.Length is > 0 and <= 1000 && CoolifyAcceptedCommand.IsMatch(command);

    private static bool IsLiteral(string value) => !value.Contains("${", StringComparison.Ordinal);

    /// <summary>
    /// A literal version the root build gives its subprojects: one set inside <c>allprojects { }</c> or
    /// <c>subprojects { }</c>. A <c>version =</c> at the root's top level is the root project's own and
    /// names no subproject's jar.
    /// </summary>
    private static string? SharedVersion(string rootScript) =>
        SharedBlocks(rootScript).Select(b => GradleVersion.Match(b)).FirstOrDefault(m => m.Success)?.Groups[1].Value;

    /// <summary>The bodies of the root build's <c>allprojects { }</c> and <c>subprojects { }</c> blocks.</summary>
    private static IEnumerable<string> SharedBlocks(string rootScript)
    {
        foreach (Match block in GradleSharedBlock.Matches(rootScript))
        {
            var open = block.Index + block.Length - 1;
            var depth = 0;
            var close = rootScript.Length;
            for (var i = open; i < rootScript.Length; i++)
            {
                depth += rootScript[i] switch { '{' => 1, '}' => -1, _ => 0 };
                if (depth == 0)
                {
                    close = i;
                    break;
                }
            }

            yield return rootScript[(open + 1)..close];
        }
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

            var includes = JvmWorkspaceMapper.GradleIncludes(text);
            if (directory == root)
                return includes.Count > 0 ? NotDeployed(UnitKind.Tooling, ParentBuildReason) : null;

            // The nearest settings above defines the build this directory belongs to, as Gradle's own search does.
            return includes.Contains(RepositoryPath.RelativeTo(root, directory) ?? root)
                ? Undecided($"the Java app at {Label(root)} is a subproject of the Gradle build at {settings}, which was not mapped as a multi-module build DeployAt builds from its root, so it is not deployed")
                : null;
        }

        return null;
    }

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
        string manifest,
        Evidence? starterEvidence = null)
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
                Evidence = [.. framework.Evidence ?? [], starterEvidence ?? new Evidence(manifest, $"the build depends on {webStarter}", Detector, EvidenceTiers.OwnManifest)],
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
