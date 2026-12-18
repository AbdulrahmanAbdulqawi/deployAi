using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static DeployAI.Tests.Integration.OperatorFleetEndpointTests;

namespace DeployAI.Tests.Integration;

/// <summary>
/// What Settings tells a person about their own account. The notifications page said emails go to "the
/// address on your GitHub account" to people GitHub gave us no address for, and on servers with no mail set
/// up, so nobody learned why nothing arrived.
/// </summary>
public class AccountEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _factory;

    public AccountEndpointTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    private WebApplicationFactory<Program> Host(string? smtpHost) => _factory.WithWebHostBuilder(b =>
    {
        b.UseSetting("Email:Enabled", "true");
        b.UseSetting("Email:SmtpHost", smtpHost ?? string.Empty);
    });

    [Theory]
    [InlineData("anna@example.com", "smtp.example.com", "anna@example.com", true)]
    [InlineData(null, "smtp.example.com", null, true)]
    [InlineData("anna@example.com", null, "anna@example.com", false)]
    public async Task ThePreferences_SayWhereEmailsGo_AndWhetherAnyCanBeSent(
        string? saved, string? smtpHost, string? expectedAddress, bool expectedCanSend)
    {
        await using var app = Host(smtpHost);
        var client = Client(app, await SeedAsync(app, saved));

        foreach (var response in new[]
        {
            await client.GetAsync("/api/notifications/preferences"),
            await client.PutAsJsonAsync("/api/notifications/preferences", new { emailOnSuccess = false, emailOnFailure = true })
        })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(expectedAddress, doc.RootElement.GetProperty("emailAddress").GetString());
            Assert.Equal(expectedCanSend, doc.RootElement.GetProperty("canSendEmail").GetBoolean());
        }
    }

    [Fact]
    public async Task TheAccount_NamesWhoIsSignedIn_AndOnlyToThem()
    {
        await using var app = Host(null);
        var user = await SeedAsync(app, null);

        var raw = await Client(app, user).GetStringAsync("/api/account");
        Assert.Equal("anna-account", JsonDocument.Parse(raw).RootElement.GetProperty("gitHubLogin").GetString());

        using var nobody = await app.CreateClient().GetAsync("/api/account");
        Assert.Equal(HttpStatusCode.Unauthorized, nobody.StatusCode);
    }

    private static async Task<Guid> SeedAsync(WebApplicationFactory<Program> app, string? email)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var user = new User
        {
            Id = Guid.NewGuid(), GitHubId = Random.Shared.NextInt64(1, long.MaxValue), GitHubLogin = "anna-account",
            Email = email, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }
}
