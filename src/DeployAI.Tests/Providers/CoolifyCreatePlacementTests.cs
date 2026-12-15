using System.Collections.Concurrent;
using System.Net;
using System.Text;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;

namespace DeployAI.Tests.Providers;

/// <summary>
/// 2026-12-15, a wizard run on a user's own Coolify (the notes test app): the server also carried a
/// per-user network, so Coolify refused every create with "Server has multiple destinations and you do
/// not set destination_uuid". The site and API were created in parallel, each made its own Coolify
/// project called the same thing, and both were left behind empty when the app create failed.
/// </summary>
public class CoolifyCreatePlacementTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private static readonly ProviderCredentials Credentials = new(CoolifyCredentialStorage.Serialize(InstanceUrl, "token"));

    private static CreateProviderProjectRequest Named(string name) =>
        new(name, "acme/notes", "node", CoolifyProjectName: "notes");

    [Fact]
    public async Task OnAServerWithSeveralNetworks_TheAppGoesOnCoolifysDefault()
    {
        var coolify = new FakeCoolify(destinations: """
            [{ "uuid": "dest-tenant", "network": "deployat-u0ca372cfaf22" },
             { "uuid": "dest-default", "network": "coolify" }]
            """);

        await new CoolifyProvider(coolify.Client()).CreateProjectAsync(Credentials, Named("web"), CancellationToken.None);

        Assert.Contains("\"destination_uuid\":\"dest-default\"", Assert.Single(coolify.AppBodies));
    }

    [Fact]
    public async Task OnAServerWithOneNetwork_NoDestinationIsNamed()
    {
        var coolify = new FakeCoolify(destinations: """[{ "uuid": "dest-default", "network": "coolify" }]""");

        await new CoolifyProvider(coolify.Client()).CreateProjectAsync(Credentials, Named("web"), CancellationToken.None);

        Assert.DoesNotContain("destination_uuid", Assert.Single(coolify.AppBodies));
    }

    [Fact]
    public async Task WithSeveralNetworksAndNoDefault_NothingIsCreated_AndTheNetworksAreNamed()
    {
        var coolify = new FakeCoolify(destinations: """
            [{ "uuid": "dest-a", "network": "team-a" }, { "uuid": "dest-b", "network": "team-b" }]
            """);

        var refused = await Assert.ThrowsAsync<DeployAIException>(() =>
            new CoolifyProvider(coolify.Client()).CreateProjectAsync(Credentials, Named("web"), CancellationToken.None));

        Assert.Contains("team-a", refused.Message);
        Assert.Equal(0, coolify.ProjectsCreated);
        Assert.Empty(coolify.AppBodies);
    }

    [Fact]
    public async Task TheSiteAndApiCreatedTogether_ShareOneNewProject()
    {
        var coolify = new FakeCoolify(destinations: "[]");
        var provider = new CoolifyProvider(coolify.Client());

        await Task.WhenAll(
            provider.CreateProjectAsync(Credentials, Named("web"), CancellationToken.None),
            provider.CreateProjectAsync(Credentials, Named("api"), CancellationToken.None));

        Assert.Equal(1, coolify.ProjectsCreated);
    }

    [Fact]
    public async Task AFailedCreate_RemovesTheProjectItMade()
    {
        var coolify = new FakeCoolify(destinations: "[]") { RefuseApps = true };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            new CoolifyProvider(coolify.Client()).CreateProjectAsync(Credentials, Named("web"), CancellationToken.None));

        Assert.Equal(["proj-new-1"], coolify.ProjectsDeleted);
    }

    [Fact]
    public async Task AFailedCreate_LeavesAProjectThatWasAlreadyThere()
    {
        var coolify = new FakeCoolify(destinations: "[]", existingProject: true) { RefuseApps = true };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            new CoolifyProvider(coolify.Client()).CreateProjectAsync(Credentials, Named("web"), CancellationToken.None));

        Assert.Empty(coolify.ProjectsDeleted);
    }

    [Fact]
    public async Task AFailedCreate_LeavesTheProjectItMade_WhenTheOtherHalfIsAlreadyInIt()
    {
        // The site and API share the new project; the API landed, then the site failed. Removing the
        // project would take the API with it.
        var coolify = new FakeCoolify(destinations: "[]")
        {
            RefuseApps = true,
            ListedApps = """[{ "uuid": "app-api", "name": "api", "environment_id": 1 }]"""
        };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            new CoolifyProvider(coolify.Client()).CreateProjectAsync(Credentials, Named("web"), CancellationToken.None));

        Assert.Empty(coolify.ProjectsDeleted);
    }

    // Deleting an app (the notes test app, 2026-12-15) left its Coolify project behind, empty.

    [Fact]
    public async Task AnEmptyProject_IsRemoved()
    {
        var coolify = new FakeCoolify(destinations: "[]", existingProject: true);

        var outcome = await new CoolifyProvider(coolify.Client()).RemoveProjectIfEmptyAsync(Credentials, "proj-notes", CancellationToken.None);

        Assert.Equal(ProviderProjectRemovalOutcome.Removed, outcome);
        Assert.Equal(["proj-notes"], coolify.ProjectsDeleted);
    }

    [Fact]
    public async Task AProjectSomethingStillLivesIn_IsLeft()
    {
        var coolify = new FakeCoolify(destinations: "[]", existingProject: true)
        {
            ListedApps = """[{ "uuid": "app-other", "name": "other", "environment_id": 1 }]"""
        };

        var outcome = await new CoolifyProvider(coolify.Client()).RemoveProjectIfEmptyAsync(Credentials, "proj-notes", CancellationToken.None);

        Assert.Equal(ProviderProjectRemovalOutcome.NotEmpty, outcome);
        Assert.Empty(coolify.ProjectsDeleted);
    }

    /// <summary>A Coolify whose project list answers what was created, so parallel creates can see each other.</summary>
    private sealed class FakeCoolify(string destinations, bool existingProject = false) : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, string> _projects = existingProject
            ? new() { ["proj-notes"] = "notes" }
            : new();
        private int _created;

        public bool RefuseApps { get; init; }
        public string ListedApps { get; init; } = "[]";
        public int ProjectsCreated => _created;
        public ConcurrentBag<string> AppBodies { get; } = [];
        public List<string> ProjectsDeleted { get; } = [];

        public HttpClient Client() => new(this);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "", StringComparison.Ordinal);
            var method = request.Method;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

            if (method == HttpMethod.Get && path == "projects")
            {
                // The read happens before another request's create lands, as it did live.
                await Task.Delay(20, cancellationToken);
                return Json("[" + string.Join(",", _projects.Select(p => $$"""{"uuid":"{{p.Key}}","name":"{{p.Value}}"}""")) + "]");
            }

            if (method == HttpMethod.Post && path == "projects")
            {
                var uuid = $"proj-new-{Interlocked.Increment(ref _created)}";
                _projects[uuid] = "notes";
                return Json($$"""{"uuid":"{{uuid}}"}""", HttpStatusCode.Created);
            }

            if (method == HttpMethod.Delete && path.StartsWith("projects/", StringComparison.Ordinal))
            {
                lock (ProjectsDeleted) ProjectsDeleted.Add(path["projects/".Length..]);
                return Json("""{"message":"Project deleted."}""");
            }

            if (method == HttpMethod.Get && path.StartsWith("projects/", StringComparison.Ordinal) && path.EndsWith("/environments", StringComparison.Ordinal))
                return Json("""[{"id":1,"uuid":"env-1","name":"production"}]""");
            if (method == HttpMethod.Get && path == "servers")
                return Json("""[{"uuid":"server-1","name":"hetzner"}]""");
            if (method == HttpMethod.Get && path == "servers/server-1/destinations")
                return Json(destinations);
            if (method == HttpMethod.Get && path == "applications")
                return Json(ListedApps);
            if (method == HttpMethod.Get && (path == "databases" || path == "services"))
                return Json("[]");

            if (method == HttpMethod.Post && path.StartsWith("applications/", StringComparison.Ordinal))
            {
                if (RefuseApps)
                    return Json("""{"message":"Server has multiple destinations and you do not set destination_uuid."}""", HttpStatusCode.UnprocessableEntity);
                AppBodies.Add(body ?? "");
                return Json($$"""{"uuid":"app-{{AppBodies.Count}}"}""", HttpStatusCode.Created);
            }

            if (method == HttpMethod.Get && path.StartsWith("applications/", StringComparison.Ordinal))
                return Json($$"""{"uuid":"{{path["applications/".Length..]}}","name":"x"}""");

            return Json("{}");
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
