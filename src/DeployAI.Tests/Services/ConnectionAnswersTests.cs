using System.Net;
using DeployAI.Api.Controllers;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Providers.HetznerStorage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Services;

/// <summary>
/// What someone connecting or removing an account is told. A mistyped address came back as an unhandled
/// exception, "Something went wrong on our side", and a refused removal said only "one of your apps".
/// </summary>
public class ConnectionAnswersTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Mock<IDeploymentProvider> _provider = new();
    private readonly DeployAIDbContext _db = new(
        new DbContextOptionsBuilder<DeployAIDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Theory]
    [InlineData("coolify.example.com")]
    [InlineData("203.0.113.7:8000")]
    [InlineData("localhost")]
    public async Task An_address_without_its_start_is_explained_and_nothing_is_asked_or_saved(string address)
    {
        var ex = await Assert.ThrowsAsync<DeployAIException>(() => Connect(address));

        Assert.Equal("coolify_instance_url_invalid", ex.ErrorCode);
        Assert.Contains("https://", ex.Message);
        _provider.Verify(p => p.ValidateCredentialsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(await _db.ProviderCredentials.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_address_nothing_answers_at_is_named_and_not_saved(bool slow)
    {
        _provider.Setup(p => p.ValidateCredentialsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(slow ? new TaskCanceledException() : new HttpRequestException("No such host is known."));

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => Connect("https://coolfy.example.com"));

        Assert.Equal(ConnectionProbe.UnreachableCode, ex.ErrorCode);
        Assert.Contains("https://coolfy.example.com", ex.Message);
        Assert.Empty(await _db.ProviderCredentials.ToListAsync());
    }

    [Fact]
    public async Task A_request_the_person_gave_up_on_is_not_called_an_address_that_did_not_answer()
    {
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConnectionProbe.AskAsync(
            () => throw new OperationCanceledException(gone.Token), "Nothing answered.", gone.Token));
    }

    [Fact]
    public async Task A_refused_removal_names_the_apps_that_still_use_the_connection()
    {
        var id = Guid.NewGuid();
        _db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = id, UserId = _userId, ProviderName = ProviderNameValues.Coolify, Label = "My server",
            TokenEncrypted = [1], CreatedAt = DateTimeOffset.UtcNow
        });
        foreach (var name in new[] { "Flowers", "Bakery", "Studio" })
        {
            var project = new Project
            {
                Id = Guid.NewGuid(), UserId = _userId, Name = name, GitHubRepoFullName = $"anna/{name}",
                DefaultBranch = "main", CreatedAt = DateTimeOffset.UtcNow
            };
            _db.Projects.Add(project);
            _db.DeployTargets.Add(new DeployTarget
            {
                Id = Guid.NewGuid(), ProjectId = project.Id, ProviderName = ProviderNameValues.Coolify, CredentialId = id,
                ProviderProjectId = "app", ConfigJson = "{}", CreatedAt = DateTimeOffset.UtcNow
            });
        }
        await _db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => Controller().Delete(id, CancellationToken.None));

        Assert.Equal("credential_in_use", ex.ErrorCode);
        Assert.StartsWith("Bakery, Flowers and 1 more still use this connection", ex.Message);
        Assert.Single(await _db.ProviderCredentials.ToListAsync());
    }

    /// <summary>The real storage client, because which exception it lets out is the thing in question.</summary>
    [Fact]
    public async Task A_storage_address_nothing_answers_at_reaches_the_probe_as_unreachable()
    {
        var handler = new MockHttpMessageHandler();
        handler.When("*").Throw(new HttpRequestException("No such host is known."));
        var storage = new HetznerStorageProvider(new FixedClientFactory(handler));
        var token = StorageCredentialStorage.Serialize("https://fsn1.example.com", "fsn1", "key", "secret");

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => ConnectionProbe.AskAsync(
            () => storage.ValidateCredentialsAsync(new ProviderCredentials(token), CancellationToken.None),
            "Nothing answered.", CancellationToken.None));

        Assert.Equal(ConnectionProbe.UnreachableCode, ex.ErrorCode);
    }

    private Task<IActionResult> Connect(string address) => Controller().Create(
        new CredentialsController.CreateCredentialRequest(ProviderNameValues.Coolify, "token", "My server", address),
        CancellationToken.None);

    private CredentialsController Controller()
    {
        _provider.Setup(p => p.ProviderName).Returns(ProviderNameValues.Coolify);
        _provider.Setup(p => p.DisplayName).Returns("Coolify");
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.GetProvider(ProviderNameValues.Coolify)).Returns(_provider.Object);
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(u => u.UserId).Returns(_userId);
        return new CredentialsController(
            _db, currentUser.Object, factory.Object, Mock.Of<IEncryptionService>(),
            Mock.Of<IProviderCredentialTokenService>(), Mock.Of<IPlatformConnectionService>());
    }

    private sealed class FixedClientFactory(MockHttpMessageHandler handler) : Amazon.Runtime.HttpClientFactory
    {
        public override HttpClient CreateHttpClient(Amazon.Runtime.IClientConfig clientConfig) => new(handler, disposeHandler: false);
    }
}
