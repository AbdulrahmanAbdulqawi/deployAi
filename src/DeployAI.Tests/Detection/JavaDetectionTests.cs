using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.Detection.Java;
using DeployAI.Providers.Coolify;
using DeployAI.Tests.Detection.Corpus;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Java detection (plan item 2.13; doc 14 Phase 2). Until this item <c>pom.xml</c> and
/// <c>build.gradle</c> were files the snapshot never read and the workspace map never mapped, so a Spring
/// Boot repository planned nothing at all — not even "DeployAt cannot detect Java".
///
/// A single-module Spring Boot app builds on Nixpacks' Java provider. A module of a multi-module build
/// (plan item 2.27) builds from the root, where the reactor or the settings' project graph is.
/// </summary>
public class JavaDetectionTests
{
    private static readonly DetectionPipeline Pipeline = new();

    private const string WebStarter =
        "<dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-web</artifactId></dependency>";

    private const string ModuleReason = "DeployAt cannot build one module of a multi-module JVM build yet"; // 2.13's answer, gone since 2.27

    private static DetectionResult Detect(SnapshotFixture fixture) => Pipeline.Detect(fixture.Build(), []);

    private static void AssertValue<T>(DetectedValue<T> value, T expected, DetectionStatus status)
    {
        Assert.Equal(status, value.Status);
        Assert.Equal(expected, value.Value);
    }

    private static void AssertSettled(DetectionResult result)
    {
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
        Assert.Empty(result.InconclusiveReasons);
    }

