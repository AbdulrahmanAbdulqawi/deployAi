using DeployAI.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DeployAI.Tests.Data;

/// <summary>
/// Plan item 5.1: environments become first-class. The migration that adds their columns must also give
/// every existing project a production environment in the same step — a project that is never deployed
/// again would otherwise have no environment forever, and the every-deploy ensure only reaches the ones
/// that are. Read as the SQL <c>Migrate()</c> will run against Npgsql; no connection is opened.
/// </summary>
public sealed class EnvironmentsMigrationTests : IDisposable
{
    private readonly DeployAIDbContext _db = new(new DbContextOptionsBuilder<DeployAIDbContext>()
        .UseNpgsql("Host=unused")
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options);

    public void Dispose() => _db.Dispose();

    private string Script()
    {
        var ids = _db.GetService<IMigrationsAssembly>().Migrations.Keys.Order(StringComparer.Ordinal).ToList();
        var id = ids.SingleOrDefault(m => m.EndsWith("_AddEnvironments", StringComparison.Ordinal));
        Assert.True(id is not null, "No migration named AddEnvironments is in the chain.");
        var previous = ids[ids.IndexOf(id!) - 1];
        return _db.GetService<IMigrator>().GenerateScript(previous, id);
    }

    [Fact]
    public void TheMigration_AddsTheEnvironmentColumns_AndLinksDeploymentsToAnEnvironment()
    {
        var script = Script();

        foreach (var column in new[] { "CoolifyEnvironmentName", "CoolifyEnvironmentUuid", "PullRequestNumber", "HeadBranch", "HeadSha", "ExpiresAt", "UpdatedAt", "RemovedAt" })
            Assert.Contains($"ALTER TABLE environments ADD \"{column}\"", script);
        Assert.Contains("ALTER TABLE deployments ADD \"EnvironmentId\" uuid", script);
        Assert.Contains("FOREIGN KEY (\"EnvironmentId\") REFERENCES environments", script);
    }

    [Fact]
    public void TheMigration_GivesEveryProjectWithoutOne_AProductionEnvironment()
    {
        var script = Script();

        Assert.Contains("INSERT INTO environments", script);
        Assert.Contains("'production'", script);
        Assert.Contains("NOT EXISTS", script);
        // Targets the app model never reached are attached to that production in the same step.
        Assert.Contains("UPDATE deploy_targets", script);
    }
}
