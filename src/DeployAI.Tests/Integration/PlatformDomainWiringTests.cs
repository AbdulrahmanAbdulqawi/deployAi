using DeployAI.Api.Services;
using DeployAI.Api.Services.Checks;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 6.6 through the real host: the operator's DNS account binds from <c>Platform__DnsProvider</c>
/// and <c>Platform__DnsCredentials__*</c>, a half or wrong configuration fails at boot naming the key, and
/// every consumer of the per-app address (the domain service, the deploy runner, the sweep, teardown)
/// resolves with it rather than silently with nothing.
/// </summary>
public class PlatformDomainWiringTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _factory;

    public PlatformDomainWiringTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    private WebApplicationFactory<Program> Host(string? provider = "cloudflare", string? tokenField = "token") =>
        _factory.WithWebHostBuilder(b =>
        {
            if (provider is not null)
            {
                b.UseSetting("Platform:DnsProvider", provider);
            }

            if (tokenField is not null)
            {
                b.UseSetting($"Platform:DnsCredentials:{tokenField}", "operator-dns-secret-6-6");
            }
        });

    [Fact]
    public void TheOperatorsDns_BindsFromEnvironmentKeys_AndEveryConsumerResolves()
    {
        using var app = Host();
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;

        Assert.True(services.GetRequiredService<IPlatformDomainService>().IsConfigured);
        Assert.NotNull(services.GetRequiredService<DeploymentJobRunner>());
        Assert.NotNull(services.GetRequiredService<ProjectHealthMonitorJob>());
        Assert.NotNull(services.GetRequiredService<IProjectTeardownService>());
        Assert.Contains(services.GetServices<IProjectCheckContributor>(), c => c is DomainHealthCheck);
    }

    [Fact]
    public async Task ANameUnderDeployAtCom_CannotBeAttachedByHand_ThroughTheWiredDomainService()
    {
        using var app = Host();
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var userId = Guid.NewGuid();
        var credential = new ProviderCredential { Id = Guid.NewGuid(), UserId = userId, ProviderName = "coolify", TokenEncrypted = [1] };
        var project = new Project { Id = Guid.NewGuid(), UserId = userId, Name = "Shop", GitHubRepoFullName = "o/shop" };
        var target = new DeployTarget
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, CredentialId = credential.Id, ProviderName = "coolify",
            ProviderProjectId = "app-1", ConfigJson = """{"role":"website"}"""
        };
        db.Users.Add(new User { Id = userId, GitHubId = Random.Shared.NextInt64(1, long.MaxValue), GitHubLogin = "u" });
        db.ProviderCredentials.Add(credential);
        db.Projects.Add(project);
        db.DeployTargets.Add(target);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => scope.ServiceProvider.GetRequiredService<IDomainService>()
            .AttachAsync(userId, project.Id, target.Id, "someone-k3x9q2.deployat.com", CancellationToken.None));

        Assert.Equal("domain_reserved", ex.ErrorCode);
    }

    [Fact]
    public void AnUnknownDnsProvider_FailsStartup_NamingTheKey()
    {
        using var app = Host(provider: "nonesuch");

        var ex = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("Platform__DnsProvider", ex.ToString());
        Assert.DoesNotContain("operator-dns-secret-6-6", ex.ToString());
    }

    [Fact]
    public void AProviderFieldThatIsNotSet_FailsStartup_NamingTheKey()
    {
        using var app = Host(provider: "porkbun", tokenField: "apiKey");

        var ex = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("Platform__DnsCredentials__secretApiKey", ex.ToString());
        Assert.DoesNotContain("operator-dns-secret-6-6", ex.ToString());
    }
}
