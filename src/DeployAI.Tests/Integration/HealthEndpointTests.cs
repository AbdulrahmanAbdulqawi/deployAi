using System.Net;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Hangfire;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DeployAI.Tests.Integration;

public class HealthEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly HttpClient _client;

    public HealthEndpointTests(DeployAIWebApplicationFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Health_ReturnsOk()
    {
        var response = await _client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadAsStringAsync();
        Assert.Contains("DeployAI", payload);
    }

    [Fact]
    public async Task DatabaseHealth_ReturnsOk_WithTableCounts()
    {
        var response = await _client.GetAsync("/api/health/db");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"ok\"", payload);
        Assert.Contains("migrationsApplied", payload);
        Assert.Contains("users", payload);
        Assert.Contains("projects", payload);
    }

    /// <summary>
    /// The ProjectSettingsSaveTests 500, reproduced once in 30 parallel integration runs (plan item
    /// 1.30): <c>ObjectDisposedException: LoggerFactory</c> while building <c>BackgroundJobClient</c>
    /// for the projects controller. Hangfire's log provider is process-static, and each host's
    /// <c>AddHangfire</c> pointed it at that host's own logger factory, so once any other test class's
    /// host was disposed, the next host to build a job client logged through a dead factory.
    /// </summary>
    [Fact]
    public async Task AnotherFactoryBeingDisposed_DoesNotBreakThisOnesJobClient()
    {
        await using var survivor = new DeployAIWebApplicationFactory();
        survivor.Services.GetRequiredService<IGlobalConfiguration>();

        var disposed = new DeployAIWebApplicationFactory();
        disposed.Services.GetRequiredService<IGlobalConfiguration>();
        await disposed.DisposeAsync();

        Assert.NotNull(survivor.Services.GetRequiredService<IBackgroundJobClient>());
    }

    /// <summary>
    /// Every integration class gets its own factory, and xUnit runs those classes in parallel. When
    /// every factory named the same InMemory database, one class's seeded rows and saves landed in
    /// another class's host mid-test (plan item 1.30, the intermittent ProjectSettingsSaveTests 500).
    /// </summary>
    [Fact]
    public async Task TwoFactories_DoNotShareADatabase()
    {
        await using var first = new DeployAIWebApplicationFactory();
        await using var second = new DeployAIWebApplicationFactory();
        var userId = Guid.NewGuid();

        using (var scope = first.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Users.Add(new User
            {
                Id = userId,
                GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
                GitHubLogin = $"user-{userId:N}",
                GitHubTokenEncrypted = [1],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        using (var scope = second.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            Assert.False(await db.Users.AnyAsync(u => u.Id == userId));
        }

        using (var scope = first.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            Assert.True(await db.Users.AnyAsync(u => u.Id == userId));
        }
    }
}

/// <summary>
/// One host per integration class. Each instance owns its database: xUnit runs the classes in
/// parallel, and when every factory named one InMemory database, one class's seeded rows and saves
/// landed in another's host mid-test (plan item 1.30).
/// </summary>
public class DeployAIWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _databaseName = $"DeployAI_Test_{Guid.NewGuid():N}";
    private readonly InMemoryDatabaseRoot _databaseRoot = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll(typeof(DbContextOptions<DeployAIDbContext>));
            services.AddDbContext<DeployAIDbContext>(options =>
                IgnoreOneProviderPerHost(options.UseInMemoryDatabase(_databaseName, _databaseRoot)));
        });
    }

    /// <summary>
    /// Every test host builds its own EF internal service provider (its own database root and logger
    /// factory), and EF throws on the 21st one in a process. Plan 2.1 added the 21st host and the full
    /// suite went red on whichever integration test happened to build it — passing alone, failing
    /// together. A provider per host is the isolation 1.30 asked for, so the warning is noise here.
    /// </summary>
    internal static DbContextOptionsBuilder IgnoreOneProviderPerHost(DbContextOptionsBuilder options) =>
        options.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
}
