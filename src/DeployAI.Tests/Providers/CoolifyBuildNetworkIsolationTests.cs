using System.Net;
using System.Text.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Builds on DeployAt's shared Coolify kept from other tenants' containers (plan item 6.4), asserted at
/// the request boundary. Coolify hands every build an <c>--add-host</c> entry for each container on the
/// destination network unless <c>include_network_hosts_in_build</c> is off (default on; the field arrived
/// in v4.7, docs/research/coolify-api.md §2.1 and §5.4). On a server several users share, that is a list
/// of the other users' apps given to whatever a Dockerfile's <c>RUN</c> lines do.
/// </summary>
/// <remarks>
/// The version is read first: Coolify answers 422 "This field is not allowed" to a field it does not know,
/// so sending it to an older instance would fail the create or the deploy rather than be ignored. A Coolify
/// the user connected is never sent the field, and is not even asked its version for it.
/// </remarks>
public class CoolifyBuildNetworkIsolationTests
{
    private const string InstanceUrl = "https://coolify.deployat.test";
    private const string Api = InstanceUrl + "/api/v1";

    private static readonly ProviderCredentials Shared =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "operator-token", shared: true, destinationUuid: "dest-u1")); // A shared create needs a destination since plan item 6.2.

    private static readonly ProviderCredentials Own =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "own-token"));

    private sealed class Harness
    {
        public MockHttpMessageHandler Handler { get; } = new();

        public List<string> Requests { get; } = [];

        public List<string> Patches { get; } = [];

        public string? CreateBody { get; private set; }

        public Harness(
            HttpStatusCode versionStatus = HttpStatusCode.OK,
            string versionBody = "4.7.0",
            HttpStatusCode patchStatus = HttpStatusCode.OK,
            string patchBody = """{ "uuid": "app-1" }""")
        {
            Handler.When(HttpMethod.Get, $"{Api}/version").Respond(request =>
            {
                Requests.Add("GET version");
                return new HttpResponseMessage(versionStatus) { Content = new StringContent(versionBody) };
            });
            Handler.When(HttpMethod.Patch, $"{Api}/applications/app-1").Respond(async request =>
            {
                var body = await request.Content!.ReadAsStringAsync();
                Requests.Add("PATCH app-1");
                Patches.Add(body);
                return new HttpResponseMessage(patchStatus)
                {
                    Content = new StringContent(patchBody, System.Text.Encoding.UTF8, "application/json")
                };
            });

            // What a create needs: the project, server and environment lookups and the reuse check.
            Handler.When(HttpMethod.Get, $"{Api}/projects")
                .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "proj-mine", "name": "shop" }]""");
            Handler.When(HttpMethod.Get, $"{Api}/applications")
                .Respond(HttpStatusCode.OK, "application/json", "[]");
            Handler.When(HttpMethod.Get, $"{Api}/servers")
                .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "shared" }]""");
            Handler.When(HttpMethod.Get, $"{Api}/projects/proj-mine/environments")
                .Respond(HttpStatusCode.OK, "application/json", """[{ "id": 3, "uuid": "env-mine", "name": "production" }]""");
            Handler.When(HttpMethod.Post, $"{Api}/applications/public").Respond(async request =>
            {
                CreateBody = await request.Content!.ReadAsStringAsync();
                Requests.Add("POST applications/public");
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{ "uuid": "app-new" }""", System.Text.Encoding.UTF8, "application/json")
                };
            });
            Handler.When(HttpMethod.Get, $"{Api}/applications/app-new")
                .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-new", "name": "shop", "git_branch": "main" }""");
            Handler.Fallback.Respond(request =>
                throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}"));
        }

        private CoolifyProvider Provider => new(Handler.ToHttpClient());

        public Task<BuildNetworkIsolationResult> EnsureAsync(ProviderCredentials credentials) =>
            ((IProviderBuildNetworkIsolation)Provider)
                .EnsureBuildNetworkIsolationAsync(credentials, "app-1", CancellationToken.None);

        public Task<ProviderProject> CreateAsync(ProviderCredentials credentials) =>
            Provider.CreateProjectAsync(
                credentials,
                new CreateProviderProjectRequest("shop", "acme/shop", null, GitBranch: "main",
                    CoolifyProjectUuid: "proj-mine", CoolifyServerUuid: "server-1"),
                CancellationToken.None);
    }

    [Theory]
    [InlineData("4.7.0")]
    [InlineData("v4.7.10")]
    [InlineData("4.8.0-beta.1")]
    public async Task OnASharedCoolifyOfFourSevenOrLater_TheSettingIsTurnedOff_InAPatchOfItsOwn(string version)
    {
        var harness = new Harness(versionBody: version);

        var result = await harness.EnsureAsync(Shared);

        Assert.Equal(BuildNetworkIsolationStatus.Applied, result.Status);
        Assert.Null(result.Reason);
        var patch = Assert.Single(harness.Patches);
        using var body = JsonDocument.Parse(patch);
        // Only this field: the config sync owns every other one, and a PATCH that repeated them here
        // would be a second writer of the same settings.
        var property = Assert.Single(body.RootElement.EnumerateObject());
        Assert.Equal("include_network_hosts_in_build", property.Name);
        Assert.Equal(JsonValueKind.False, property.Value.ValueKind);
    }

    [Fact]
    public async Task OnASharedCoolifyOlderThanFourSeven_NothingIsSent_AndTheVersionIsNamed()
    {
        var harness = new Harness(versionBody: "4.6.9");

        var result = await harness.EnsureAsync(Shared);

        Assert.Equal(BuildNetworkIsolationStatus.Unsupported, result.Status);
        Assert.Equal("4.6.9", result.PlatformVersion);
        Assert.Contains("4.7", result.Reason);
        Assert.Empty(harness.Patches);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{ "message": "not found" }""")]
    [InlineData(HttpStatusCode.OK, "not a version")]
    public async Task OnASharedCoolifyWhoseVersionCannotBeRead_NothingIsSent_AndItSaysItCouldNotTell(HttpStatusCode status, string body)
    {
        var harness = new Harness(versionStatus: status, versionBody: body);

        var result = await harness.EnsureAsync(Shared);

        Assert.Equal(BuildNetworkIsolationStatus.CouldNotCheck, result.Status);
        Assert.Null(result.PlatformVersion);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Empty(harness.Patches);
    }

    [Fact]
    public async Task OnASharedCoolifyThatRefusesThePatch_ItIsAFailureCarryingCoolifysReason()
    {
        var harness = new Harness(
            patchStatus: HttpStatusCode.UnprocessableEntity,
            patchBody: """{ "message": "Validation failed.", "errors": { "include_network_hosts_in_build": ["This field is not allowed."] } }""");

        var result = await harness.EnsureAsync(Shared);

        Assert.Equal(BuildNetworkIsolationStatus.Failed, result.Status);
        Assert.Equal("4.7.0", result.PlatformVersion);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Fact]
    public async Task OnACoolifyTheUserConnected_NothingIsAskedOrSent()
    {
        var harness = new Harness();

        var result = await harness.EnsureAsync(Own);

        Assert.Equal(BuildNetworkIsolationStatus.NotApplicable, result.Status);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task CreatingOnASharedCoolifyOfFourSeven_SendsTheSettingOff_InTheCreateItself()
    {
        var harness = new Harness(versionBody: "4.7.0");

        await harness.CreateAsync(Shared);

        Assert.NotNull(harness.CreateBody);
        using var body = JsonDocument.Parse(harness.CreateBody!);
        Assert.True(body.RootElement.TryGetProperty("include_network_hosts_in_build", out var value),
            "The create did not carry include_network_hosts_in_build: " + harness.CreateBody);
        Assert.Equal(JsonValueKind.False, value.ValueKind);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "4.6.0")]
    [InlineData(HttpStatusCode.NotFound, """{ "message": "not found" }""")]
    public async Task CreatingOnASharedCoolifyThatIsOlderOrUnreadable_LeavesTheFieldOut_SoTheCreateIsNotRefused(HttpStatusCode status, string version)
    {
        var harness = new Harness(versionStatus: status, versionBody: version);

        var project = await harness.CreateAsync(Shared);

        Assert.Equal("app-new", project.Id);
        Assert.DoesNotContain("include_network_hosts_in_build", harness.CreateBody);
    }

    [Fact]
    public async Task CreatingOnACoolifyTheUserConnected_NeverSendsTheField_NorReadsTheVersionForIt()
    {
        var harness = new Harness(versionBody: "4.7.0");

        await harness.CreateAsync(Own);

        Assert.DoesNotContain("include_network_hosts_in_build", harness.CreateBody);
        Assert.DoesNotContain("GET version", harness.Requests);
    }
}
