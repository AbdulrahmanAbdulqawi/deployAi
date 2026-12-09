using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Three incidents in one day were this gap, all found by something breaking rather than by a check:
/// an API crash-looped on "Jwt configuration missing" until Coolify gave up at ten attempts; a merge
/// that introduced a Media module needing Storage:* took every route down; and Tickets:SigningKey
/// 500'd every Events request while the app looked healthy. The build was green and the migration
/// chain valid in all three — the fault was between the code and the target, where nothing looked.
/// </summary>
public class RequiredConfigurationCheckTests
{
    private const string Owner = "tester";
    private const string Repo = "yemenConnect";
    private const string Branch = "main";

    /// <summary>yemenConnect's own shape: empty leaves are keys the app expects to be given.</summary>
    private const string Appsettings = """
        {
          "Jwt": { "SigningKey": "" },
          "Tickets": { "SigningKey": "" },
          "Storage": { "Endpoint": "", "Bucket": "yemenhub-media" },
          "Tenancy": { "DefaultTenantId": "01900000-0000-7000-8000-000000000001" }
        }
        """;

    [Fact]
    public async Task NamesTheSettingsDeclaredWithNoValueThatTheAppDoesNotHave()
    {
        // The exact three, against an app that has none of them.
        // Worded as "declares", not "needs": the first real run reported a setting the app defines
        // and never reads, so a prediction of failure would have been wrong the very first time.
        var result = await Check(present: []);

        Assert.False(result.Inconclusive);
        Assert.Contains("Jwt__SigningKey", result.Missing);
        Assert.Contains("Tickets__SigningKey", result.Missing);
        Assert.Contains("Storage__Endpoint", result.Missing);
        Assert.Contains("if the app reads any of them, it will fail", result.Message);
    }

    [Fact]
    public async Task IgnoresSettingsThatAlreadyCarryTheirOwnValue()
    {
        // Storage__Bucket and Tenancy__DefaultTenantId have values in the file, so the app has an
        // answer already. Warning about them is noise, and noise trains people to ignore the check.
        var result = await Check(present: []);

        Assert.DoesNotContain("Storage__Bucket", result.Missing);
        Assert.DoesNotContain("Tenancy__DefaultTenantId", result.Missing);
    }

    [Fact]
    public async Task SaysNothingIsMissingWhenTheAppHasEverything()
    {
        var result = await Check(present: ["Jwt__SigningKey", "Tickets__SigningKey", "Storage__Endpoint"]);

        Assert.Empty(result.Missing);
        Assert.False(result.Inconclusive);
        Assert.Contains("all present", result.Message);
    }

    [Fact]
    public async Task MatchesKeyNamesWithoutCaringAboutCase()
    {
        var result = await Check(present: ["JWT__SIGNINGKEY", "tickets__signingkey", "storage__endpoint"]);

        Assert.Empty(result.Missing);
    }

    [Fact]
    public async Task DoesNotAskForSettingsTheRuntimeSupplies()
    {
        var result = await Check(
            present: [],
            appsettings: """{ "ASPNETCORE_URLS": "", "PORT": "", "Jwt": { "SigningKey": "" } }""");

        Assert.DoesNotContain("ASPNETCORE_URLS", result.Missing);
        Assert.DoesNotContain("PORT", result.Missing);
    }

    /// <summary>
    /// yemenConnect's real pair of files. appsettings.json has no Jwt, Tickets or Bootstrap section
    /// at all — those live only in the Development file — which is why the check built to catch a
    /// crash-loop on "Jwt configuration missing" said nothing about Jwt on the very repository that
    /// crash-looped.
    /// </summary>
    private const string BaseAppsettings = """
        {
          "Logging": { "LogLevel": { "Default": "Information" } },
          "ConnectionStrings": { "Postgres": "Host=localhost;Database=yemenhub" },
          "Storage": { "Endpoint": "", "Bucket": "yemenhub-media" }
        }
        """;

