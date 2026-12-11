using System.Net;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Plan item 3.48 (b). Coolify's application payload names its environment only by a numeric id,
/// so placing a database beside an app walks every project's environments to find it. A project
/// whose environments could not be listed used to be skipped silently: the walk then missed, the
/// ensure returned null, and the deploy read that as "nothing to provision" — so a deploy said
/// nothing while the database the app needed was never created. A miss with unread projects is
/// "could not look", not "found nothing", and must say so.
/// </summary>
public class CoolifyDatabasePlacementTests
{
    private const string Api = "https://coolify.example.com/api/v1";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize("https://coolify.example.com", "coolify-token"));

    // As Coolify returns it: no project_uuid / environment_name, only the numeric environment id.
    private const string ApplicationJson = """
        { "uuid": "app-api", "name": "My API", "server_uuid": "server-1", "environment_id": 7 }
        """;

    private static (MockHttpMessageHandler Handler, MockedRequest AnyPost) Handler(bool firstProjectReadable)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-api").Respond("application/json", ApplicationJson);
        handler.When(HttpMethod.Get, $"{Api}/databases").Respond("application/json", "[]");
        handler.When(HttpMethod.Get, $"{Api}/projects").Respond("application/json", """
            [ { "uuid": "proj-a", "name": "A" }, { "uuid": "proj-b", "name": "B" } ]
            """);
        if (firstProjectReadable)
        {
            handler.When(HttpMethod.Get, $"{Api}/projects/proj-a/environments")
                .Respond("application/json", """[ { "id": 3, "uuid": "env-a", "name": "production" } ]""");
        }
        else
        {
            handler.When(HttpMethod.Get, $"{Api}/projects/proj-a/environments")
                .Respond(HttpStatusCode.InternalServerError, "application/json", """{ "message": "boom" }""");
        }

        // Neither readable project lists environment 7.
        handler.When(HttpMethod.Get, $"{Api}/projects/proj-b/environments")
            .Respond("application/json", """[ { "id": 9, "uuid": "env-b", "name": "production" } ]""");
        var anyPost = handler.When(HttpMethod.Post, "*")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "db-new" }""");
        return (handler, anyPost);
    }

    private static Task<ProvisionedDatabaseService?> EnsureAsync(CoolifyProvider provider, string which) => which switch
    {
        "postgres" => provider.EnsurePostgresAsync(Credentials, "app-api", null, CancellationToken.None),
        "redis" => provider.EnsureRedisAsync(Credentials, "app-api", CancellationToken.None),
        _ => ((IProviderDatastoreProvisioning)provider).EnsureDatastoreAsync(
            Credentials, "app-api", DatastoreEngine.MySql, null, null, CancellationToken.None)
    };

    [Theory]
    [InlineData("postgres")]
    [InlineData("redis")]
    [InlineData("mysql")]
    public async Task AMissBehindAnUnreadableProject_SaysItCouldNotLook_AndCreatesNothing(string which)
    {
        var (handler, anyPost) = Handler(firstProjectReadable: false);

        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            EnsureAsync(new CoolifyProvider(handler.ToHttpClient()), which));

        Assert.Equal("coolify_placement_unreadable", ex.ErrorCode);
        Assert.Contains("could not read 1 of your Coolify projects", ex.Message);
        Assert.Equal(0, handler.GetMatchCount(anyPost));
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("redis")]
    [InlineData("mysql")]
    public async Task AMissWithEveryProjectRead_StaysNull(string which)
    {
        var (handler, anyPost) = Handler(firstProjectReadable: true);

        var result = await EnsureAsync(new CoolifyProvider(handler.ToHttpClient()), which);

        Assert.Null(result);
        Assert.Equal(0, handler.GetMatchCount(anyPost));
    }

    /// <summary>
    /// Coolify 4.7.10's application payload has no flat <c>server_uuid</c>; the server sits under
    /// <c>destination.server</c>. With no flat field the lookup fell back to "the only server", and a
    /// Coolify with two (DeployAt's own, 2026-12-11: localhost and hetzner-hel1-small) skipped the
    /// database Internhub's API needed, logging only "could not resolve project/server".
    /// </summary>
    [Fact]
    public async Task TheServerIsReadFromTheAppsDestination_OnACoolifyWithTwoServers()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-api").Respond("application/json", """
            { "uuid": "app-api", "name": "My API", "environment_id": 7, "destination_id": 2,
              "destination": { "id": 2, "uuid": "dest-2", "server": { "id": 1, "uuid": "server-hel" } } }
            """);
        handler.When(HttpMethod.Get, $"{Api}/servers").Respond("application/json", """
            [ { "uuid": "server-local", "name": "localhost" }, { "uuid": "server-hel", "name": "hetzner" } ]
            """);
        handler.When(HttpMethod.Get, $"{Api}/databases").Respond("application/json", "[]");
        handler.When(HttpMethod.Get, $"{Api}/projects").Respond("application/json", """[ { "uuid": "proj-a", "name": "A" } ]""");
        handler.When(HttpMethod.Get, $"{Api}/projects/proj-a/environments")
            .Respond("application/json", """[ { "id": 7, "uuid": "env-a", "name": "production" } ]""");
        var create = handler.When(HttpMethod.Post, $"{Api}/databases/postgresql")
            .WithPartialContent("\"server_uuid\":\"server-hel\"")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "db-new" }""");
        handler.When(HttpMethod.Get, "*").Respond("application/json", "{}");
        handler.When(HttpMethod.Post, "*").Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "db-other" }""");

        await new CoolifyProvider(handler.ToHttpClient()).EnsurePostgresAsync(Credentials, "app-api", null, CancellationToken.None);

        Assert.Equal(1, handler.GetMatchCount(create));
    }
}