    private static string Pom(string dependencies = WebStarter, string properties = "<java.version>21</java.version>", string extra = "") => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <project xmlns="http://maven.apache.org/POM/4.0.0">
          <modelVersion>4.0.0</modelVersion>
          <parent>
            <groupId>org.springframework.boot</groupId>
            <artifactId>spring-boot-starter-parent</artifactId>
            <version>3.3.0</version>
            <relativePath/> <!-- lookup parent from repository -->
          </parent>
          <groupId>com.example</groupId>
          <artifactId>demo</artifactId>
          <properties>{properties}</properties>
          <dependencies>{dependencies}</dependencies>
          {extra}
          <build><plugins><plugin><groupId>org.springframework.boot</groupId><artifactId>spring-boot-maven-plugin</artifactId></plugin></plugins></build>
        </project>
        """;

    private static SnapshotFixture Maven(string pom) =>
        SnapshotFixture.Repo("o/r")
            .File("pom.xml", pom)
            .Path("mvnw")
            .Path(".mvn/wrapper/maven-wrapper.properties")
            .Path("src/main/java/com/example/demo/DemoApplication.java");

    // ---- Maven ------------------------------------------------------------------------------------

    [Fact]
    public void MavenSpringBoot_WithTheWebStarterAndMvnw_IsANixpacksServer_On8080()
    {
        var result = Detect(Maven(Pom()));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("", app.AppRoot);
        Assert.Equal(UnitRole.Server, app.Role);
        Assert.Equal("pom.xml", app.ManifestPath);
        AssertValue(app.Framework, "spring-boot", DetectionStatus.Detected);
        Assert.Contains(app.Framework.Evidence, e => e.Path == "pom.xml");
        AssertValue(app.RuntimeVersion, "21", DetectionStatus.Detected);
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        Assert.Equal(DetectionStatus.NotApplicable, app.Build.InstallCommand.Status);
        AssertValue(app.Build.BuildCommand, "./mvnw -DskipTests package", DetectionStatus.Defaulted);
        AssertValue(app.Run.StartCommand, "java -jar target/*.jar", DetectionStatus.Defaulted);
        AssertValue(app.Run.Port, 8080, DetectionStatus.Defaulted);
        // Spring Boot reads SERVER_PORT, not the PORT DeployAI sets: the reason has to say so.
        Assert.Contains("SERVER_PORT", app.Run.Port.Reason);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.HealthPath.Status);
        // The detector leaves the release null; the pipeline's "nothing declares one" stands.
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.ReleaseCommand!.Status);
        Assert.DoesNotContain("Flyway", app.Run.ReleaseCommand.Reason);
        Assert.Equal("demo", Assert.Single(result.Units).Name);
        AssertSettled(result);
    }

    [Fact]
    public void MavenSpringBoot_WithoutAWrapper_BuildsWithMvn()
    {
        var result = Detect(SnapshotFixture.Repo("o/r").File("pom.xml", Pom()));

        AssertValue(Assert.Single(result.Deployables).Build.BuildCommand, "mvn -DskipTests package", DetectionStatus.Defaulted);
    }

    [Fact]
    public void TheStartCommand_IsOneCoolifyAccepts_AndTheServerPortFormIsNot()
    {
        var app = Assert.Single(Detect(Maven(Pom())).Deployables);

        // The -Dserver.port=$PORT form would carry the routed port, but Coolify's API refuses a '$' in a
        // start command, so it can only ever be Nixpacks' own start, never one DeployAt sends.
        Assert.True(CoolifyCommandRules.IsAccepted(app.Run.StartCommand.Value!));
        Assert.False(CoolifyCommandRules.IsAccepted("java -Dserver.port=$PORT -jar target/*.jar"));
    }

    [Fact]
    public void MavenCompilerRelease_PinsTheRuntime()
    {
        var result = Detect(Maven(Pom(properties: "<maven.compiler.release>17</maven.compiler.release>")));

        AssertValue(Assert.Single(result.Deployables).RuntimeVersion, "17", DetectionStatus.Detected);
    }

    [Fact]
    public void ASpringBootAppWithNoWebStarter_IsAWorker_AndSaysWhy()
    {
        var result = Detect(Maven(Pom(dependencies:
            "<dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter</artifactId></dependency>")));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Worker, app.Role);
        AssertValue(app.Framework, "spring-boot", DetectionStatus.Detected);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.Port.Status);
        Assert.Contains("a Spring Boot app with no web starter serves no HTTP", app.Run.Port.Reason);
    }

    [Fact]
    public void TheActuator_IsAHealthPath_Defaulted_NeverDetected()
    {
        var result = Detect(Maven(Pom(dependencies: WebStarter
            + "<dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-actuator</artifactId></dependency>")));

        // Defaulted, so plan item 2.7's health gate (declared or user-set only) never trusts it.
        AssertValue(Assert.Single(result.Deployables).Run.HealthPath, "/actuator/health", DetectionStatus.Defaulted);
    }

    [Theory]
    [InlineData("org.flywaydb", "flyway-core")]
    [InlineData("org.liquibase", "liquibase-core")]
    public void Flyway_OrLiquibase_IsARelease_SpringRunsItself(string group, string artifact)
    {
        var result = Detect(Maven(Pom(dependencies: WebStarter
            + $"<dependency><groupId>{group}</groupId><artifactId>{artifact}</artifactId></dependency>")));

        var release = Assert.Single(result.Deployables).Run.ReleaseCommand;
        Assert.NotNull(release);
        Assert.Equal(DetectionStatus.NotApplicable, release!.Status);
        Assert.Contains("Spring Boot runs Flyway or Liquibase itself at startup", release.Reason);
    }

    // ---- Gradle -----------------------------------------------------------------------------------

    [Fact]
    public void GradleKotlinDsl_SpringBoot_WithAToolchainOf21_IsANixpacksServer()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("build.gradle.kts", """
                plugins {
                    java
                    id("org.springframework.boot") version "3.3.0"
                    id("io.spring.dependency-management") version "1.1.5"
                }

                java {
                    toolchain {
                        languageVersion = JavaLanguageVersion.of(21)
                    }
                }