    private const string DevelopmentAppsettings = """
        {
          "Logging": { "LogLevel": { "Default": "Information" } },
          "ConnectionStrings": { "Postgres": "Host=localhost;Database=yemenhub" },
          "Jwt": { "Issuer": "yemenhub-dev", "SigningKey": "dev-only-key" },
          "Tickets": { "SigningKey": "dev-only-ticket-key" },
          "Storage": { "Endpoint": "http://localhost:9000", "Bucket": "yemenhub-media" }
        }
        """;

    [Fact]
    public async Task NamesASectionConfiguredOnlyForDevelopmentThatTheAppHasNothingFrom()
    {
        var result = await Check(
            present: ["Storage__Endpoint"],
            appsettings: BaseAppsettings,
            developmentAppsettings: DevelopmentAppsettings);

        Assert.Contains("Jwt", result.UnconfiguredSections!);
        Assert.Contains("Tickets", result.UnconfiguredSections!);
        Assert.Contains("appsettings.Development.json", result.Message);
        Assert.Contains("not\ndefaults for production".Replace("\n", " "), result.Message);
    }

    [Fact]
    public async Task StaysQuietAboutASectionTheAppHasAnySettingFrom()
    {
        // Section-level on purpose. An app carrying Jwt__SigningKey plainly has its Jwt section
        // configured; naming the leaves it does not carry (Issuer, Audience) would report keys whose
        // defaults live in a C# options class DeployAI cannot read — noise, and noise is what teaches
        // people to skip the line the one time it matters.
        var result = await Check(
            present: ["Storage__Endpoint", "Jwt__SigningKey", "Tickets__SigningKey"],
            appsettings: BaseAppsettings,
            developmentAppsettings: DevelopmentAppsettings);

        Assert.Empty(result.UnconfiguredSections ?? []);
    }

    [Fact]
    public async Task DoesNotTreatADevelopmentValueAsIfTheKeyWereAlreadyAnswered()
    {
        // The trap in reading the file at all: Jwt__SigningKey has a value there, so counting it as
        // a default would turn the one secret that must be supplied into one that looks handled.
        // Names are taken from that file; values never are.
        var result = await Check(
            present: [],
            appsettings: BaseAppsettings,
            developmentAppsettings: DevelopmentAppsettings);

        Assert.Contains("Jwt", result.UnconfiguredSections!);
        Assert.DoesNotContain("Jwt__SigningKey is set", result.Message ?? string.Empty);
    }

    [Fact]
    public async Task IgnoresSectionsTheFrameworkOwns()
    {
        // Logging and ConnectionStrings appear in every appsettings file ever written. Reporting
        // them would bury the one line that matters.
        var result = await Check(
            present: [],
            appsettings: """{ "Storage": { "Bucket": "b" } }""",
            developmentAppsettings: """{ "Logging": { "LogLevel": {} }, "Kestrel": { "Endpoints": {} } }""");

        Assert.Empty(result.UnconfiguredSections ?? []);
    }

    [Fact]
    public async Task ReportsThatItCouldNotCheck_RatherThanThatNothingIsMissing()
    {
        // The distinction this whole check depends on. "Nothing missing" is safe to deploy on;
        // "I could not compare" is not, and they must never render the same.
        var result = await Check(present: [], listThrows: new InvalidOperationException("401"));

        Assert.True(result.Inconclusive);
        Assert.Empty(result.Missing);
        Assert.Contains("Could not check", result.Message);
        Assert.Contains("will fail once it starts", result.Message);
    }

    [Fact]
    public async Task ReportsThatItCouldNotCheck_WhenTheRepositoryCannotBeRead()
    {
        var result = await Check(present: [], repositoryUnreadable: true);

        Assert.True(result.Inconclusive);
        Assert.Contains("could not read", result.Message);
    }

    private const string PinnedSha = "4f2a9c1e8b7d6a5f4e3d2c1b0a9f8e7d6c5b4a39";

