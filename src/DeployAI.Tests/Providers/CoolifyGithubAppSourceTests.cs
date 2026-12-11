using System.Net;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Plan item 6.7 at the Coolify boundary: the one GitHub App every app on DeployAt's servers builds
/// through — whether Coolify lists it, where a user installs it, and whether its installation can read a
/// repository. Recorded payloads only; the shape of <c>GET /github-apps</c> beyond <c>uuid</c>, <c>id</c>
/// and <c>is_public</c> (its <c>name</c> and <c>html_url</c>) is from Coolify's model and unverified live.
/// </summary>
public class CoolifyGithubAppSourceTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = $"{InstanceUrl}/api/v1";
    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private const string Listing = """
        [{ "id": 0, "uuid": "public-gh", "name": "Public GitHub", "is_public": true, "html_url": "https://github.com" },
         { "id": 7, "uuid": "gh-deployat", "name": "DeployAt Builds", "is_public": false, "html_url": "https://github.com" }]
        """;

    private static CoolifyProvider Provider(MockHttpMessageHandler handler) => new(handler.ToHttpClient());

    [Fact]
    public async Task AListedApp_IsFound_WithTheInstallUrlGitHubServesForItsName()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);

        var result = await Provider(handler).FindGithubAppAsync(Credentials, "gh-deployat", CancellationToken.None);

        Assert.Equal(GithubAppSourceLookup.Listed, result.Lookup);
        Assert.Equal("gh-deployat", result.App!.Uuid);
        Assert.Equal("DeployAt Builds", result.App.Name);
        Assert.Equal("https://github.com/apps/deployat-builds/installations/new", result.App.InstallUrl);
    }

    [Fact]
    public async Task AnUuidCoolifyDoesNotList_IsNotListed()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);

        var result = await Provider(handler).FindGithubAppAsync(Credentials, "gh-gone", CancellationToken.None);

        Assert.Equal(GithubAppSourceLookup.NotListed, result.Lookup);
        Assert.Null(result.App);
    }

    /// <summary>Coolify's built-in "Public GitHub" has no installation; naming it as the source builds nothing private.</summary>
    [Fact]
    public async Task ThePublicGitHubEntry_IsNotAUsableSource()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);

        var result = await Provider(handler).FindGithubAppAsync(Credentials, "public-gh", CancellationToken.None);

        Assert.Equal(GithubAppSourceLookup.NotListed, result.Lookup);
        Assert.Contains("Public GitHub", result.Detail);
    }

    [Fact]
    public async Task AListingCoolifyWillNotGive_IsUnreadable_NotNotListed()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond(HttpStatusCode.InternalServerError);

        var result = await Provider(handler).FindGithubAppAsync(Credentials, "gh-deployat", CancellationToken.None);

        Assert.Equal(GithubAppSourceLookup.Unreadable, result.Lookup);
        Assert.DoesNotContain(InstanceUrl, result.Detail);
    }

    [Fact]
    public async Task ARepositoryTheInstallationLists_CanBeRead_AskedByTheAppsNumericId()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);
        var repositories = handler.When(HttpMethod.Get, $"{Api}/github-apps/7/repositories")
            .Respond("application/json", """{ "repositories": [{ "full_name": "Acme/Shop" }] }""");

        var access = await Provider(handler).CanGithubAppReadAsync(Credentials, "gh-deployat", "acme/shop", CancellationToken.None);

        Assert.Equal(GithubAppRepositoryAccess.CanRead, access);
        Assert.Equal(1, handler.GetMatchCount(repositories));
    }

    [Fact]
    public async Task ARepositoryMissingFromTheInstallation_CannotBeRead()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);
        handler.When(HttpMethod.Get, $"{Api}/github-apps/7/repositories")
            .Respond("application/json", """{ "repositories": [{ "full_name": "acme/other" }] }""");

        var access = await Provider(handler).CanGithubAppReadAsync(Credentials, "gh-deployat", "acme/shop", CancellationToken.None);

        Assert.Equal(GithubAppRepositoryAccess.CannotRead, access);
    }

    [Fact]
    public async Task ARepositoryListCoolifyWillNotGive_IsUnknown_NotCannotRead()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);
        handler.When(HttpMethod.Get, $"{Api}/github-apps/7/repositories").Respond(HttpStatusCode.InternalServerError);

        var access = await Provider(handler).CanGithubAppReadAsync(Credentials, "gh-deployat", "acme/shop", CancellationToken.None);

        Assert.Equal(GithubAppRepositoryAccess.Unknown, access);
    }

    [Fact]
    public async Task AnAppCoolifyDoesNotList_CannotRead()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);

        var access = await Provider(handler).CanGithubAppReadAsync(Credentials, "gh-gone", "acme/shop", CancellationToken.None);

        Assert.Equal(GithubAppRepositoryAccess.CannotRead, access);
    }

    // ---- review of 6.7: apps created before the forced source keep their old one ----------------
    // Coolify's PATCH /applications/{uuid} does not list github_app_uuid (docs/research/coolify-api.md
    // §2.1: it is a discriminator of the private-github-app create endpoint), so DeployAt cannot move an
    // app; it reads source_type / source_id (Laravel's morph columns, unverified live) and says so.

    [Fact]
    public async Task AnAppBuiltThroughTheGithubApp_IsThatApp()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);
        handler.When(HttpMethod.Get, $"{Api}/applications/app-1")
            .Respond("application/json", """{ "uuid": "app-1", "source_type": "App\\Models\\GithubApp", "source_id": 7 }""");

        var read = await Provider(handler).ReadApplicationSourceAsync(Credentials, "app-1", "gh-deployat", CancellationToken.None);

        Assert.Equal(ApplicationSourceMatch.ThatApp, read.Match);
    }

    [Fact]
    public async Task AnAppOnThePublicSource_IsElsewhere_AndNamesIt()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);
        handler.When(HttpMethod.Get, $"{Api}/applications/app-1")
            .Respond("application/json", """{ "uuid": "app-1", "source_type": "App\\Models\\GithubApp", "source_id": 0 }""");

        var read = await Provider(handler).ReadApplicationSourceAsync(Credentials, "app-1", "gh-deployat", CancellationToken.None);

        Assert.Equal(ApplicationSourceMatch.Elsewhere, read.Match);
        Assert.Contains("Public GitHub", read.Source);
    }

    [Fact]
    public async Task AnAppWhoseSourceCoolifyDoesNotSay_IsUnknown()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);
        handler.When(HttpMethod.Get, $"{Api}/applications/app-1").Respond("application/json", """{ "uuid": "app-1" }""");

        var read = await Provider(handler).ReadApplicationSourceAsync(Credentials, "app-1", "gh-deployat", CancellationToken.None);

        Assert.Equal(ApplicationSourceMatch.Unknown, read.Match);
    }

    private static string RepositoryPage(int count) =>
        "{ \"repositories\": [" +
        string.Join(",", Enumerable.Range(1, count).Select(i => $"{{ \"full_name\": \"acme/repo-{i}\" }}")) +
        "] }";

    /// <summary>
    /// The installation listing is one unpaged GET; GitHub pages installation repositories at 30 by default
    /// and 100 at most. A full page that lacks the repository says nothing about page two, and answering
    /// CannotRead there hard-blocks the create for a repository the installation may well read.
    /// </summary>
    [Theory]
    [InlineData(100)]
    [InlineData(30)]
    public async Task AFullPageWithoutTheRepository_IsUnknown_NotCannotRead(int pageSize)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);
        handler.When(HttpMethod.Get, $"{Api}/github-apps/7/repositories")
            .Respond("application/json", RepositoryPage(pageSize));

        var access = await Provider(handler).CanGithubAppReadAsync(Credentials, "gh-deployat", "acme/shop", CancellationToken.None);

        Assert.Equal(GithubAppRepositoryAccess.Unknown, access);
    }

    [Fact]
    public async Task AListingShorterThanItsTotalCount_WithoutTheRepository_IsUnknown()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);
        handler.When(HttpMethod.Get, $"{Api}/github-apps/7/repositories")
            .Respond("application/json", """{ "total_count": 140, "repositories": [{ "full_name": "acme/other" }] }""");

        var access = await Provider(handler).CanGithubAppReadAsync(Credentials, "gh-deployat", "acme/shop", CancellationToken.None);

        Assert.Equal(GithubAppRepositoryAccess.Unknown, access);
    }

    [Fact]
    public async Task AFullPageThatContainsTheRepository_CanStillBeRead()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", Listing);
        handler.When(HttpMethod.Get, $"{Api}/github-apps/7/repositories")
            .Respond("application/json", RepositoryPage(100));

        var access = await Provider(handler).CanGithubAppReadAsync(Credentials, "gh-deployat", "acme/repo-57", CancellationToken.None);

        Assert.Equal(GithubAppRepositoryAccess.CanRead, access);
    }
}
