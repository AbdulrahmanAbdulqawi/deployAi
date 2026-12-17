using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Tests.Detection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Services;

/// <summary>
/// The generated Dockerfile can only inline a value the build receives as a build arg, and it only
/// declares an ARG for a key it was told about. These cover where that list comes from.
/// </summary>
public class SsrWebsiteBuildProvisionerTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    [Fact]
    public async Task EnsureAsync_DeclaresTheApiUrlKey_EvenWhenTheProjectStoresNoEnvironmentVariables()
    {
        // The whole reason this generator exists is to stop a Next.js build baking in its localhost
        // fallback for the API. But the API URL is *derived* by DeployAI after the server deploys --
        // it is never typed into the managed-environment screen, so it is never in the project's
        // stored variables, which used to be the only source the key list was read from. The one
        // variable the feature exists for was structurally invisible to it, and the site shipped
        // calling localhost.
        var (provisioner, project, target) = Create(storedKeys: null, framework: "next");

        var keys = await CaptureBuildTimeEnvKeys(provisioner, project, target);

        Assert.Contains("NEXT_PUBLIC_API_URL", keys);
    }

    [Fact]
    public async Task EnsureAsync_ReadsTheAppAtTheCommitTheDeploymentIsPinnedTo()
    {
        // DD-1. Coolify builds the deployment's pinned commit; the package.json the Dockerfile is
        // generated from was read at branch HEAD, which can be ahead of it -- a Dockerfile for code
        // the build never sees.
        var (harness, project, target) = Create(storedKeys: null, framework: "next");

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None, deployedCommitSha: "abc123");

        Assert.True(harness.Called, "The Dockerfile generator was never reached.");
        Assert.Equal("abc123", harness.ReadRef);
    }

    [Fact]
    public async Task EnsureAsync_ReadsAtTheBranch_WhenTheDeploymentIsNotPinned()
    {
        var (harness, project, target) = Create(storedKeys: null, framework: "next");

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.True(harness.Called, "The Dockerfile generator was never reached.");
        Assert.Null(harness.ReadRef);
    }

    [Fact]
    public async Task EnsureAsync_KeepsTheProjectsOwnKeysAlongsideTheDerivedOne()
    {
        // A union, not a replacement: a public value the user set themselves has to reach the build
        // too, and the derived key must not evict it.
        var (provisioner, project, target) = Create(
            storedKeys: ["NEXT_PUBLIC_SITE_NAME", "DATABASE_URL"],
            framework: "next");

        var keys = await CaptureBuildTimeEnvKeys(provisioner, project, target);

        Assert.Contains("NEXT_PUBLIC_API_URL", keys);
        Assert.Contains("NEXT_PUBLIC_SITE_NAME", keys);
        // Passed through as a key; the generator itself drops non-public ones so no secret can
        // become a build arg. Filtering twice would just hide which layer is responsible.
        Assert.Contains("DATABASE_URL", keys);
    }

    [Fact]
    public async Task EnsureAsync_UsesTheKeyConventionOfTheFrameworkBeingBuilt()
    {
        // Each framework inlines its own prefix. Emitting Next's key for a Nuxt build would declare
        // an ARG nothing reads and leave the one that matters undeclared.
        var (provisioner, project, target) = Create(storedKeys: null, framework: "nuxt");

        var keys = await CaptureBuildTimeEnvKeys(provisioner, project, target);

        Assert.Contains("NUXT_PUBLIC_API_URL", keys);
        Assert.DoesNotContain("NEXT_PUBLIC_API_URL", keys);
    }

    [Fact]
    public async Task EnsureAsync_PutsTheDockerfilePathOnTheTargetTheDeployGoesOnToRead()
    {
        // The bug this exists for, in one assertion. EnsureAsync generated the Dockerfile, committed
        // it, told Coolify to build with it, and wrote the choice to the database row -- but not to
        // the entity the rest of the deploy holds. The caller re-parses that entity to build the
        // configuration it pushes to Coolify moments later, saw no Dockerfile path, resolved the
        // build pack to Nixpacks, and overwrote the switch. Mirqab's Angular 20 site then built on
        // Nixpacks' default Node 18 and failed the version check, with a correct node:22 Dockerfile
        // sitting unused in the repository.
        var (harness, project, target) = CreateSwitchable();

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.Equal("/Dockerfile", DeployTargetConfig.Parse(target.ConfigJson).DockerfilePath);
    }

    [Fact]
    public async Task EnsureAsync_LeavesThePreDeployConfigSyncPushingTheDockerfileBuildPack()
    {
        // The same fact stated where it actually bit. Asserting the field alone would still pass if
        // the sync ignored it, and the sync is what reached Coolify last and decided the build.
        var (harness, project, target) = CreateSwitchable();

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        var config = DeployTargetConfig.Parse(target.ConfigJson);
        await harness.Provider.UpdateApplicationConfigAsync(
            new ProviderCredentials(CoolifyCredentialStorage.Serialize(CoolifyUrl, "coolify-token")),
            "app-uuid",
            new UpdateProviderApplicationConfigRequest(
                config.Framework,
                config.RootDirectory,
                config.OutputDirectory,
                config.BuildCommand,
                config.InstallCommand,
                config.StartCommand,
                config.DockerfilePath),
            CancellationToken.None);

        Assert.Contains("\"build_pack\":\"dockerfile\"", harness.LastConfigSyncBody);
    }

    [Fact]
    public async Task EnsureAsync_LeavesThePreDeployConfigSyncPushingThePortTheImageListensOn()
    {
        // The second half of the same failure, one layer along. ConfigureDockerfileBuildAsync sets
        // ports_exposes from the generated EXPOSE, and the sync then re-guessed it from the
        // framework name -- answering 8080 for any Dockerfile build. Mirqab's static Angular image
        // serves on 3000, so the proxy was pointed at a closed port: container healthy, deploy
        // green, every request a 502 from Traefik.
        var (harness, project, target) = CreateSwitchable();

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        var config = DeployTargetConfig.Parse(target.ConfigJson);
        await harness.Provider.UpdateApplicationConfigAsync(
            new ProviderCredentials(CoolifyCredentialStorage.Serialize(CoolifyUrl, "coolify-token")),
            "app-uuid",
            new UpdateProviderApplicationConfigRequest(
                config.Framework,
                config.RootDirectory,
                config.OutputDirectory,
                config.BuildCommand,
                config.InstallCommand,
                config.StartCommand,
                config.DockerfilePath,
                CoolifyBuildPack: null,
                ExposedPort: config.ExposedPort),
            CancellationToken.None);

        Assert.Contains("\"ports_exposes\":\"3000\"", harness.LastConfigSyncBody);
    }

    [Fact]
    public async Task EnsureAsync_TellsCoolifyWhichNodeToUseIfItFallsBackToNixpacks()
    {
        // Mirqab's package.json declares no engines, so Nixpacks picked its default of Node 18 and
        // Angular 20 refused to build on it. Coolify prints the remedy — set NIXPACKS_NODE_VERSION —
        // and waits for a human; the same value is already resolved when generating the Dockerfile,
        // so there is nothing to wait for.
        var (harness, project, target) = CreateSwitchable();

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.Contains("NIXPACKS_NODE_VERSION", harness.EnvVarBodies);
        Assert.Contains("\"22\"", harness.EnvVarBodies);
    }

    [Fact]
    public async Task EnsureAsync_BuildsFromTheUsersOwnDockerfile_AndNeverRewritesIt()
    {
        // End to end through the real generator: a Next.js site whose repository already has a
        // hand-written Dockerfile. It used to be overwritten with DeployAt's on every deploy; now it
        // is kept, and Coolify is still pointed at a Dockerfile build -- the user's, on the port the
        // user's file EXPOSEs rather than the one DeployAt's image would have used.
        var github = new Mock<IGitHubService>();
        github.Setup(g => g.ListAllContentsAsync(
                It.IsAny<string>(), "tester", "Mirqab", "apps/web", "master", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new GitHubContentItem("package.json", "apps/web/package.json", "file")]);
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), "tester", "Mirqab", "apps/web/package.json", "master", It.IsAny<CancellationToken>()))
            .ReturnsAsync("""{ "name": "web", "dependencies": { "next": "15.0.0" }, "scripts": { "build": "next build" } }""");
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), "tester", "Mirqab", "apps/web/Dockerfile", "master", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(
                "FROM node:20-alpine\nWORKDIR /srv\nCOPY . .\nRUN npm ci && npm run build\nEXPOSE 4000\nCMD [\"node\", \"server.js\"]\n",
                "sha-user"));

        var realDockerfiles = new ServerDockerfileProvisioner(
            github.Object,
            NullLogger<ServerDockerfileProvisioner>.Instance);
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web"}""",
            realDockerfiles);

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        // What the deploy log says: whose file builds, and the port DeployAt pointed the proxy at.
        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Contains("Using your Dockerfile at apps/web/Dockerfile; DeployAt did not change it", result.Notice);
        Assert.Contains("Traffic is routed to port 4000", result.Notice);

        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);

        Assert.Contains("\"build_pack\":\"dockerfile\"", harness.LastConfigSyncBody);
        Assert.Contains("\"base_directory\":\"/apps/web\"", harness.LastConfigSyncBody);
        Assert.Contains("\"dockerfile_location\":\"/Dockerfile\"", harness.LastConfigSyncBody);
        Assert.Contains("\"ports_exposes\":\"4000\"", harness.LastConfigSyncBody);

        var config = DeployTargetConfig.Parse(target.ConfigJson);
        Assert.Equal("/Dockerfile", config.DockerfilePath);
        Assert.Equal("4000", config.ExposedPort);
    }

    [Fact]
    public async Task EnsureAsync_LeavesAComposeTargetAlone()
    {
        // A single-origin compose deployment is one Coolify application running several services,
        // and the target that represents it carries the website role because that is the half the
        // browser reaches. This provisioner matched on that role, generated a Dockerfile for the
        // client directory, and switched the application off Docker Compose onto a Dockerfile build
        // of the SPA alone -- so the API and the database in the compose file were never built at
        // all. The plan said three services; what deployed was one, and nothing reported the
        // difference.
        var (harness, project, target) = CreateSwitchable(ComposeTargetConfig);

        await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.False(harness.Called, "A compose target must not have a Dockerfile generated for it.");
        var config = DeployTargetConfig.Parse(target.ConfigJson);
        Assert.Null(config.DockerfilePath);
        Assert.Equal("docker-compose.coolify.yml", config.ComposeFileLocation);
    }

    [Fact]
    public async Task EnsureAsync_DoesNotRewriteAComposeApplicationsBuildOnCoolify()
    {
        // The field above is only the record of the decision; this is the request that carried it.
        // Asserting the config alone would still pass if the switch had already reached Coolify.
        var (harness, project, target) = CreateSwitchable(ComposeTargetConfig);

        await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.Equal(string.Empty, harness.LastConfigSyncBody);
    }

    // ---- Plan item 1.17: the website build takes its app and framework from the detected unit ----

    [Fact]
    public async Task EnsureAsync_BuildsTheDetectedApp_NotTheDirectoryTheTargetWasConfiguredAt()
    {
        // The 0.6 live case: a monorepo whose Next.js app is apps/web, under a website target the scan
        // configured at apps. The generator had to guess its way down from apps -- a resolver descent
        // plus a check that the package.json it landed on looked like the configured framework -- and a
        // wrong guess left the site on Nixpacks with its API URL baked to localhost. Detection already
        // knows where the app is; the build is handed that, and records it as the build context.
        var detection = FakeDetection.For(NextUnit("apps/web"));
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps"}""",
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None, deployedCommitSha: "abc123");

        Assert.Equal("apps/web", harness.AppDirectory);
        Assert.Equal("next", harness.Framework);
        var config = DeployTargetConfig.Parse(target.ConfigJson);
        Assert.Equal("/apps/web", config.BuildContextDirectory);
        Assert.Contains("\"base_directory\":\"/apps/web\"", harness.LastConfigSyncBody);
        // What the user chose is still what they chose.
        Assert.Equal("apps", config.RootDirectory);
    }

    [Fact]
    public async Task EnsureAsync_HandsTheGeneratorTheDockerfilePathTheTargetLastRecorded()
    {
        // Plan item 2.15: a website whose base directory moves (here from the repository root to
        // apps/web) leaves DeployAt's old Dockerfile behind unless the generator is told where it was.
        var detection = FakeDetection.For(NextUnit("apps/web"));
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps","buildContextDirectory":"/","dockerfilePath":"/Dockerfile"}""",
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None, deployedCommitSha: "abc123");

        Assert.Equal("Dockerfile", harness.PreviousDockerfilePath);
    }

    [Fact]
    public async Task EnsureAsync_HandsTheGeneratorNoPreviousPath_WhenNoBuildWasRecorded()
    {
        var detection = FakeDetection.For(NextUnit("apps/web"));
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps"}""",
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None, deployedCommitSha: "abc123");

        Assert.True(harness.Called);
        Assert.Null(harness.PreviousDockerfilePath);
    }

    [Fact]
    public async Task EnsureAsync_TakesTheFrameworkFromTheUnit_WhenTheTargetRecordsNone()
    {
        // With no framework on the target, SsrFrontendFrameworks.Inlines(null) said no, and a Vite
        // site that inlines VITE_API_URL stayed on Nixpacks with no build args at all.
        var detection = FakeDetection.For(ViteUnit("web", output: "web/dist"));
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: null,
            configJson: """{"role":"website","rootDirectory":"web"}""",
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None, deployedCommitSha: "abc123");

        Assert.True(harness.Called, "A Vite unit's build must be generated even when the target names no framework.");
        Assert.Equal("vite", harness.Framework);
        Assert.Contains("VITE_API_URL", harness.BuildTimeEnvKeys);
    }

    [Fact]
    public async Task EnsureAsync_ANextUnitGetsTheNextJsKeyConvention()
    {
        // Detection's slug is "next"; the wiring's own convention was written as "nextjs". Both are
        // accepted names, and the build must declare the key Next actually inlines.
        var detection = FakeDetection.For(NextUnit("apps/web"));
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: null,
            configJson: """{"role":"website","rootDirectory":"apps"}""",
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None, deployedCommitSha: "abc123");

        Assert.True(harness.Called);
        Assert.Contains("NEXT_PUBLIC_API_URL", harness.BuildTimeEnvKeys);
    }

    // ---- Plan item 1.41: no bound website unit, no generated Dockerfile -----------------------------

    [Fact]
    public async Task EnsureAsync_AnInconclusiveDetection_GeneratesNothing_AndSaysWhy()
    {
        // Detection that could not see enough is not an answer to build from. The configured directory
        // used to be, through the layout resolver's descent and a guess at whether the package.json it
        // landed on was this site's; now the site keeps its current build and the deploy log says why.
        var detection = FakeDetection.Inconclusive(NextUnit("apps/web"));
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "next",
            configJson: """{"role":"website","framework":"next","rootDirectory":"apps"}""",
            detection: detection);

        string? declined = null;
        var result = await harness.Provisioner.EnsureAsync(
            project, target, "main", CancellationToken.None, deployedCommitSha: "abc123", declined: line => declined = line);

        Assert.Null(result);
        Assert.False(harness.Called, "No Dockerfile may be generated for a site detection could not bind.");
        Assert.NotNull(declined);
        Assert.StartsWith("No Dockerfile was generated: DeployAt could not tell which app this target is (", declined);
        Assert.Contains("the tree listing was cut short", declined);
        Assert.EndsWith("The site builds with its current settings.", declined);
    }

    [Fact]
    public async Task EnsureAsync_NoUnit_GeneratesNothing_AndSaysWhy()
    {
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "next",
            configJson: """{"role":"website","framework":"next","rootDirectory":"apps"}""",
            detection: FakeDetection.NotRead());

        string? declined = null;
        var result = await harness.Provisioner.EnsureAsync(
            project, target, "main", CancellationToken.None, declined: line => declined = line);

        Assert.Null(result);
        Assert.False(harness.Called);
        Assert.Equal(
            "No Dockerfile was generated: DeployAt could not tell which app this target is "
            + "(the repository could not be read in this test). The site builds with its current settings.",
            declined);
    }

    [Fact]
    public async Task EnsureAsync_AServerUnitIsNotTakenForTheWebsite_AndNothingIsGenerated()
    {
        var server = NextUnit("api") with { Role = UnitRole.Server };
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "next",
            configJson: """{"role":"website","framework":"next","rootDirectory":"apps"}""",
            detection: FakeDetection.For(server));

        string? declined = null;
        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None, declined: line => declined = line);

        Assert.False(harness.Called);
        Assert.Contains("the bound app at 'api' is a Server, not a website", declined);
    }

    [Fact]
    public async Task EnsureAsync_NoUnitForASiteThatInlinesNothing_SaysNothing()
    {
        // A static HTML site never gets a generated Dockerfile; saying none was generated for it would
        // be a line on every deploy that tells the user nothing.
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "html",
            configJson: """{"role":"website","framework":"html","rootDirectory":"site"}""",
            detection: FakeDetection.NotRead());

        string? declined = null;
        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None, declined: line => declined = line);

        Assert.False(harness.Called);
        Assert.Null(declined);
    }

    [Fact]
    public async Task EnsureAsync_DetectsAtThePinnedCommit_AndReadsTheAppThere()
    {
        // DD-1 for both reads: detection and the generator see the commit Coolify builds.
        var detection = FakeDetection.For(NextUnit("apps/web"));
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "next",
            configJson: """{"role":"website","framework":"next","rootDirectory":"apps"}""",
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None, deployedCommitSha: "abc123");

        Assert.Equal(["abc123"], detection.Refs);
        Assert.Equal("abc123", harness.ReadRef);
    }

    [Fact]
    public async Task EnsureAsync_DetectsAtTheBranch_WhenTheDeploymentIsNotPinned()
    {
        var detection = FakeDetection.For(NextUnit("apps/web"));
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "next",
            configJson: """{"role":"website","framework":"next","rootDirectory":"apps"}""",
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.Equal(["main"], detection.Refs);
        Assert.Null(harness.ReadRef);
    }

    [Fact]
    public async Task EnsureAsync_PassesTheUnitsOutputRelativeToTheApp()
    {
        // Detection speaks repo-relative paths (D17); the generator copies the output from inside the
        // app directory. Handing it web/dist for an app at web would make the image serve
        // web/web/dist -- an empty root and a blank page.
        var detection = FakeDetection.For(ViteUnit("web", output: "web/dist"));
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "vite",
            configJson: """{"role":"website","framework":"vite","rootDirectory":"web"}""",
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.Equal("dist", harness.OutputDirectory);
    }

    [Fact]
    public async Task EnsureAsync_TheTargetsOwnSettingsWinOverTheUnits()
    {
        var detection = FakeDetection.For(ViteUnit("web", output: "web/dist"));
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "react",
            configJson: """
                {"role":"website","framework":"react","rootDirectory":"web","outputDirectory":"build",
                 "buildCommand":"npm run build:prod","installCommand":"npm install"}
                """,
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.Equal("web", harness.AppDirectory);
        Assert.Equal("react", harness.Framework);
        Assert.Equal("build", harness.OutputDirectory);
        Assert.Equal("npm run build:prod", harness.BuildCommand);
        Assert.Equal("npm install", harness.InstallCommand);
    }

    [Fact]
    public async Task EnsureAsync_UsesTheUnitsCommands_WhenTheTargetHasNone()
    {
        var detection = FakeDetection.For(ViteUnit("web", output: "web/dist"));
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "vite",
            configJson: """{"role":"website","framework":"vite","rootDirectory":"web"}""",
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.Equal("npm run build", harness.BuildCommand);
        Assert.Equal("npm ci", harness.InstallCommand);
    }

    /// <summary>The Next.js test app's Prisma migrations, settled by detection, reach its image (2026-12-15).</summary>
    [Fact]
    public async Task EnsureAsync_HandsTheGeneratorTheUnitsSettledReleaseCommand()
    {
        var unit = ViteUnit("web", output: "web/dist");
        unit = unit with { Run = unit.Run with { ReleaseCommand = Detected("npx prisma migrate deploy") } };
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "vite",
            configJson: """{"role":"website","framework":"vite","rootDirectory":"web"}""",
            detection: FakeDetection.For(unit));

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.Equal("npx prisma migrate deploy", harness.ReleaseCommand);
    }

    [Fact]
    public async Task EnsureAsync_DoesNotHandTheNpmImageAnotherPackageManagersCommand()
    {
        // The generated image installs with npm from package.json and package-lock.json alone; a
        // pnpm install there fails before the build starts. The generator's own npm choice stands.
        var unit = ViteUnit("web", output: "web/dist");
        unit = unit with
        {
            Build = unit.Build with
            {
                InstallCommand = Detected("pnpm install --frozen-lockfile"),
                BuildCommand = Detected("pnpm run build"),
            }
        };
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "vite",
            configJson: """{"role":"website","framework":"vite","rootDirectory":"web"}""",
            detection: FakeDetection.For(unit));

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.True(harness.Called);
        Assert.Null(harness.InstallCommand);
        Assert.Null(harness.BuildCommand);
    }

    [Fact]
    public async Task EnsureAsync_SaysWhenAWorkspaceMemberIsStillBuiltFromItsOwnDirectory()
    {
        // A workspace member installs from the workspace root, which the app-directory image never
        // sees. That build is unchanged here (workspace-context images are later work), but the user
        // is told, so a missing workspace package in the build log has an explanation beside it.
        var unit = NextUnit("apps/web");
        unit = unit with { Build = unit.Build with { BuildContext = Detected("") } };
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps"}""",
            detection: FakeDetection.For(unit));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("apps/web", harness.AppDirectory);
        Assert.Contains(
            "apps/web installs from the workspace at the repository root; DeployAt still builds it from apps/web",
            result.Notice);
    }

    [Fact]
    public async Task EnsureAsync_KeepsTheUnitBindingDetectionStored()
    {
        // Detection writes the target's binding; the build-switch record written after it must not put
        // back the config read before it.
        var detection = FakeDetection.For(NextUnit("apps/web"), storesBinding: true);
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps"}""",
            detection: detection);

        await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.Equal("apps/web", DeployTargetConfig.Parse(target.ConfigJson).DetectionUnitPath);
    }

    // ---- Plan item 2.3: the image installs with the unit's own package manager. ----

    private static WorkspaceRoot Workspace(string path, DetectedValue<string> manager, string? lockfile) =>
        new(path, Ecosystem.Node, manager, path.Length == 0 ? "package.json" : $"{path}/package.json", lockfile, [], []);

    private static DeployableUnit WithCommands(DeployableUnit unit, string install, string build, string start) =>
        unit with
        {
            Build = unit.Build with { InstallCommand = Detected(install), BuildCommand = Detected(build) },
            Run = unit.Run with { StartCommand = Detected(start) },
        };

    [Fact]
    public async Task EnsureAsync_ASinglePackagePnpmApp_IsBuiltWithPnpmAndItsLockfile()
    {
        // doc 13 §3.2 row 3: every generated image ran npm install, so a pnpm repository installed
        // without its lockfile -- whatever versions npm resolved that day, not the ones the app was
        // tested with. Detection already read the manager and the lockfile at the pinned commit.
        var unit = WithCommands(NextUnit("web"), "pnpm install --frozen-lockfile", "pnpm run build", "pnpm run start");
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "next",
            configJson: """{"role":"website","framework":"next","rootDirectory":"web"}""",
            detection: FakeDetection.For(unit, Workspace("web", Detected(PackageManagerNames.Pnpm), "web/pnpm-lock.yaml")));

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.True(harness.Called);
        Assert.Equal(PackageManagerNames.Pnpm, harness.PackageManager);
        Assert.Equal("pnpm-lock.yaml", harness.LockfileName);
        Assert.Equal("pnpm install --frozen-lockfile", harness.InstallCommand);
        Assert.Equal("pnpm run build", harness.BuildCommand);
        Assert.Equal("pnpm run start", harness.StartCommand);
    }

    [Fact]
    public async Task EnsureAsync_ASinglePackageNpmApp_HandsOverTheDetectedLockfile()
    {
        var (harness, project, target) = Create(
            storedKeys: null,
            framework: "next",
            configJson: """{"role":"website","framework":"next","rootDirectory":"web"}""",
            detection: FakeDetection.For(
                NextUnit("web"), Workspace("web", Detected(PackageManagerNames.Npm), "web/package-lock.json")));

        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.Equal(PackageManagerNames.Npm, harness.PackageManager);
        Assert.Equal("package-lock.json", harness.LockfileName);
        Assert.Equal("npm ci", harness.InstallCommand);
    }

    // ---- Plan item 2.10: a workspace member is built from its workspace root. ----

    /// <summary>A Next.js member at <paramref name="appRoot"/> of a workspace at the repository root.</summary>
    private static DeployableUnit Member(string appRoot, string build, string start = "pnpm run start")
    {
        var unit = WithCommands(NextUnit(appRoot), "pnpm install --frozen-lockfile", build, start);
        return unit with { Build = unit.Build with { BuildContext = Detected("") } };
    }

    [Fact]
    public async Task EnsureAsync_APnpmTurboMember_IsBuiltFromTheWorkspaceRoot()
    {
        // The member's install runs at the workspace root -- its lockfile, its pnpm-workspace.yaml, the
        // workspace packages it imports -- which an image of apps/web alone never sees: a pnpm/Turbo
        // site's build failed before it started. Detection already named the root and its manager.
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web"}""",
            detection: FakeDetection.For(
                Member("apps/web", "turbo run build --filter=web"),
                Workspace("", Detected(PackageManagerNames.Pnpm), "pnpm-lock.yaml")));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("apps/web", harness.AppDirectory);
        Assert.Equal("", harness.WorkspaceRootDirectory);
        Assert.Equal(PackageManagerNames.Pnpm, harness.PackageManager);
        Assert.Equal("pnpm-lock.yaml", harness.LockfileName);
        Assert.Equal("pnpm exec turbo run build --filter=web", harness.BuildCommand);
        Assert.Equal("pnpm run start", harness.StartCommand);

        // What Coolify was told, and what the config sync will keep telling it.
        Assert.Contains("\"base_directory\":\"/\"", harness.LastConfigSyncBody);
        Assert.Contains("\"dockerfile_location\":\"/apps/web/Dockerfile\"", harness.LastConfigSyncBody);
        var config = DeployTargetConfig.Parse(target.ConfigJson);
        Assert.Equal("/", config.BuildContextDirectory);
        Assert.Equal("/apps/web/Dockerfile", config.DockerfilePath);

        Assert.Contains(
            "apps/web builds from the workspace at the repository root: pnpm installs there, "
            + "then `pnpm exec turbo run build --filter=web` builds it.",
            result.Notice);
        Assert.DoesNotContain("still builds it from", result.Notice);
    }

    // ---- Plan item 2.26: the workspace image says what it did not use. ----

    /// <summary>A pnpm/Turbo member at apps/web of a workspace at the repository root.</summary>
    private static FakeDetection TurboMember() => FakeDetection.For(
        Member("apps/web", "turbo run build --filter=web"),
        Workspace("", Detected(PackageManagerNames.Pnpm), "pnpm-lock.yaml"));

    private const string MemberNoEngines = """{ "name": "web", "dependencies": { "next": "15.0.0" } }""";

    [Fact]
    public async Task EnsureAsync_AUsersDockerfileAtTheMemberPath_GetsNoWorkspaceLine()
    {
        // The user's own Dockerfile builds from apps/web with its own COPY lines; DeployAt's workspace
        // image is never generated. The deploy log used to say both "apps/web builds from the workspace"
        // and "Using your Dockerfile", and the first described a build that did not happen.
        var github = new Mock<IGitHubService>();
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), "tester", "Mirqab", "apps/web/package.json", "master", It.IsAny<CancellationToken>()))
            .ReturnsAsync(MemberNoEngines);
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), "tester", "Mirqab", "package.json", "master", It.IsAny<CancellationToken>()))
            .ReturnsAsync("""{ "name": "mono", "private": true }""");
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), "tester", "Mirqab", "apps/web/Dockerfile", "master", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(
                "FROM node:20-alpine\nWORKDIR /srv\nCOPY . .\nRUN npm ci && npm run build\nEXPOSE 4000\nCMD [\"node\", \"server.js\"]\n",
                "sha-user"));

        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web","installCommand":"pnpm i"}""",
            new ServerDockerfileProvisioner(github.Object, NullLogger<ServerDockerfileProvisioner>.Instance),
            TurboMember().WithSnapshot(SnapshotFixture.Repo("tester/Mirqab")
                .File("apps/web/package.json", MemberNoEngines)
                .Path("package.json")
                .Build()));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Contains("Using your Dockerfile at apps/web/Dockerfile", result.Notice);
        Assert.DoesNotContain("builds from the workspace", result.Notice);
        // Nor anything else about an image DeployAt did not build.
        Assert.DoesNotContain("Node 22 is used", result.Notice);
        Assert.DoesNotContain("Your install command", result.Notice);
    }

    [Theory]
    [InlineData(false, "Node 22 is used: package.json could not be read (FileNotRead).")]
    [InlineData(true, "Node 22 is used: package.json could not be read (Unreadable).")]
    public async Task EnsureAsync_AnUnreadableWorkspaceRootPackageJson_SaysNode22IsADefault(bool unreadable, string expected)
    {
        // The root's engines.node is the member's answer when it declares none. A root DeployAt could
        // not read used to fall back to Node 22 in silence, the same as a root that declares nothing.
        var snapshot = SnapshotFixture.Repo("tester/Mirqab").File("apps/web/package.json", MemberNoEngines);
        snapshot = unreadable
            ? snapshot.Unreadable("package.json", UnreadableReason.ReadFailed)
            : snapshot.Path("package.json");
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web"}""",
            detection: TurboMember().WithSnapshot(snapshot.Build()));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("", harness.WorkspaceRootDirectory);
        Assert.Contains(expected, result.Notice);
        Assert.DoesNotContain("declares engines.node", result.Notice);
    }

    [Fact]
    public async Task EnsureAsync_NeitherPackageJsonDeclaresEngines_SaysNode22IsADefault()
    {
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web"}""",
            detection: TurboMember().WithSnapshot(SnapshotFixture.Repo("tester/Mirqab")
                .File("apps/web/package.json", MemberNoEngines)
                .File("package.json", """{ "name": "mono", "private": true }""")
                .Build()));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains(
            "Node 22 is used: neither apps/web/package.json nor package.json declares engines.node.",
            result.Notice);
        Assert.DoesNotContain("could not be read", result.Notice);
    }

    [Theory]
    [InlineData("20")]
    // 22 declared is the same image as 22 defaulted, so only the declaration keeps the line away.
    [InlineData("22")]
    public async Task EnsureAsync_AMemberThatDeclaresItsNode_GetsNoNodeLine(string declared)
    {
        var engines = $$"""{ "name": "web", "engines": { "node": ">={{declared}}" }, "dependencies": { "next": "15.0.0" } }""";
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web"}""",
            detection: TurboMember().WithSnapshot(SnapshotFixture.Repo("tester/Mirqab")
                .File("apps/web/package.json", engines)
                .Path("package.json")
                .Build()));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("", harness.WorkspaceRootDirectory);
        Assert.DoesNotContain("Node 22 is used", result.Notice);
    }

    [Fact]
    public async Task EnsureAsync_AMembersConfiguredInstallCommand_IsSaidNotToBeUsed()
    {
        // A workspace member installs with the root's manager at the root; the target's own install
        // command was written for the app directory, and was dropped on this path without a word.
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web","installCommand":"pnpm install --no-frozen-lockfile"}""",
            detection: TurboMember());

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("", harness.WorkspaceRootDirectory);
        Assert.Null(harness.InstallCommand);
        Assert.Contains(
            "Your install command `pnpm install --no-frozen-lockfile` is not used: "
            + "a workspace member installs with pnpm at the repository root.",
            result.Notice);
    }

    [Theory]
    [InlineData(PackageManagerNames.Pnpm, "nx build web", "pnpm exec nx build web")]
    [InlineData(PackageManagerNames.Npm, "turbo run build --filter=web", "npx --no-install turbo run build --filter=web")]
    [InlineData(PackageManagerNames.Yarn, "turbo run build --filter=web", "yarn turbo run build --filter=web")]
    [InlineData(PackageManagerNames.Bun, "turbo run build --filter=web", "bunx turbo run build --filter=web")]
    [InlineData(PackageManagerNames.Pnpm, "pnpm run build", "pnpm --filter web run build")]
    [InlineData(PackageManagerNames.Npm, "npm run build", "npm run build --workspace=apps/web")]
    [InlineData(PackageManagerNames.Yarn, "yarn run build", "yarn workspace web run build")]
    [InlineData(PackageManagerNames.YarnBerry, "yarn run build", "yarn workspace web run build")]
    [InlineData(PackageManagerNames.Bun, "bun run build", "bun run --filter web build")]
    [InlineData(PackageManagerNames.Pnpm, "pnpm --filter web build", "pnpm --filter web build")]
    public async Task EnsureAsync_AMembersBuildCommand_RunsThroughTheWorkspacesManager(
        string manager, string detected, string expected)
    {
        // A bare orchestrator is not on the image's PATH, and the member's own `run build` at the root
        // would run the root's script -- so each is run the way the workspace's manager reaches it.
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web"}""",
            detection: FakeDetection.For(Member("apps/web", detected), Workspace("", Detected(manager), null)));

        await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.Equal("", harness.WorkspaceRootDirectory);
        Assert.Equal(expected, harness.BuildCommand);
    }

    [Fact]
    public async Task EnsureAsync_AMembersConfiguredBuildCommand_Wins()
    {
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web","buildCommand":"pnpm turbo build --filter=web..."}""",
            detection: FakeDetection.For(
                Member("apps/web", "turbo run build --filter=web"),
                Workspace("", Detected(PackageManagerNames.Pnpm), "pnpm-lock.yaml")));

        await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.Equal("", harness.WorkspaceRootDirectory);
        Assert.Equal("pnpm turbo build --filter=web...", harness.BuildCommand);
    }

    [Fact]
    public async Task EnsureAsync_AMemberWhoseManagerIsInconclusive_KeepsTheAppDirectoryImage_AndSaysWhy()
    {
        // "Could not look" is not "npm": a root install with a guessed manager is a different
        // dependency tree from the one the lockfile records.
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web"}""",
            detection: FakeDetection.For(
                Member("apps/web", "turbo run build --filter=web"),
                Workspace("", DetectedValue<string>.Inconclusive("'package.json' could not be read"), null)));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(harness.WorkspaceRootDirectory);
        Assert.Null(harness.BuildCommand);
        Assert.Equal("apps/web", result.BaseDirectory);
        Assert.Contains(
            "apps/web installs from the workspace at the repository root; DeployAt still builds it from apps/web",
            result.Notice);
        Assert.Contains("could not tell which package manager", result.Notice);
        Assert.Contains("'package.json' could not be read", result.Notice);
    }

    [Fact]
    public async Task EnsureAsync_AMemberWithNoNameToFilterBy_KeepsTheAppDirectoryImage_AndSaysWhy()
    {
        // `pnpm --filter <name>` needs the member's package name; without one there is no filtered
        // form to write, and running `pnpm run build` at the root would build the root instead.
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web"}""",
            detection: FakeDetection.For(
                Member("apps/web", "pnpm run build"),
                Workspace("", Detected(PackageManagerNames.Pnpm), "pnpm-lock.yaml"),
                unitName: null));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(harness.WorkspaceRootDirectory);
        Assert.Equal("apps/web", result.BaseDirectory);
        Assert.Contains("DeployAt still builds it from apps/web", result.Notice);
        Assert.Contains("apps/web/package.json declares no name", result.Notice);
    }

    [Fact]
    public async Task EnsureAsync_AMemberWithNoBuildCommand_KeepsTheAppDirectoryImage_AndSaysWhy()
    {
        var unit = Member("apps/web", "unused");
        unit = unit with { Build = unit.Build with { BuildCommand = DetectedValue<string>.Inconclusive("no build script") } };
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web"}""",
            detection: FakeDetection.For(unit, Workspace("", Detected(PackageManagerNames.Pnpm), "pnpm-lock.yaml")));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(harness.WorkspaceRootDirectory);
        Assert.Contains("DeployAt still builds it from apps/web", result.Notice);
        Assert.Contains("no build command", result.Notice);
    }

    [Fact]
    public async Task EnsureAsync_AnInconclusivePackageManager_FallsBackToNpm_AndSaysWhy()
    {
        // "Could not look" is not "npm": the deploy may go ahead on npm, but not silently.
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"web"}""",
            detection: FakeDetection.For(
                NextUnit("web"),
                Workspace("web", DetectedValue<string>.Inconclusive("'web/package.json' could not be read"), null)));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(harness.PackageManager is null or PackageManagerNames.Npm, $"got {harness.PackageManager}");
        Assert.Contains("package manager", result.Notice);
        Assert.Contains("'web/package.json' could not be read", result.Notice);
        Assert.Contains("npm", result.Notice);
    }

    // ---- Plan item 2.24: a lockfile must be the manager's; a root app's members go in before the install. ----

    /// <summary>A Next.js unit at <paramref name="appRoot"/> whose install detection did not settle,
    /// so the image installs with the generator's own default -- the path a foreign lockfile froze.</summary>
    private static DeployableUnit UnitWithNoInstall(string appRoot, string manager)
    {
        var runner = manager == PackageManagerNames.YarnBerry ? "yarn" : manager;
        var unit = WithCommands(NextUnit(appRoot), "unused", $"{runner} run build", $"{runner} run start");
        return unit with
        {
            Build = unit.Build with { InstallCommand = DetectedValue<string>.NotApplicable("not settled in this test") },
        };
    }

    [Fact]
    public async Task EnsureAsync_ALockfileThatIsNotTheManagers_IsDropped_AndTheDeployLogSaysSo()
    {
        // `packageManager: pnpm@9` with only package-lock.json committed: the image ran
        // `pnpm install --frozen-lockfile`, which refuses to run without pnpm-lock.yaml.
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"web"}""",
            detection: FakeDetection.For(
                UnitWithNoInstall("web", PackageManagerNames.Pnpm),
                Workspace("web", Detected(PackageManagerNames.Pnpm), "web/package-lock.json")));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(PackageManagerNames.Pnpm, harness.PackageManager);
        Assert.Null(harness.LockfileName);
        Assert.Contains(
            "package-lock.json is not pnpm's lockfile, so pnpm installs without one; commit pnpm-lock.yaml to pin versions.",
            result.Notice);
    }

    [Fact]
    public async Task EnsureAsync_AWorkspaceMember_DropsALockfileThatIsNotTheManagers()
    {
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"apps/web"}""",
            detection: FakeDetection.For(
                Member("apps/web", "turbo run build --filter=web"),
                Workspace("", Detected(PackageManagerNames.Pnpm), "yarn.lock")));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("", harness.WorkspaceRootDirectory);
        Assert.Null(harness.LockfileName);
        Assert.Contains(
            "yarn.lock is not pnpm's lockfile, so pnpm installs without one; commit pnpm-lock.yaml to pin versions.",
            result.Notice);
    }

    [Fact]
    public async Task EnsureAsync_TheManagersOwnLockfile_IsKept_AndNothingIsSaidAboutIt()
    {
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"web"}""",
            detection: FakeDetection.For(
                UnitWithNoInstall("web", PackageManagerNames.Pnpm),
                Workspace("web", Detected(PackageManagerNames.Pnpm), "web/pnpm-lock.yaml")));

        var result = await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.Equal("pnpm-lock.yaml", harness.LockfileName);
        Assert.DoesNotContain("lockfile", result?.Notice ?? string.Empty);
        Assert.False(harness.CopyTreeBeforeInstall);
    }

    [Fact]
    public async Task EnsureAsync_ARootAppWithWorkspaceMembers_HasItsTreeCopiedBeforeTheInstall()
    {
        // package.json declares workspaces ["packages/*"] and web/packages/ui is a member: installed
        // from package.json and the lockfile alone, the member's package.json is not in the image.
        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"web"}""",
            detection: FakeDetection.For(
                    UnitWithNoInstall("web", PackageManagerNames.Npm),
                    Workspace("web", Detected(PackageManagerNames.Npm), "web/package-lock.json"))
                .WithMembers("web/packages/ui"));

        await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.True(harness.Called);
        Assert.Null(harness.WorkspaceRootDirectory);
        Assert.True(harness.CopyTreeBeforeInstall);
    }

    /// <summary>
    /// The real generator behind the provisioner, reading <paramref name="packageJson"/> at
    /// web/package.json; returns the Dockerfile it committed.
    /// </summary>
    private static async Task<string> GeneratedDockerfileFor(FakeDetection detection, string packageJson)
    {
        string? committed = null;
        var github = new Mock<IGitHubService>();
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), "tester", "Mirqab", "web/package.json", "master", It.IsAny<CancellationToken>()))
            .ReturnsAsync(packageJson);
        github.Setup(g => g.UpsertFileAsync(
                It.IsAny<string>(), "tester", "Mirqab", "web/Dockerfile", It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string _, string content, string _, string _, string? _, CancellationToken _) =>
                committed = content)
            .ReturnsAsync("sha-new");

        var (harness, project, target) = CreateSwitchable(
            """{"role":"website","framework":"next","rootDirectory":"web"}""",
            new ServerDockerfileProvisioner(github.Object, NullLogger<ServerDockerfileProvisioner>.Instance),
            detection);

        await harness.Provisioner.EnsureAsync(project, target, "master", CancellationToken.None);

        Assert.NotNull(committed);
        return committed!.Replace("\r\n", "\n");
    }

    private const string NextPackageJson =
        """{ "name": "web", "engines": { "node": ">=22" }, "dependencies": { "next": "15.0.0" } }""";

    [Fact]
    public async Task EnsureAsync_APnpmAppWithOnlyPackageLock_InstallsWithoutTheFrozenFlag()
    {
        var dockerfile = await GeneratedDockerfileFor(
            FakeDetection.For(
                UnitWithNoInstall("web", PackageManagerNames.Pnpm),
                Workspace("web", Detected(PackageManagerNames.Pnpm), "web/package-lock.json")),
            NextPackageJson);

        Assert.Contains("RUN pnpm install\n", dockerfile);
        Assert.DoesNotContain("--frozen-lockfile", dockerfile);
    }

    [Fact]
    public async Task EnsureAsync_ARootAppWithWorkspaceMembers_GetsTheTreeFirstDockerfile()
    {
        var dockerfile = await GeneratedDockerfileFor(
            FakeDetection.For(
                    UnitWithNoInstall("web", PackageManagerNames.Npm),
                    Workspace("web", Detected(PackageManagerNames.Npm), "web/package-lock.json"))
                .WithMembers("web/packages/ui"),
            """{ "name": "web", "workspaces": ["packages/*"], "dependencies": { "next": "15.0.0" } }""");

        Assert.DoesNotContain("COPY package.json", dockerfile);
        Assert.True(
            dockerfile.IndexOf("COPY . .", StringComparison.Ordinal) is var copy and >= 0
            && copy < dockerfile.IndexOf("RUN npm ci || npm install", StringComparison.Ordinal),
            "the members' package.json files must be in the image before npm installs");
    }

    [Fact]
    public async Task EnsureAsync_APlainSinglePackage_KeepsTheCachedInstallLayer()
    {
        var dockerfile = await GeneratedDockerfileFor(
            FakeDetection.For(
                UnitWithNoInstall("web", PackageManagerNames.Npm),
                Workspace("web", Detected(PackageManagerNames.Npm), "web/package-lock.json")),
            NextPackageJson);

        var copyManifest = dockerfile.IndexOf("COPY package.json package-lock.json* ./", StringComparison.Ordinal);
        var install = dockerfile.IndexOf("RUN npm ci || npm install", StringComparison.Ordinal);
        var copyTree = dockerfile.IndexOf("COPY . .", StringComparison.Ordinal);
        Assert.True(copyManifest >= 0 && copyManifest < install && install < copyTree, dockerfile);
    }

    internal static DetectedValue<string> Detected(string value) =>
        DetectedValue<string>.Detected(value, 0.9, new Evidence("package.json", "test", "test", EvidenceTiers.OwnManifest));

    internal static DeployableUnit NextUnit(string appRoot) => new(
        appRoot,
        UnitRole.Website,
        Detected("next"),
        Detected("22"),
        new DetectedBuild(
            DetectedValue<Builder>.Detected(Builder.OwnedDockerfile, 0.9, new Evidence("package.json", "test", "test", EvidenceTiers.OwnManifest)),
            Detected(appRoot),
            Detected(appRoot),
            Detected("npm ci"),
            Detected("npm run build"),
            Detected($"{appRoot}/.next"),
            DetectedValue<string>.NotApplicable("no Dockerfile")),
        new DetectedRun(
            Detected("npm run start"),
            DetectedValue<int>.Defaulted(3000, "next listens on 3000 by default"),
            DetectedValue<string>.Defaulted("/", "the site root")),
        0.9,
        $"{appRoot}/package.json");

    private static DeployableUnit ViteUnit(string appRoot, string output)
    {
        var unit = NextUnit(appRoot);
        return unit with
        {
            Framework = Detected("vite"),
            Build = unit.Build with { OutputDirectory = Detected(output) },
            Run = unit.Run with { StartCommand = DetectedValue<string>.NotApplicable("served as files") },
        };
    }

    /// <summary>
    /// <see cref="IDetectionService"/> answering with one unit, recording each ref it was asked at.
    /// </summary>
    internal sealed class FakeDetection : IDetectionService
    {
        private readonly DeployableUnit? _unit;
        private readonly bool _inconclusive;
        private readonly bool _storesBinding;
        private WorkspaceRoot? _workspace;

        private FakeDetection(DeployableUnit? unit, bool inconclusive, bool storesBinding)
        {
            _unit = unit;
            _inconclusive = inconclusive;
            _storesBinding = storesBinding;
        }

        public List<string> Refs { get; } = [];

        public static FakeDetection For(DeployableUnit unit, bool storesBinding = false) => new(unit, false, storesBinding);

        /// <summary>
        /// The unit, recorded as a member of <paramref name="workspace"/> the way the mappers record it:
        /// a <see cref="Unit"/> for its manifest naming the workspace root it installs from.
        /// </summary>
        public static FakeDetection For(DeployableUnit unit, WorkspaceRoot workspace, string? unitName = "web") =>
            new(unit, false, false) { _workspace = workspace, _unitName = unitName };

        private string? _unitName = "web";

        private IReadOnlyList<string> _otherMembers = [];

        /// <summary>Other packages detection recorded as members of the same workspace.</summary>
        public FakeDetection WithMembers(params string[] appRoots)
        {
            _otherMembers = appRoots;
            return this;
        }

        private RepositorySnapshot? _snapshot;

        /// <summary>The repository as detection read it: which files it holds the text of.</summary>
        public FakeDetection WithSnapshot(RepositorySnapshot snapshot)
        {
            _snapshot = snapshot;
            return this;
        }

        /// <summary>An inconclusive run that still names a unit, so only the inconclusive flag can refuse it.</summary>
        public static FakeDetection Inconclusive(DeployableUnit unit) => new(unit, true, false);

        public static FakeDetection NotRead() => new(null, false, false);

        /// <summary>
        /// A Next.js website unit at whatever directory the target is configured at: what detection
        /// answers for the ordinary repository these tests describe, so a test about something else
        /// reaches the generator (plan item 1.41 builds only a bound unit).
        /// </summary>
        public static FakeDetection AtTheConfiguredDirectory() => new(null, false, false) { _atConfigured = true };

        private bool _atConfigured;

        public Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException("The website build asks for its target's unit.");

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException("The website build runs for a project that exists.");

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct)
        {
            Refs.Add(gitRef);
            var unit = _unit;
            if (unit is null && _atConfigured)
            {
                var configured = DeployTargetConfig.Parse(target.ConfigJson);
                unit = NextUnit(configured.ServiceDirectory ?? configured.RootDirectory ?? string.Empty);
            }

            if (unit is null)
                return Task.FromResult(new TargetDetection(null, null, null, "the repository could not be read in this test", false));

            IReadOnlyList<WorkspaceRoot> workspaces = _workspace is null ? [] : [_workspace];
            IReadOnlyList<Unit> units = _workspace is null
                ? []
                : [new Unit(unit.AppRoot, _unitName, Ecosystem.Node, unit.ManifestPath ?? $"{unit.AppRoot}/package.json",
                    _workspace.Path, UnitKind.Application, [], false, true),
                  .. _otherMembers.Select(root => new Unit(root, null, Ecosystem.Node, $"{root}/package.json",
                      _workspace.Path, UnitKind.Library, [], false, true))];
            var result = new DetectionResult(
                gitRef, 1, workspaces, units, [unit], [], [], _inconclusive,
                _inconclusive ? ["the tree listing was cut short"] : []);

            if (_storesBinding)
            {
                // What DetectionService does: the binding is written to the entity the caller holds.
                var config = DeployTargetConfig.Parse(target.ConfigJson);
                config.DetectionUnitPath = unit.AppRoot;
                target.ConfigJson = config.ToJson();
            }

            return Task.FromResult(new TargetDetection(_snapshot, result, unit, null, _storesBinding));
        }
    }

    /// <summary>
    /// Mirqab as the wizard's compose plan describes it: the client is what the browser reaches, the
    /// API is a sibling service inside the same compose file.
    /// </summary>
    private const string ComposeTargetConfig = """
        {"role":"website","framework":"angular","rootDirectory":"client",
         "outputDirectory":"dist/client/browser","buildCommand":"npm run build",
         "composeFileLocation":"docker-compose.coolify.yml","domainServiceName":"web",
         "composeServerDirectory":"src/Mirqab.Api","composeServerFramework":"dotnet"}
        """;

    /// <summary>
    /// Runs the provisioner far enough to see what it hands the generator. The generator mock
    /// returns null, which makes <c>EnsureAsync</c> stop before it needs a provider token or an
    /// HTTP call — the key list is already decided by then.
    /// </summary>
    private static async Task<IReadOnlyList<string>> CaptureBuildTimeEnvKeys(
        SsrWebsiteBuildProvisionerHarness harness,
        Project project,
        DeployTarget target)
    {
        await harness.Provisioner.EnsureAsync(project, target, "main", CancellationToken.None);
        Assert.True(harness.Called, "The Dockerfile generator was never reached.");
        return harness.BuildTimeEnvKeys;
    }

    private static (SsrWebsiteBuildProvisionerHarness, Project, DeployTarget) Create(
        string[]? storedKeys,
        string? framework,
        string? configJson = null,
        FakeDetection? detection = null)
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        db.Users.Add(new User
        {
            Id = UserId,
            GitHubId = 1,
            GitHubLogin = "tester",
            GitHubTokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.SaveChanges();

        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            Name = "yemenConnect",
            GitHubRepoFullName = "tester/yemenConnect",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            EnvironmentVariablesEncrypted = storedKeys is { Length: > 0 } ? [1] : null
        };

        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            ProviderName = "coolify",
            ProviderProjectId = "app-uuid",
            ConfigJson = configJson
                ?? $$"""{"role":"website","framework":"{{framework}}","serviceDirectory":"apps/web"}""",
            CreatedAt = DateTimeOffset.UtcNow
        };

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>()))
            .Returns(System.Text.Json.JsonSerializer.Serialize(
                (storedKeys ?? []).ToDictionary(k => k, _ => new { Value = "set", IsSecret = false })));

        var harness = new SsrWebsiteBuildProvisionerHarness();
        var dockerfiles = new Mock<IServerDockerfileProvisioner>();
        dockerfiles.Setup(d => d.EnsureSsrWebsiteDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .Callback(harness.Capture)
            .ReturnsAsync((ServerDockerfileResult?)null);

        harness.Provisioner = new SsrWebsiteBuildProvisioner(
            db,
            dockerfiles.Object,
            new DeployAI.Providers.Coolify.CoolifyProvider(new HttpClient()),
            Mock.Of<IProviderCredentialTokenService>(),
            encryption.Object,
            harness.Detection = detection ?? FakeDetection.AtTheConfiguredDirectory(),
            NullLogger<SsrWebsiteBuildProvisioner>.Instance);

        return (harness, project, target);
    }

    /// <summary>
    /// A provisioner that gets all the way through: a generator that produces a Dockerfile, a
    /// Coolify that accepts the build-pack switch, and a real relational database so the
    /// <c>UPDATE deploy_targets</c> actually executes.
    /// </summary>
    /// <remarks>
    /// SQLite rather than the in-memory provider on purpose. Every service here persists a target's
    /// configuration with <c>ExecuteSqlInterpolatedAsync</c>, which the in-memory provider refuses —
    /// so the write, and everything after it, has never been reachable from a test. That is why a
    /// missing in-memory assignment beside one of those writes survived to production.
    /// </remarks>
    private static (SsrWebsiteBuildProvisionerHarness, Project, DeployTarget) CreateSwitchable(
        string? configJson = null,
        IServerDockerfileProvisioner? realDockerfiles = null,
        FakeDetection? detection = null)
    {
        var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        connection.Open();
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(connection)
            .Options);
        db.Database.EnsureCreated();

        db.Users.Add(new User
        {
            Id = UserId,
            GitHubId = 1,
            GitHubLogin = "tester",
            GitHubTokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });

        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            Name = "Mirqab",
            GitHubRepoFullName = "tester/Mirqab",
            DefaultBranch = "master",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        var credential = new ProviderCredential
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            ProviderName = "coolify",
            Kind = CredentialKind.Deployment,
            TokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.ProviderCredentials.Add(credential);

        // Mirqab's real website target: Angular with a build command, which is what makes the
        // fallback resolve to Nixpacks rather than static.
        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            CredentialId = credential.Id,
            ProviderName = "coolify",
            ProviderProjectId = "app-uuid",
            ConfigJson = configJson ?? """
                {"role":"website","framework":"angular","rootDirectory":"client",
                 "outputDirectory":"dist/client/browser","buildCommand":"npm run build"}
                """,
            CreatedAt = DateTimeOffset.UtcNow
        };
        project.DeployTargets.Add(target);
        db.Projects.Add(project);
        db.SaveChanges();

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("{}");

        var harness = new SsrWebsiteBuildProvisionerHarness();
        var dockerfiles = new Mock<IServerDockerfileProvisioner>();
        dockerfiles.Setup(d => d.EnsureSsrWebsiteDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .Callback(harness.Capture)
            // The build runs where the generator was told the app is, as the real one resolves it
            // when it finds a package.json there. NodeMajor is what the real generator resolves from
            // package.json (engines, else its default) -- Mirqab declares no engines, so 22.
            // A workspace member is built from its root with the Dockerfile left beside the app, as the
            // real provisioner answers for one (plan item 2.10).
            .Returns((string _, string _, string _, string _, string appDirectory, string? _,
                      IReadOnlyList<string> _, string? _, string? _, string? _, string? _, CancellationToken _, string? _,
                      string? _, string? _, string? workspaceRoot, string? _, IReadOnlyCollection<string>? _, bool _, string? _) =>
                Task.FromResult<ServerDockerfileResult?>(workspaceRoot is null
                    ? new ServerDockerfileResult(appDirectory, "/Dockerfile", 3000, DockerfileProvisionOutcome.Updated, NodeMajor: 22)
                    : new ServerDockerfileResult(
                        workspaceRoot,
                        "/" + (workspaceRoot.Length == 0 ? appDirectory : appDirectory[(workspaceRoot.Length + 1)..]) + "/Dockerfile",
                        3000, DockerfileProvisionOutcome.Updated, NodeMajor: 22)));

        var coolify = new MockHttpMessageHandler();
        coolify.When(HttpMethod.Get, $"{CoolifyUrl}/api/v1/applications/app-uuid/envs")
            .Respond(System.Net.HttpStatusCode.OK, "application/json", "[]");
        coolify.When(HttpMethod.Patch, $"{CoolifyUrl}/api/v1/applications/app-uuid/envs/bulk")
            .Respond(async request =>
            {
                harness.EnvVarBodies += request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync();
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
                };
            });
        coolify.When(HttpMethod.Patch, $"{CoolifyUrl}/api/v1/applications/app-uuid")
            .Respond(async request =>
            {
                harness.LastConfigSyncBody = request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync();
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
                };
            });

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CoolifyCredentialStorage.Serialize(CoolifyUrl, "coolify-token"));

        harness.Provider = new DeployAI.Providers.Coolify.CoolifyProvider(coolify.ToHttpClient());
        harness.Provisioner = new SsrWebsiteBuildProvisioner(
            db,
            realDockerfiles ?? dockerfiles.Object,
            harness.Provider,
            tokens.Object,
            encryption.Object,
            harness.Detection = detection ?? FakeDetection.AtTheConfiguredDirectory(),
            NullLogger<SsrWebsiteBuildProvisioner>.Instance);

        return (harness, project, target);
    }

    private const string CoolifyUrl = "https://coolify.example.com";

    private sealed class SsrWebsiteBuildProvisionerHarness
    {
        public SsrWebsiteBuildProvisioner Provisioner { get; set; } = null!;
        public FakeDetection Detection { get; set; } = null!;
        public bool Called { get; set; }
        public IReadOnlyList<string> BuildTimeEnvKeys { get; set; } = [];
        public string? ReadRef { get; set; }
        public string? AppDirectory { get; set; }
        public string? Framework { get; set; }
        public string? BuildCommand { get; set; }
        public string? StartCommand { get; set; }
        public string? InstallCommand { get; set; }
        public string? OutputDirectory { get; set; }
        public string? PackageManager { get; set; }
        public string? LockfileName { get; set; }
        public string? WorkspaceRootDirectory { get; set; }
        public string? PreviousDockerfilePath { get; set; }
        public IReadOnlyCollection<string>? OtherUnitsDockerfilePaths { get; set; }
        public bool CopyTreeBeforeInstall { get; set; }
        public string? ReleaseCommand { get; set; }

        /// <summary>Everything the provisioner handed the Dockerfile generator.</summary>
        public void Capture(
            string githubToken, string owner, string repo, string branch, string appDirectory, string? framework,
            IReadOnlyList<string> keys, string? buildCommand, string? startCommand, string? installCommand,
            string? outputDirectory, CancellationToken cancellationToken, string? readRef,
            string? packageManager, string? lockfileName, string? workspaceRootDirectory,
            string? previousDockerfilePath, IReadOnlyCollection<string>? otherUnitsDockerfilePaths,
            bool copyTreeBeforeInstall, string? releaseCommand)
        {
            Called = true;
            ReleaseCommand = releaseCommand;
            CopyTreeBeforeInstall = copyTreeBeforeInstall;
            PreviousDockerfilePath = previousDockerfilePath;
            OtherUnitsDockerfilePaths = otherUnitsDockerfilePaths;
            WorkspaceRootDirectory = workspaceRootDirectory;
            PackageManager = packageManager;
            LockfileName = lockfileName;
            AppDirectory = appDirectory;
            Framework = framework;
            BuildTimeEnvKeys = keys;
            BuildCommand = buildCommand;
            StartCommand = startCommand;
            InstallCommand = installCommand;
            OutputDirectory = outputDirectory;
            ReadRef = readRef;
        }
        public DeployAI.Providers.Coolify.CoolifyProvider Provider { get; set; } = null!;
        public string LastConfigSyncBody { get; set; } = string.Empty;
        public string EnvVarBodies { get; set; } = string.Empty;
    }
}