    [Fact]
    public async Task ReadsTheAppsettingsAtTheBoundUnitsAppRoot_TwoLevelsDown_AtThePinnedSha()
    {
        // TicketHub's shape: the target is configured as "backend" and the API is backend/src/Api. The
        // resolver looks one level down, found backend/src holding only directories, and the check
        // said it could not check. Detection bound the unit; the check reads where the unit is, and at
        // the commit being deployed rather than at whatever the branch head has become.
        const string api = "backend/src/Api";
        var github = new Mock<IGitHubService>();
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), Owner, Repo, api + "/appsettings.json", PinnedSha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Appsettings);

        var unit = DetectionUnitBindingTests.Deployable(api, UnitRole.Server) with { ManifestPath = api + "/Api.csproj" };
        var bound = new BoundUnitLayout(
            new RepositoryLayout("backend/src", api, api + "/Api.csproj", [api, "backend/src", ""], [api]),
            BoundLayoutSource.Detection, unit, null);

        var result = await Check(present: [], github: github, bound: bound, gitRef: PinnedSha, configJson: BackendConfig);

        Assert.False(result.Inconclusive, result.Message);
        Assert.Contains("Jwt__SigningKey", result.Missing);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), Branch, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecordsThatABlindAnswerHadNoDetectedUnitToReadThrough()
    {
        // Two different problems to chase: no unit was read through and the configured folder could not
        // be read, versus a bound unit whose directory could not be read. The stored reason says which.
        var db = NewDatabase();
        var result = await Check(present: [], repositoryUnreadable: true, db: db);

        Assert.True(result.Inconclusive);
        var manifest = await db.TargetConfigManifests.SingleAsync();
        Assert.True(manifest.WasInconclusive);
        Assert.Contains("no detected unit", manifest.InconclusiveReason);
        Assert.Contains("'backend/src'", manifest.InconclusiveReason);
    }

    [Fact]
    public async Task AnUnboundTarget_CouldNotCheck_AndSaysWhy_RatherThanReportingNothingMissing()
    {
        // Plan item 1.41: with no unit there is no layout to read through. The resolver used to supply
        // one by guessing, and a guess that missed the app read as "this code needs no settings".
        var github = new Mock<IGitHubService>(MockBehavior.Strict);
        var unbound = new BoundUnitLayout(
            new RepositoryLayout("backend", "backend", null, ["backend"], []),
            BoundLayoutSource.Unbound,
            null,
            "Two apps could be this target: 'api-one' (server), 'api-two' (server). Choose which one it deploys.");

        var result = await Check(present: [], github: github, bound: unbound, configJson: BackendConfig);

        Assert.True(result.Inconclusive);
        Assert.Empty(result.Missing);
        Assert.Contains("DeployAt could not tell which app this target is", result.Message);
        Assert.Contains("Choose which one it deploys", result.Message);
        github.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AStoredBlindReasonFitsItsColumn_WhateverTheFallbackSaid()
    {
        // The fallback reason is built from detection's own messages -- every inconclusive reason
        // joined, every deployable it found listed, or a raw exception message -- and has no bound.
        // Appended to the blind reason it overran InconclusiveReason's 512 characters; on PostgreSQL
        // the save threw, the catch only logged, and the sweep went on comparing against the previous
        // deploy's manifest: "could not look" silently kept the last good answer. The in-memory
        // database enforces no length, so the bound is asserted here rather than trusted to the column.
        var db = NewDatabase();
        var longFallback = "Detection failed: " + string.Concat(Enumerable.Repeat("'some/unit' (server), ", 40));
        Assert.True(longFallback.Length > 600);

        var result = await Check(present: [], repositoryUnreadable: true, db: db, fallbackReason: longFallback);

        Assert.True(result.Inconclusive);
        var manifest = await db.TargetConfigManifests.SingleAsync();
        Assert.True(manifest.WasInconclusive);
        Assert.NotNull(manifest.InconclusiveReason);
        Assert.True(manifest.InconclusiveReason!.Length <= 512, $"stored {manifest.InconclusiveReason.Length} characters");
        Assert.StartsWith($"could not read {Owner}/{Repo}@{Branch}", manifest.InconclusiveReason);
        // The raw fallback reason -- possibly an exception message -- is logged, not shown to the user
        // by the sweep's message.
        Assert.DoesNotContain("Detection failed", manifest.InconclusiveReason);
    }

    private const string BackendConfig = """{"role":"server","rootDirectory":"backend"}""";

    // ---- What the framework itself requires (plan item 2.20) -------------------------------------

    /// <summary>
    /// A Phoenix app bound at the repository root. Phoenix reads its settings in config/runtime.exs, which
    /// the env scan does not read, so nothing but the framework says SECRET_KEY_BASE is required -- and a
    /// release without it raises at boot, every time.
    /// </summary>
    private static BoundUnitLayout BoundAt(string framework)
    {
        var unit = DetectionUnitBindingTests.Deployable("", UnitRole.Server) with
        {
            ManifestPath = "mix.exs",
            Framework = DetectedValue<string>.Detected(framework, 0.9,
                new Evidence("mix.exs", "test", "test", EvidenceTiers.OwnManifest)),
        };
        return new BoundUnitLayout(new RepositoryLayout("", "", "mix.exs", [""], [""]), BoundLayoutSource.Detection, unit, null);
    }

    [Fact]
    public async Task APhoenixAppWithoutSecretKeyBase_ListsItAsMissing_WithWhy()
    {
        var result = await Check(present: ["DATABASE_URL"], github: new Mock<IGitHubService>(), bound: BoundAt("phoenix"));

        Assert.Equal(["SECRET_KEY_BASE"], result.Missing);
        Assert.False(result.Inconclusive, result.Message);
        Assert.Contains("Phoenix refuses to start in production without SECRET_KEY_BASE", result.Message);
    }

    [Fact]
    public async Task APhoenixAppWithSecretKeyBase_IsMissingNothing()
    {
        var result = await Check(present: ["SECRET_KEY_BASE"], github: new Mock<IGitHubService>(), bound: BoundAt("phoenix"));

        Assert.Empty(result.Missing);
        // SECRET_KEY_BASE is there, but no configuration file was read: "could not check the rest", never
        // "nothing missing".
        Assert.True(result.Inconclusive, result.Message);
    }

    [Fact]
    public async Task ANonPhoenixApp_IsNeverAskedForSecretKeyBase()
    {
        var plug = await Check(present: [], github: new Mock<IGitHubService>(), bound: BoundAt("plug"));
        var rails = await Check(present: [], github: new Mock<IGitHubService>(), bound: BoundAt("rails"));
        var dotnet = await Check(present: []);

        Assert.DoesNotContain("SECRET_KEY_BASE", plug.Missing);
        Assert.DoesNotContain("SECRET_KEY_BASE", rails.Missing);
        Assert.DoesNotContain("SECRET_KEY_BASE", dotnet.Missing);
        // Nothing read and nothing the framework requires is still "could not check", never "nothing missing".
        Assert.True(plug.Inconclusive);
    }

    private static DeployAIDbContext NewDatabase() => new(new DbContextOptionsBuilder<DeployAIDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private static async Task<RequiredConfigurationResult> Check(
        string[] present,
        string? appsettings = null,
        Exception? listThrows = null,
        bool repositoryUnreadable = false,
        string? developmentAppsettings = null,
        Mock<IGitHubService>? github = null,
        BoundUnitLayout? bound = null,
        string gitRef = Branch,
        string configJson = """{"role":"server","serviceDirectory":"backend/src"}""",
        DeployAIDbContext? db = null,
        string fallbackReason = "no unit in this test")
    {
        db ??= NewDatabase();

        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            GitHubTokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.SaveChanges();

        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = "yemenConnect",
            GitHubRepoFullName = $"{Owner}/{Repo}",
            DefaultBranch = Branch,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            ProviderName = "coolify",
            ProviderProjectId = "api-uuid",
            ConfigJson = configJson,
            CreatedAt = DateTimeOffset.UtcNow
        };
        project.DeployTargets.Add(target);

        var repository = github is not null;
        github ??= new Mock<IGitHubService>();
        if (!repositoryUnreadable && !repository)
        {
            // The nested shape: backend/src holds project directories, the API one level down.
            github.Setup(g => g.ListAllContentsAsync(
                    It.IsAny<string>(), Owner, Repo, "backend/src", Branch, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new GitHubContentItem("YemenHub.Api", "backend/src/YemenHub.Api", "dir")]);
            github.Setup(g => g.ListAllContentsAsync(
                    It.IsAny<string>(), Owner, Repo, "backend/src/YemenHub.Api", Branch, It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new GitHubContentItem("YemenHub.Api.csproj", "backend/src/YemenHub.Api/YemenHub.Api.csproj", "file"),
                    new GitHubContentItem("appsettings.json", "backend/src/YemenHub.Api/appsettings.json", "file")
                ]);
            if (developmentAppsettings is not null)
            {
                github.Setup(g => g.GetFileContentAsync(
                        It.IsAny<string>(), Owner, Repo, "backend/src/YemenHub.Api/appsettings.Development.json",
                        Branch, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(developmentAppsettings);
            }
            github.Setup(g => g.GetFileContentAsync(
                    It.IsAny<string>(), Owner, Repo, "backend/src/YemenHub.Api/YemenHub.Api.csproj", Branch, It.IsAny<CancellationToken>()))
                .ReturnsAsync("""<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""");
            github.Setup(g => g.GetFileContentAsync(
                    It.IsAny<string>(), Owner, Repo, "backend/src/YemenHub.Api/appsettings.json", Branch, It.IsAny<CancellationToken>()))
                .ReturnsAsync(appsettings ?? Appsettings);
        }

        var reader = new RepositoryFileReader(github.Object);

        // The source as the deploy sees it. Unless a test binds a unit, it is the layout these tests
        // always read through: the API one level below the configured backend/src, or -- when the
        // repository cannot be read -- a layout that read nothing. These were produced by the layout
        // resolver over the mocked listings until plan item 1.45 deleted it; they are written out now.
        var layout = repositoryUnreadable
            ? new RepositoryLayout("backend/src", "backend/src", null, ["backend/src", ""], [])
            : new RepositoryLayout(
                "backend/src", "backend/src/YemenHub.Api", "backend/src/YemenHub.Api/YemenHub.Api.csproj",
                ["backend/src/YemenHub.Api", "backend/src", ""], ["backend/src", "backend/src/YemenHub.Api"]);
        var source = new Mock<IBoundUnitLayoutSource>();
        source.Setup(s => s.ResolveAsync(It.IsAny<Project>(), target, gitRef, "gh-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(bound ?? new BoundUnitLayout(layout, BoundLayoutSource.Detection, null, fallbackReason));

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("gh-token");

        var management = new Mock<IProviderManagement>();
        var setup = management.Setup(m => m.ListEnvVarsAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
        if (listThrows is not null)
        {
            setup.ThrowsAsync(listThrows);
        }
        else
        {
            setup.ReturnsAsync(present
                .Select(k => new ProviderEnvVar(Guid.NewGuid().ToString(), k, "v", ProviderEnvVarTypes.Plain, [], false))
                .ToList());
        }

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement(It.IsAny<string>())).Returns(management.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var check = new RequiredConfigurationCheck(
            db, source.Object, reader, new EnvVarDetector(),
            factory.Object, tokens.Object, encryption.Object,
            NullLogger<RequiredConfigurationCheck>.Instance);

        return await check.CheckAsync(project, target, gitRef, CancellationToken.None);
    }
}
