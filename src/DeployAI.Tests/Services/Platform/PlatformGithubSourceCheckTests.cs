using DeployAI.Api.Services;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Moq;

namespace DeployAI.Tests.Services.Platform;

/// <summary>
/// Review of 6.7: apps created on DeployAt's servers before every app was forced onto DeployAt's one GitHub
/// App keep the source they were made with, and Coolify's PATCH has no field to change it. The deploy log
/// names the old source instead of leaving the app quietly on it.
/// </summary>
public class PlatformGithubSourceCheckTests
{
    private static (PlatformGithubSourceCheck Check, Mock<IGithubAppSourceReader> Reader) Create(ApplicationSourceRead read)
    {
        var reader = new Mock<IGithubAppSourceReader>();
        reader.Setup(r => r.ReadApplicationSourceAsync(It.IsAny<ProviderCredentials>(), "app-1", "gh-deployat", It.IsAny<CancellationToken>()))
            .ReturnsAsync(read);
        var provider = reader.As<IDeploymentProvider>();
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.GetProvider("coolify")).Returns(provider.Object);
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("token");

        var check = new PlatformGithubSourceCheck(
            factory.Object, tokens.Object,
            Microsoft.Extensions.Options.Options.Create(new PlatformOptions { GithubAppUuid = "gh-deployat" }));
        return (check, reader);
    }

    private static ProviderCredential Credential(bool platform) =>
        new() { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), ProviderName = "coolify", IsPlatform = platform };

    [Fact]
    public async Task AnAppStillOnAnOldSource_IsNamedInTheLog()
    {
        var (check, _) = Create(new ApplicationSourceRead(ApplicationSourceMatch.Elsewhere, "Coolify's Public GitHub source"));

        var line = await check.CheckOnDeployAsync(Credential(platform: true), "app-1", CancellationToken.None);

        Assert.NotNull(line);
        Assert.Contains("Coolify's Public GitHub source", line);
    }

    [Fact]
    public async Task AnAppOnDeployAtsGithubApp_SaysNothing()
    {
        var (check, _) = Create(new ApplicationSourceRead(ApplicationSourceMatch.ThatApp, "the GitHub App DeployAt"));

        Assert.Null(await check.CheckOnDeployAsync(Credential(platform: true), "app-1", CancellationToken.None));
    }

    [Fact]
    public async Task ASourceCoolifyDoesNotName_SaysItCouldNotCheck_NotThatAllIsWell()
    {
        var (check, _) = Create(new ApplicationSourceRead(ApplicationSourceMatch.Unknown, "no source fields"));

        var line = await check.CheckOnDeployAsync(Credential(platform: true), "app-1", CancellationToken.None);

        Assert.Contains("could not check", line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AUsersOwnCoolify_IsNeverAsked()
    {
        var (check, reader) = Create(new ApplicationSourceRead(ApplicationSourceMatch.Elsewhere, "x"));

        Assert.Null(await check.CheckOnDeployAsync(Credential(platform: false), "app-1", CancellationToken.None));
        reader.VerifyNoOtherCalls();
    }
}
