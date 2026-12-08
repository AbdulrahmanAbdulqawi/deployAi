using System.Net;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Coolify's <c>POST /deploy</c> has no commit parameter: the commit it builds is the application's
/// own <c>git_commit_sha</c>. These assert the two PATCHes that make an exact-commit deploy possible,
/// at the HTTP boundary.
/// </summary>
public class CoolifyCommitPinningTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    [Fact]
    public async Task PinCommitAsync_PatchesTheApplicationsBranchAndCommit()
    {
        var handler = new MockHttpMessageHandler();
        string? body = null;
        handler.Expect(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-uuid-1")
            .Respond(request =>
            {
                body = request.Content!.ReadAsStringAsync().Result;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });

        IProviderCommitPinning provider = new CoolifyProvider(handler.ToHttpClient());
        await provider.PinCommitAsync(Credentials, "app-uuid-1", "feature/login", "abc123", CancellationToken.None);

        handler.VerifyNoOutstandingExpectation();
        using var json = JsonDocument.Parse(body!);
        Assert.Equal("feature/login", json.RootElement.GetProperty("git_branch").GetString());
        Assert.Equal("abc123", json.RootElement.GetProperty("git_commit_sha").GetString());
    }

    [Fact]
    public async Task PinCommitAsync_WithNoCommit_PinsTheBranchHead()
    {
        // A null commit still points the app at the branch, and clears a pin an earlier deploy
        // failed to release — otherwise that stale commit is what this deploy would build.
        var handler = new MockHttpMessageHandler();
        string? body = null;
        handler.Expect(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-uuid-1")
            .Respond(request =>
            {
                body = request.Content!.ReadAsStringAsync().Result;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });

        IProviderCommitPinning provider = new CoolifyProvider(handler.ToHttpClient());
        await provider.PinCommitAsync(Credentials, "app-uuid-1", "main", null, CancellationToken.None);

        handler.VerifyNoOutstandingExpectation();
        using var json = JsonDocument.Parse(body!);
        Assert.Equal("main", json.RootElement.GetProperty("git_branch").GetString());
        Assert.Equal("HEAD", json.RootElement.GetProperty("git_commit_sha").GetString());
    }

    [Fact]
    public async Task PinCommitAsync_ThrowsWhenCoolifyRejectsThePin()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-uuid-1")
            .Respond(HttpStatusCode.UnprocessableEntity, "application/json", """{"message":"Validation failed."}""");

        IProviderCommitPinning provider = new CoolifyProvider(handler.ToHttpClient());

        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            provider.PinCommitAsync(Credentials, "app-uuid-1", "main", "abc123", CancellationToken.None));
        Assert.Contains("Validation failed", ex.Message);
    }

    [Fact]
    public async Task ReleaseCommitPinAsync_ResetsTheCommitToHeadAndLeavesTheBranchAlone()
    {
        var handler = new MockHttpMessageHandler();
        string? body = null;
        handler.Expect(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-uuid-1")
            .Respond(request =>
            {
                body = request.Content!.ReadAsStringAsync().Result;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });

        IProviderCommitPinning provider = new CoolifyProvider(handler.ToHttpClient());
        await provider.ReleaseCommitPinAsync(Credentials, "app-uuid-1", CancellationToken.None);

        handler.VerifyNoOutstandingExpectation();
        using var json = JsonDocument.Parse(body!);
        Assert.Equal("HEAD", json.RootElement.GetProperty("git_commit_sha").GetString());
        Assert.False(json.RootElement.TryGetProperty("git_branch", out _));
    }
}