                dependencies {
                    implementation("org.springframework.boot:spring-boot-starter-webflux")
                    testImplementation("org.springframework.boot:spring-boot-starter-test")
                }
                """)
            .File("settings.gradle.kts", "rootProject.name = \"demo\"\n")
            .Path("gradlew")
            .Path("gradle/wrapper/gradle-wrapper.properties")
            .Path("src/main/kotlin/com/example/demo/DemoApplication.kt"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, app.Role);
        Assert.Equal("build.gradle.kts", app.ManifestPath);
        AssertValue(app.Framework, "spring-boot", DetectionStatus.Detected);
        AssertValue(app.RuntimeVersion, "21", DetectionStatus.Detected);
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        AssertValue(app.Build.BuildCommand, "./gradlew build -x test", DetectionStatus.Defaulted);
        AssertValue(app.Run.StartCommand, "java -jar build/libs/*.jar", DetectionStatus.Defaulted);
        AssertValue(app.Run.Port, 8080, DetectionStatus.Defaulted);
        // settings.gradle.kts belongs to the build: never a unit of its own.
        Assert.Single(result.Units);
        AssertSettled(result);
    }

    [Fact]
    public void GradleGroovy_ApplyPluginSpringBoot_WithSourceCompatibility_AndNoWrapper()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("build.gradle", """
                apply plugin: 'java'
                apply plugin: 'org.springframework.boot'
                sourceCompatibility = '17'
                dependencies {
                    implementation 'org.springframework.boot:spring-boot-starter-web'
                }
                """));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Framework, "spring-boot", DetectionStatus.Detected);
        AssertValue(app.RuntimeVersion, "17", DetectionStatus.Detected);
        AssertValue(app.Build.BuildCommand, "gradle build -x test", DetectionStatus.Defaulted);
    }

    [Fact]
    public void AGradleApplication_WithoutSpringBoot_IsAJavaApp_WhoseRoleIsAQuestion()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("build.gradle", "plugins {\n    id 'application'\n}\napplication {\n    mainClass = 'com.example.Main'\n}\n"));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Framework, "java", DetectionStatus.Detected);
        Assert.Equal(0, app.Confidence);
        var question = Assert.Single(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        Assert.Equal("", question.UnitPath);
        Assert.Contains("server", question.Candidates);
    }

    // ---- Multi-module builds (plan item 2.27) ------------------------------------------------------

    private const string RootPom = """
        <project>
          <parent>
            <groupId>org.springframework.boot</groupId>
            <artifactId>spring-boot-starter-parent</artifactId>
            <version>3.3.0</version>
            <relativePath/>
          </parent>
          <groupId>com.example</groupId>
          <artifactId>shop-parent</artifactId>
          <version>1.2.0</version>
          <packaging>pom</packaging>
          <properties><java.version>21</java.version></properties>
          <modules><module>api</module><module>core</module></modules>
        </project>
        """;

    private static string ApiPom(string version = "") => $"""
        <project>
          <parent><groupId>com.example</groupId><artifactId>shop-parent</artifactId><version>1.2.0</version></parent>
          <artifactId>shop-api</artifactId>
          {version}
          <dependencies>{WebStarter}<dependency><groupId>com.example</groupId><artifactId>shop-core</artifactId></dependency></dependencies>
          <build><plugins><plugin><groupId>org.springframework.boot</groupId><artifactId>spring-boot-maven-plugin</artifactId></plugin></plugins></build>
        </project>
        """;

    private const string CorePom = """
        <project>
          <parent><groupId>com.example</groupId><artifactId>shop-parent</artifactId><version>1.2.0</version></parent>
          <artifactId>shop-core</artifactId>
        </project>
        """;

    private static SnapshotFixture MavenMultiModule(string rootPom = RootPom, string? apiPom = null, bool wrapper = true, string corePom = CorePom)
    {
        var fixture = SnapshotFixture.Repo("o/r")
            .File("pom.xml", rootPom)
            .File("api/pom.xml", apiPom ?? ApiPom())
            .File("core/pom.xml", corePom)
            .Path("api/src/main/java/com/example/shop/ShopApplication.java")
            .Path("core/src/main/java/com/example/shop/core/Cart.java");
        return wrapper ? fixture.Path("mvnw").Path(".mvn/wrapper/maven-wrapper.properties") : fixture;
    }

    /// <summary>
    /// Red before 2.27: the aggregator yielded no deployable at all, its web module undecided with "cannot
    /// build one module of a multi-module JVM build yet". A module builds from the root, where the reactor is.
    /// </summary>
    [Fact]
    public void AMavenAggregator_DeploysItsWebModule_BuiltFromTheRoot_WithASettledBuildAndStart()
    {
        var result = Detect(MavenMultiModule());

        var app = Assert.Single(result.Deployables);
        Assert.Equal("api", app.AppRoot);
        Assert.Equal("api/pom.xml", app.ManifestPath);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Framework, "spring-boot", DetectionStatus.Detected);
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Detected);
        AssertValue(app.Build.BuildContext, "", DetectionStatus.Detected);
        AssertValue(app.Build.WorkingDirectory, "", DetectionStatus.Detected);
        AssertValue(app.Build.BuildCommand, "./mvnw -pl api -am -DskipTests package", DetectionStatus.Detected);
        AssertValue(app.Run.StartCommand, "java -jar api/target/shop-api-1.2.0.jar", DetectionStatus.Detected);
        Assert.True(CoolifyCommandRules.IsAccepted(app.Run.StartCommand.Value!));
        AssertValue(app.Run.Port, 8080, DetectionStatus.Defaulted);
        // The module pins no Java version; the root pom it builds with does.
        AssertValue(app.RuntimeVersion, "21", DetectionStatus.Detected);

        Assert.Equal(UnitKind.Tooling, Assert.Single(result.Units, u => u.AppRoot == "").Kind);
        Assert.Equal(UnitKind.Library, Assert.Single(result.Units, u => u.AppRoot == "core").Kind);
        Assert.All(result.Units, u => Assert.Equal("", u.WorkspaceRootPath));
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains(ModuleReason, StringComparison.Ordinal));
        AssertSettled(result);
    }

    [Fact]
    public void AMavenModule_WithoutAWrapper_BuildsWithMvn()
    {
        var app = Assert.Single(Detect(MavenMultiModule(wrapper: false)).Deployables);

        AssertValue(app.Build.BuildCommand, "mvn -pl api -am -DskipTests package", DetectionStatus.Detected);
    }

    /// <summary>
    /// A shared module that only depends on a Spring starter has no Boot plugin, so its jar has no main class:
    /// a "worker" started from it would crash-loop. It is a library.
    /// </summary>
    [Fact]
    public void ASpringStarterModule_WithoutTheBootPlugin_IsALibrary_NotAWorker()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pom.xml", RootPom)
            .File("api/pom.xml", ApiPom())
            .File("core/pom.xml", CorePom.Replace("</project>",
                "<dependencies><dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-data-jpa</artifactId></dependency></dependencies></project>",
                StringComparison.Ordinal)));

        Assert.Equal("api", Assert.Single(result.Deployables).AppRoot);
        var core = Assert.Single(result.Units, u => u.AppRoot == "core");
        Assert.Equal(UnitKind.Library, core.Kind);
        Assert.Contains("spring-boot-maven-plugin", core.NotDeployedReason);
    }

    [Fact]
    public void AModulesOwnVersion_NamesTheJar_OverTheParents()
    {
        var app = Assert.Single(Detect(MavenMultiModule(apiPom: ApiPom("<version>2.0.1</version>"))).Deployables);

        AssertValue(app.Run.StartCommand, "java -jar api/target/shop-api-2.0.1.jar", DetectionStatus.Detected);
    }

    [Fact]
    public void ARevisionPropertyVersion_LeavesTheStartInconclusive_AndSaysWhy()
    {
        var result = Detect(MavenMultiModule(
            rootPom: RootPom.Replace("1.2.0", "${revision}", StringComparison.Ordinal),
            apiPom: ApiPom().Replace("1.2.0", "${revision}", StringComparison.Ordinal)));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Build.BuildCommand, "./mvnw -pl api -am -DskipTests package", DetectionStatus.Detected);
        Assert.Equal(DetectionStatus.Inconclusive, app.Run.StartCommand.Status);
        Assert.Null(app.Run.StartCommand.Value);
        Assert.Contains("${revision}", app.Run.StartCommand.Reason);
    }

    [Fact]
    public void AJarNameCoolifyWouldRefuse_LeavesTheStartInconclusive()
    {
        var app = Assert.Single(Detect(MavenMultiModule(apiPom: ApiPom("<version>1.0 (beta)</version>"))).Deployables);

        Assert.Equal(DetectionStatus.Inconclusive, app.Run.StartCommand.Status);
        Assert.Contains("Coolify", app.Run.StartCommand.Reason);
    }

    [Fact]
    public void AModuleListedButMissing_IsNamed_AndNoModuleDeploys()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pom.xml", RootPom)
            .File("api/pom.xml", ApiPom())
            .Path("mvnw"));

        // Maven refuses to build any module of a reactor that lists one it cannot find.
        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'core'", StringComparison.Ordinal) && r.Contains("pom.xml", StringComparison.Ordinal));
        Assert.Single(result.Units, u => u.AppRoot == "api");
    }

    [Fact]
    public void AnUnreadModulePom_IsUndecided_WithTheReason()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pom.xml", RootPom)
            .Path("api/pom.xml")
            .Unreadable("api/pom.xml", UnreadableReason.ReadFailed)
            .File("core/pom.xml", CorePom));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("api/pom.xml", StringComparison.Ordinal));
        var api = Assert.Single(result.Units, u => u.AppRoot == "api");
        Assert.Equal(Ecosystem.Java, api.Ecosystem);
        Assert.Equal("", api.WorkspaceRootPath);
        Assert.False(api.ManifestReadable);
        Assert.Null(api.NotDeployedReason);
    }

    /// <summary>
    /// Review of 2.27: a module that leaves the aggregator's directory was a member built "from the root"
    /// it is not under — a Detected <c>mvn -pl api</c> run in 'parent', where there is no 'api', failing the
    /// first deploy of a scan that called itself settled.
    /// </summary>
    [Fact]
    public void AModuleOutsideTheAggregatorsDirectory_IsNotBuiltFromIt_AndSaysWhy()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("parent/pom.xml", RootPom.Replace("<module>api</module><module>core</module>", "<module>../api</module>", StringComparison.Ordinal))
            .File("api/pom.xml", ApiPom().Replace("</parent>", "<relativePath>../parent/pom.xml</relativePath></parent>", StringComparison.Ordinal))
            .Path("parent/mvnw"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'../api'", StringComparison.Ordinal) && r.Contains("outside 'parent'", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Units, u => u.AppRoot == "api" && u.WorkspaceRootPath == "parent");
    }

    /// <summary>
    /// Review of 2.27: a web module that gets its web starter through a sibling module it depends on was a
    /// Worker — Detected build and start, no port, no health — though it serves HTTP.
    /// </summary>
    [Fact]
    public void AWebStarterFromASiblingModule_MakesTheModuleAServer()
    {
        var result = Detect(MavenMultiModule(
            apiPom: ApiPom().Replace(WebStarter, "", StringComparison.Ordinal),
            rootPom: RootPom.Replace("<module>core</module>", "<module>core</module><module>web-common</module>", StringComparison.Ordinal),
            corePom: CorePom.Replace("</project>",
                "<dependencies><dependency><groupId>com.example</groupId><artifactId>shop-web-common</artifactId></dependency></dependencies></project>",
                StringComparison.Ordinal))
            .File("web-common/pom.xml", """
                <project>
                  <parent><groupId>com.example</groupId><artifactId>shop-parent</artifactId><version>1.2.0</version></parent>
                  <artifactId>shop-web-common</artifactId>
                  <dependencies><dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-web</artifactId></dependency></dependencies>
                </project>
                """));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("api", app.AppRoot);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Run.Port, 8080, DetectionStatus.Defaulted);
        Assert.Contains(app.Framework.Evidence!, e => e.Path == "web-common/pom.xml");
    }

    [Fact]
    public void AnUnreadSiblingModule_LeavesTheRoleUndecided_NotAWorker()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pom.xml", RootPom)
            .File("api/pom.xml", ApiPom().Replace(WebStarter, "", StringComparison.Ordinal))
            .Path("core/pom.xml")
            .Unreadable("core/pom.xml", UnreadableReason.ReadFailed)
            .Path("mvnw"));

        Assert.Empty(result.Deployables);
        var api = Assert.Single(result.Units, u => u.AppRoot == "api");
        Assert.Null(api.NotDeployedReason);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("core/pom.xml", StringComparison.Ordinal));
    }

    private const string GradleWebModule =
        "plugins {\n  id 'org.springframework.boot'\n  id 'java'\n}\ndependencies { implementation 'org.springframework.boot:spring-boot-starter-web' }\n";

    private static SnapshotFixture GradleMultiProject(
        bool wrapper = true, string rootBuild = "allprojects {\n  group = 'com.example'\n  version = '0.3.1'\n}\n",
        string webBuild = GradleWebModule, string coreBuild = "plugins { id 'java-library' }\n", string includes = "'services:web', ':core'")
    {
        var fixture = SnapshotFixture.Repo("o/r")
            .File("settings.gradle", $"rootProject.name = 'shop'\ninclude {includes}\n")
            .File("build.gradle", rootBuild)
            .File("services/web/build.gradle", webBuild)
            .File("core/build.gradle", coreBuild);
        return wrapper ? fixture.Path("gradlew").Path("gradle/wrapper/gradle-wrapper.properties") : fixture;
    }

    [Theory]
    [InlineData(true, "./gradlew :services:web:bootJar -x test")]
    [InlineData(false, "gradle :services:web:bootJar -x test")]
    public void AGradleSubproject_InANestedPath_IsAServerBuiltFromTheRoot(bool wrapper, string build)
    {
        var result = Detect(GradleMultiProject(wrapper));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("services/web", app.AppRoot);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Detected);
        AssertValue(app.Build.BuildContext, "", DetectionStatus.Detected);
        AssertValue(app.Build.WorkingDirectory, "", DetectionStatus.Detected);
        AssertValue(app.Build.BuildCommand, build, DetectionStatus.Detected);
        AssertValue(app.Run.StartCommand, "java -jar services/web/build/libs/web-0.3.1.jar", DetectionStatus.Detected);
        Assert.True(CoolifyCommandRules.IsAccepted(app.Run.StartCommand.Value!));
        Assert.Equal(UnitKind.Tooling, Assert.Single(result.Units, u => u.AppRoot == "").Kind);
        Assert.Equal(UnitKind.Library, Assert.Single(result.Units, u => u.AppRoot == "core").Kind);
        AssertSettled(result);
    }

    [Fact]
    public void AGradleSubproject_WithNoLiteralVersion_HasAnInconclusiveStart_NeverAGlob()
    {
        var app = Assert.Single(Detect(GradleMultiProject(rootBuild: "allprojects { group = 'com.example' }\n")).Deployables);

        // build/libs/*.jar would also match Gradle's -plain.jar, which has no main class.
        Assert.Equal(DetectionStatus.Inconclusive, app.Run.StartCommand.Status);
        Assert.Contains("version", app.Run.StartCommand.Reason);
        AssertValue(app.Build.BuildCommand, "./gradlew :services:web:bootJar -x test", DetectionStatus.Detected);
    }

    /// <summary>
    /// Review of 2.27: Boot applied from the root's <c>subprojects { }</c> made the web subproject a Library
    /// "with no Spring Boot plugin". Maven already honoured a root-applied plugin; Gradle now does too.
    /// </summary>
    [Fact]
    public void BootAppliedFromTheRootBuild_MakesAWebSubprojectAServer()
    {
        var result = Detect(GradleMultiProject(
            rootBuild: "subprojects {\n  apply plugin: 'org.springframework.boot'\n  version = '0.3.1'\n}\n",
            webBuild: "dependencies { implementation 'org.springframework.boot:spring-boot-starter-web' }\n"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("services/web", app.AppRoot);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Run.StartCommand, "java -jar services/web/build/libs/web-0.3.1.jar", DetectionStatus.Detected);
        Assert.Contains(app.Framework.Evidence!, e => e.Path == "build.gradle");

        // Boot on every subproject reaches the shared library too; with no web starter, whether it is an app
        // or a library is a question, not a confident "no Spring Boot".
        var core = Assert.Single(result.Units, u => u.AppRoot == "core");
        Assert.Null(core.NotDeployedReason);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'core'", StringComparison.Ordinal) && r.Contains("root build", StringComparison.Ordinal));
    }

    [Fact]
    public void AWebStarterFromASiblingSubproject_MakesTheSubprojectAServer()
    {
        var result = Detect(GradleMultiProject(
                includes: "'services:web', ':core', ':web-common'",
                webBuild: "plugins { id 'org.springframework.boot' }\ndependencies { implementation project(':core') }\n",
                coreBuild: "plugins { id 'java-library' }\ndependencies { api project(\":web-common\") }\n")
            .File("web-common/build.gradle", "plugins { id 'java-library' }\ndependencies { api 'org.springframework.boot:spring-boot-starter-web' }\n"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, app.Role);
        Assert.Contains(app.Framework.Evidence!, e => e.Path == "web-common/build.gradle");
    }

    /// <summary>
    /// Infrastructure cannot reference the Coolify provider, so the detector keeps its own copy of the rule
    /// Coolify's API applies to a command. It may be stricter, never looser: a command it calls sendable
    /// that Coolify refuses is a 422 in the middle of a deploy.
    /// </summary>
    [Theory]
    [InlineData("java -jar api/target/shop-api-1.2.0.jar")]
    [InlineData("./mvnw -pl services/web -am -DskipTests package")]
    [InlineData("./gradlew :a:b:bootJar -x test")]
    [InlineData("java -jar api/target/shop-api-1.0 (beta).jar")]
    [InlineData("java -Dserver.port=$PORT -jar app.jar")]
    [InlineData("java -jar a.jar; rm -rf /")]
    [InlineData("java -jar `x`.jar")]
    [InlineData("java -jar a.jar | tee log")]
    [InlineData("java -jar 'a b'.jar")]
    [InlineData("java -jar \"a\".jar")]
    [InlineData("java -jar a.jar && echo ok")]
    [InlineData("java -jar a<b.jar")]
    public void TheDetectorsCommandRule_IsNeverLooserThanCoolifys(string command)
    {
        if (JavaUnitDetector.IsCoolifyAccepted(command))
            Assert.True(CoolifyCommandRules.IsAccepted(command), $"the detector would send '{command}', which Coolify refuses");
    }

    /// <summary>
    /// What reaches Coolify: base_directory '/' — the module's own folder has no reactor to build in — with
    /// the module build and its jar. A Defaulted builder would have sent nothing at all.
    /// </summary>
    [Fact]
    public void TheConfigSync_ForAMavenModule_SendsTheRoot_TheModuleBuild_AndItsJar()
    {
        var result = Detect(MavenMultiModule());
        var unit = Assert.Single(result.Deployables);

        var build = CoolifyUnitBuild.From(unit, new DeployTargetConfig { Role = "server", RootDirectory = "api" }, out var why, result.CommitSha);

        Assert.True(build is not null, why);
        Assert.Equal("nixpacks", build!.BuildPack);
        Assert.Equal("/", build.BaseDirectory);
        Assert.Equal("./mvnw -pl api -am -DskipTests package", build.BuildCommand);
        Assert.Equal("java -jar api/target/shop-api-1.2.0.jar", build.StartCommand);
    }

    [Fact]
    public void AnUnreadPom_IsUndecided_NotALibrary()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Path("pom.xml")
            .Unreadable("pom.xml", UnreadableReason.ReadFailed));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("pom.xml", StringComparison.Ordinal));
        var unit = Assert.Single(result.Units);
        Assert.Equal(Ecosystem.Java, unit.Ecosystem);
        Assert.Null(unit.NotDeployedReason);
    }

    [Fact]
    public void APlainMavenLibrary_SaysWhatItIs()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pom.xml", "<project><groupId>com.example</groupId><artifactId>util</artifactId></project>"));

        Assert.Empty(result.Deployables);
        var unit = Assert.Single(result.Units);
        Assert.Equal(UnitKind.Library, unit.Kind);
        Assert.NotNull(unit.NotDeployedReason);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));
    }

    // ---- Corpus -----------------------------------------------------------------------------------

    [Fact]
    public void TheCorpusSpringBootFixture_PinsBuilderAndPort()
    {
        var corpus = DetectionCorpus.Get("java-spring-maven");

        var app = Assert.Single(Pipeline.Detect(corpus.Tree().Build(), []).Deployables);
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        AssertValue(app.Run.Port, 8080, DetectionStatus.Defaulted);
        Assert.Equal(UnitRole.Server, app.Role);
    }
}
