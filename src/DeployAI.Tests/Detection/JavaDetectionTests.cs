using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;
using DeployAI.Providers.Coolify;
using DeployAI.Tests.Detection.Corpus;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Java detection (plan item 2.13; doc 14 Phase 2). Until this item <c>pom.xml</c> and
/// <c>build.gradle</c> were files the snapshot never read and the workspace map never mapped, so a Spring
/// Boot repository planned nothing at all — not even "DeployAt cannot detect Java".
///
/// A single-module Spring Boot app builds on Nixpacks' Java provider. A multi-module build is not deployed
/// wrong: its parent says what it is, and a module under it stays undecided with the reason.
/// </summary>
public class JavaDetectionTests
{
    private static readonly DetectionPipeline Pipeline = new();

    private const string WebStarter =
        "<dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-web</artifactId></dependency>";

    private const string ModuleReason = "DeployAt cannot build one module of a multi-module JVM build yet";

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

    // ---- Multi-module builds ----------------------------------------------------------------------

    [Fact]
    public void AMavenAggregator_IsTheParentBuild_AndItsModuleIsUndecided_NeverDeployedWrong()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pom.xml", """
                <project>
                  <groupId>com.example</groupId>
                  <artifactId>shop-parent</artifactId>
                  <packaging>pom</packaging>
                  <modules><module>api</module><module>core</module></modules>
                </project>
                """)
            .File("api/pom.xml", $"""
                <project>
                  <parent><groupId>com.example</groupId><artifactId>shop-parent</artifactId></parent>
                  <artifactId>shop-api</artifactId>
                  <dependencies>{WebStarter}</dependencies>
                  <build><plugins><plugin><artifactId>spring-boot-maven-plugin</artifactId></plugin></plugins></build>
                </project>
                """));

        Assert.Empty(result.Deployables);
        var parent = Assert.Single(result.Units, u => u.AppRoot == "");
        Assert.Equal(UnitKind.Tooling, parent.Kind);
        Assert.Equal("the parent build of a multi-module project", parent.NotDeployedReason);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains(ModuleReason, StringComparison.Ordinal) && r.Contains("api", StringComparison.Ordinal));
    }

    [Fact]
    public void AGradleSubproject_ListedByTheRootSettings_IsUndecided()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("settings.gradle", "rootProject.name = 'shop'\ninclude 'api', ':core'\n")
            .File("build.gradle", "plugins { id 'java' }\n")
            .File("api/build.gradle", "plugins {\n  id 'org.springframework.boot' version '3.3.0'\n}\ndependencies { implementation 'org.springframework.boot:spring-boot-starter-web' }\n"));

        Assert.Empty(result.Deployables);
        Assert.Equal(UnitKind.Tooling, Assert.Single(result.Units, u => u.AppRoot == "").Kind);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains(ModuleReason, StringComparison.Ordinal));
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
