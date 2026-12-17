using System.Net;
using System.Text.Json;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;
using DeployAI.Providers.Coolify;
using DeployAI.Tests.Services.AppModel;
using RichardSzalay.MockHttp;
using Xunit;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 3.44 at the Coolify boundary: the volume sync over the real <see cref="CoolifyProvider"/>
/// creates a confirmed volume as a named persistent storage — never a bind mount of a host path — and,
/// once the user approved its removal, deletes that one storage and nothing else.
/// </summary>
public class VolumeSyncCoolifyBoundaryTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Storages = $"{InstanceUrl}/api/v1/applications/{VolumeSyncTests.AppUuid}/storages";

    private sealed class FakeStorages
    {
        public List<(string Id, string Name, string MountPath)> Persistent { get; } = [];
        public List<string> Posts { get; } = [];
        public List<string> DeletePaths { get; } = [];
        public MockHttpMessageHandler Handler { get; } = new();

        public FakeStorages()
        {
            Handler.When(HttpMethod.Get, Storages).Respond(_ =>
            {
                var list = string.Join(",", Persistent.Select(p =>
                    $$"""{"uuid":"{{p.Id}}","name":"{{p.Name}}","mount_path":"{{p.MountPath}}"}"""));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"persistent_storages":[{{list}}],"file_storages":[]}""")
                };
            });
            Handler.When(HttpMethod.Post, Storages).Respond(async request =>
            {
                var body = await request.Content!.ReadAsStringAsync();
                Posts.Add(body);
                using var json = JsonDocument.Parse(body);
                var id = $"st-{Posts.Count}";
                Persistent.Add((id, json.RootElement.GetProperty("name").GetString()!,
                    json.RootElement.GetProperty("mount_path").GetString()!));
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent($$"""{"uuid":"{{id}}"}""") };
            });
            Handler.When(HttpMethod.Delete, $"{Storages}/*").Respond(request =>
            {
                DeletePaths.Add(request.RequestUri!.AbsolutePath);
                var id = request.RequestUri.Segments[^1];
                Persistent.RemoveAll(p => p.Id == id);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });
            Handler.Fallback.Respond(request => new HttpResponseMessage(HttpStatusCode.NotImplemented)
            {
                Content = new StringContent($"unexpected {request.Method} {request.RequestUri}")
            });
        }
    }

    private static async Task<(VolumeSyncTests.Fixture Fixture, FakeStorages Coolify)> CreateAsync()
    {
        var coolify = new FakeStorages();
        var fixture = await VolumeSyncTests.Fixture.CreateAsync();
        fixture.Provider = new CoolifyProvider(coolify.Handler.ToHttpClient());
        fixture.Creds = new ProviderCredentials(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));
        return (fixture, coolify);
    }

    [Fact]
    public async Task AConfirmedVolume_IsPostedAsAPersistentStorage_WithNoHostPath_AndOnlyOnce()
    {
        var (f, coolify) = await CreateAsync();
        await using var _ = f;
        var row = f.AddVolume("data", "/data", confirmed: true);

        await f.SyncAsync();
        await f.SyncAsync();

        var post = Assert.Single(coolify.Posts);
        using var body = JsonDocument.Parse(post);
        var fields = body.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
        Assert.Equal("persistent", fields["type"]);
        Assert.Equal(VolumeNames.For(VolumeSyncTests.AppUuid, "data"), fields["name"]);
        Assert.Equal("/data", fields["mount_path"]);
        Assert.False(fields.ContainsKey("fs_path"));
        Assert.False(fields.ContainsKey("host_path"));
        Assert.Equal("st-1", (await f.ReloadAsync(row.Id))!.ProviderStorageId);
    }

    [Fact]
    public async Task AnApprovedRemoval_DeletesThatStorage_AndOnlyThatOne()
    {
        var (f, coolify) = await CreateAsync();
        await using var _ = f;
        coolify.Persistent.Add(("st-9", VolumeNames.For(VolumeSyncTests.AppUuid, "data"), "/data"));
        coolify.Persistent.Add(("st-unowned", "manual", "/var/lib/manual"));
        var row = f.AddVolume("data", "/data", confirmed: true, storageId: "st-9", removed: true);

        await f.SyncAsync();
        Assert.Empty(coolify.DeletePaths);
        var proposal = Assert.Single(await f.ProposalsAsync());
        await f.Consent.ApproveAsync(f.Project.Id, proposal.Id, Guid.NewGuid(), CancellationToken.None);

        await f.SyncAsync();

        Assert.Equal([$"/api/v1/applications/{VolumeSyncTests.AppUuid}/storages/st-9"], coolify.DeletePaths);
        Assert.Contains(coolify.Persistent, p => p.Id == "st-unowned");
        Assert.Null(await f.ReloadAsync(row.Id));
    }
}
