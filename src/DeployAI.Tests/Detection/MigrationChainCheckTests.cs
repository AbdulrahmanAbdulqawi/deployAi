using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Plan item 2.9, and the standing rule "validate the migration chain before deploying, not during":
/// a committed EF Core or Prisma chain that applies to no database is visible in the tree listing at
/// the pinned commit — the migration ids are in the file and directory names — so the deploy log can
/// say so before the build starts instead of the container failing at <c>Migrate()</c> minutes later.
/// Tree-only (DD-2): nothing here reads a migration's contents. "Could not list" stays distinct from
/// "clean chain" (the absence rule).
/// </summary>
public class MigrationChainCheckTests
{
    private static DeployableUnit DotnetUnit(string appRoot = "api", string? buildContext = null, string? manifest = null)
        => Unit(appRoot, manifest ?? $"{appRoot}/Api.csproj", "dotnet", buildContext);

    private static DeployableUnit NodeUnit(string appRoot = "server")
        => Unit(appRoot, RepositoryPath.Combine(appRoot, "package.json")!, "express", null);

    private static DeployableUnit Unit(string appRoot, string manifest, string framework, string? buildContext)
    {
        var evidence = new Evidence(appRoot, "test", "test", EvidenceTiers.OwnManifest);
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, evidence);
        DetectedValue<string> NotHere() => DetectedValue<string>.NotApplicable("not in this test");
        return new DeployableUnit(
            appRoot,
            UnitRole.Server,
            Str(framework),
            DetectedValue<string>.Defaulted("8", "test"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.OwnedDockerfile, 0.95, evidence),
                buildContext is null
                    ? DetectedValue<string>.Inconclusive("not settled in this test")
                    : Str(buildContext),
                Str(appRoot),
                NotHere(),
                NotHere(),
                NotHere(),
                NotHere()),
            new DetectedRun(NotHere(), DetectedValue<int>.NotApplicable("none"), DetectedValue<string>.Defaulted("/", "root")),
            0.95,
            manifest);
    }

    private static SnapshotFixture EfMigration(SnapshotFixture fixture, string dir, string stem, bool designer = true)
    {
        fixture.Path($"{dir}/{stem}.cs");
        if (designer)
            fixture.Path($"{dir}/{stem}.Designer.cs");
        return fixture;
    }

    private static SnapshotFixture CleanEfApp()
    {
        var f = SnapshotFixture.Repo("o/r").File("api/Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        EfMigration(f, "api/Migrations", "20240101120000_InitialCreate");
        EfMigration(f, "api/Migrations", "20240305093000_AddOrders");
        f.Path("api/Migrations/AppDbContextModelSnapshot.cs");
        return f;
    }

    // ---- EF Core ------------------------------------------------------------------------------------

    [Fact]
    public void ACleanEfChain_HasNoFindings()
    {
        Assert.Empty(MigrationChainCheck.Check(CleanEfApp().Build(), DotnetUnit()));
    }

    [Fact]
    public void TwoEfMigrationsWithTheSameId_AreAChainThatAppliesToNoDatabase()
    {
        var f = CleanEfApp();
        EfMigration(f, "api/Migrations", "20240305093000_AddInvoices");

        var finding = Assert.Single(MigrationChainCheck.Check(f.Build(), DotnetUnit()));

        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Equal("api/Migrations", finding.Path);
        Assert.Contains("two migrations share the id 20240305093000", finding.Message);
        Assert.Contains("api/Migrations/20240305093000_AddInvoices.cs", finding.Message);
        Assert.Contains("api/Migrations/20240305093000_AddOrders.cs", finding.Message);
        Assert.Contains("the chain applies to no database", finding.Message);
    }

    [Fact]
    public void TwoEfMigrationsWithTheSameName_WillNotCompile()
    {
        var f = CleanEfApp();
        EfMigration(f, "api/Migrations", "20240401000000_AddOrders");

        var finding = Assert.Single(MigrationChainCheck.Check(f.Build(), DotnetUnit()));

        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Contains("two migrations are both named AddOrders", finding.Message);
        Assert.Contains("the project will not compile", finding.Message);
    }

    [Fact]
    public void AnEfMigrationWithoutItsDesignerFile_IsSkippedSilentlyByEf()
    {
        var f = CleanEfApp();
        EfMigration(f, "api/Migrations", "20240401000000_AddRefunds", designer: false);

        var finding = Assert.Single(MigrationChainCheck.Check(f.Build(), DotnetUnit()));

        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Equal("api/Migrations/20240401000000_AddRefunds.cs", finding.Path);
        Assert.Contains("EF Core will not find api/Migrations/20240401000000_AddRefunds.cs", finding.Message);
        Assert.Contains(".Designer.cs (which carries the [Migration] attribute) is missing", finding.Message);
    }

    [Fact]
    public void TwoModelSnapshotsInOneMigrationsFolder_AreAFinding()
    {
        var f = CleanEfApp().Path("api/Migrations/OldAppDbContextModelSnapshot.cs");

        var finding = Assert.Single(MigrationChainCheck.Check(f.Build(), DotnetUnit()));

        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Contains("two model snapshots in api/Migrations", finding.Message);
    }

    [Fact]
    public void ADbContextInAReferencedProject_IsFoundThroughTheSettledBuildContext()
    {
        var f = SnapshotFixture.Repo("o/r")
            .File("src/Api/Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />")
            .File("src/Infrastructure/Infrastructure.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        EfMigration(f, "src/Infrastructure/Persistence/Migrations", "20240101120000_InitialCreate");
        EfMigration(f, "src/Infrastructure/Persistence/Migrations", "20240101120000_Seed");

        var findings = MigrationChainCheck.Check(f.Build(), DotnetUnit("src/Api", buildContext: "src", manifest: "src/Api/Api.csproj"));

        var finding = Assert.Single(findings);
        Assert.Contains("two migrations share the id 20240101120000", finding.Message);

        // Without a settled build context only the app root is searched, and the referenced project is not in it.
        Assert.Empty(MigrationChainCheck.Check(f.Build(), DotnetUnit("src/Api", manifest: "src/Api/Api.csproj")));
    }

    [Fact]
    public void ATruncatedMigrationsFolder_CouldNotBeChecked_NeverAClean()
    {
        var f = SnapshotFixture.Repo("o/r").File("api/Api.csproj", "<Project />");
        EfMigration(f, "api/Migrations", "20240101120000_InitialCreate");
        EfMigration(f, "api/Migrations", "20240101120000_Duplicate");
        f.Truncated("api/Migrations");

        var finding = Assert.Single(MigrationChainCheck.Check(f.Build(), DotnetUnit()));

        Assert.Equal(PreflightOutcome.CouldNotCheck, finding.Outcome);
        Assert.Equal("api/Migrations", finding.Path);
        Assert.Contains("the migrations in api/Migrations could not be listed in full, so the chain was not checked", finding.Message);
    }

    [Fact]
    public void AWholeTreeTruncation_CouldNotBeChecked_ForTheRegion()
    {
        var f = SnapshotFixture.Repo("o/r").File("api/Api.csproj", "<Project />").Truncated();

        var finding = Assert.Single(MigrationChainCheck.Check(f.Build(), DotnetUnit()));

        Assert.Equal(PreflightOutcome.CouldNotCheck, finding.Outcome);
        Assert.Equal("api", finding.Path);
    }

    [Fact]
    public void ATruncationOutsideTheRegion_DoesNotStopTheCheck()
    {
        var f = CleanEfApp().Path("web/package.json").Truncated("web");

        Assert.Empty(MigrationChainCheck.Check(f.Build(), DotnetUnit()));
    }

    [Fact]
    public void ANonDotnetUnit_IsNotEfChecked()
    {
        var f = SnapshotFixture.Repo("o/r").File("server/package.json", "{\"dependencies\":{\"express\":\"4\"}}");
        EfMigration(f, "server/Migrations", "20240101120000_A");
        EfMigration(f, "server/Migrations", "20240101120000_B");

        Assert.Empty(MigrationChainCheck.Check(f.Build(), NodeUnit()));
    }

    // ---- Prisma -------------------------------------------------------------------------------------

    private const string PrismaPackage = "{\"dependencies\":{\"@prisma/client\":\"5.0.0\"},\"devDependencies\":{\"prisma\":\"5.0.0\"}}";

    private static SnapshotFixture CleanPrismaApp() => SnapshotFixture.Repo("o/r")
        .File("server/package.json", PrismaPackage)
        .Path("server/prisma/schema.prisma")
        .Path("server/prisma/migrations/migration_lock.toml")
        .Path("server/prisma/migrations/20240101120000_init/migration.sql")
        .Path("server/prisma/migrations/20240305093000_orders/migration.sql");

    [Fact]
    public void ACleanPrismaChain_HasNoFindings()
    {
        Assert.Empty(MigrationChainCheck.Check(CleanPrismaApp().Build(), NodeUnit()));
    }

    [Fact]
    public void TwoPrismaMigrationsWithTheSameTimestamp_AreAChainFinding()
    {
        var f = CleanPrismaApp().Path("server/prisma/migrations/20240305093000_invoices/migration.sql");

        var finding = Assert.Single(MigrationChainCheck.Check(f.Build(), NodeUnit()));

        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Equal("server/prisma/migrations", finding.Path);
        Assert.Contains("two migrations share the id 20240305093000", finding.Message);
        Assert.Contains("server/prisma/migrations/20240305093000_invoices", finding.Message);
        Assert.Contains("server/prisma/migrations/20240305093000_orders", finding.Message);
    }

    [Fact]
    public void APrismaMigrationWithoutSql_FailsMigrateDeploy()
    {
        var f = CleanPrismaApp().Path("server/prisma/migrations/20240401000000_refunds/README.md");

        var finding = Assert.Single(MigrationChainCheck.Check(f.Build(), NodeUnit()));

        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Equal("server/prisma/migrations/20240401000000_refunds", finding.Path);
        Assert.Contains(
            "prisma migrate deploy fails on server/prisma/migrations/20240401000000_refunds: it has no migration.sql",
            finding.Message);
    }

    [Fact]
    public void PrismaDirectoriesThatAreNotMigrations_AreIgnored()
    {
        var f = CleanPrismaApp().Path("server/prisma/migrations/notes/README.md");

        Assert.Empty(MigrationChainCheck.Check(f.Build(), NodeUnit()));
    }

    [Fact]
    public void ANodeUnitWithoutPrisma_IsNotPrismaChecked()
    {
        var f = SnapshotFixture.Repo("o/r")
            .File("server/package.json", "{\"dependencies\":{\"express\":\"4\"}}")
            .Path("server/prisma/migrations/20240101120000_a/README.md");

        Assert.Empty(MigrationChainCheck.Check(f.Build(), NodeUnit()));
    }

    [Fact]
    public void ATruncatedPrismaMigrationsFolder_CouldNotBeChecked()
    {
        var f = CleanPrismaApp().Truncated("server/prisma/migrations");

        var finding = Assert.Single(MigrationChainCheck.Check(f.Build(), NodeUnit()));

        Assert.Equal(PreflightOutcome.CouldNotCheck, finding.Outcome);
        Assert.Equal("server/prisma/migrations", finding.Path);
        Assert.Contains("could not be listed in full, so the chain was not checked", finding.Message);
    }
}
