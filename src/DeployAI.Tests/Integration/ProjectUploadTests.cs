using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DeployAI.Api.Services.Uploads;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Core.Uploads;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Providers.Coolify;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Integration;

/// <summary>
/// A project uploaded as a zip, through the real host: stored, read by detection as a repository, offered
/// to Coolify as a git address, and cloned from that address by the real <c>git</c>.
/// </summary>
/// <remarks>
/// The clone is the test that matters. Coolify shells out to git, so a pack, tree or packet that only
/// DeployAt's own code can read would pass every other test here and fail every deploy.
/// </remarks>
public sealed class ProjectUploadTests : IClassFixture<DeployAIWebApplicationFactory>, IDisposable
{
    private const string PublicApi = "https://api.deployat.test";
    private const string CoolifyUrl = "https://coolify.mine.test";

    private readonly string _folder = Directory.CreateTempSubdirectory("deployat-upload-tests-").FullName;
    private readonly MockHttpMessageHandler _coolify = new();
    private readonly WebApplicationFactory<Program> _app;

    public ProjectUploadTests(DeployAIWebApplicationFactory factory) =>
        _app = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Uploads:LocalPath", Path.Combine(_folder, "store"));
            b.UseSetting("App:ApiUrl", PublicApi);
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<CoolifyProvider>();
                services.AddSingleton(new CoolifyProvider(_coolify.ToHttpClient()));
            });
        });

    public void Dispose()
    {
        _app.Dispose();
        foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories))
        {
            // git marks its object files read-only, which Windows refuses to delete.
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_folder, recursive: true);
    }

    private static readonly (string, string)[] NodeApp =
    [
        ("shop/package.json", """{ "name": "shop", "scripts": { "start": "node index.js" }, "dependencies": { "express": "4.19.2" } }"""),
        ("shop/index.js", "require('express')().listen(process.env.PORT)"),
        ("shop/lib/a.js", "1"),
        ("shop/lib.js", "2"),
        ("shop/start.sh", "#!/bin/sh\nnode index.js\n"),
        ("shop/.env", "SECRET=1"),
    ];

    private static ByteArrayContent Zip(params (string Path, string Content)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        return new ByteArrayContent(stream.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/zip") } };
    }

    private async Task<(HttpClient Client, Guid UserId)> SignInAsync()
    {
        var userId = Guid.NewGuid();
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
            GitHubLogin = $"user-{userId:N}",
            GitHubTokenEncrypted = scope.ServiceProvider.GetRequiredService<IEncryptionService>().Encrypt("token"),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", scope.ServiceProvider.GetRequiredService<IJwtTokenService>().CreateTokenPair(userId, "user").AccessToken);
        return (client, userId);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<(Guid Id, string Repository, string Commit)> UploadAsync(HttpClient client, params (string, string)[] files)
    {
        var json = await ReadAsync(await client.PostAsync("/api/uploads?name=shop.zip", Zip(files)));
        return (json.GetProperty("id").GetGuid(), json.GetProperty("repositoryFullName").GetString()!, json.GetProperty("commitSha").GetString()!);
    }

    private UploadRepository Uploads => _app.Services.GetRequiredService<UploadRepository>();

    /// <summary>Passes real sockets to the in-memory host, so a real git process can reach it.</summary>
    private async Task<WebApplication> ListenAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var relay = builder.Build();
        var client = _app.CreateClient();
        relay.Run(async context =>
        {
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), context.Request.Path + context.Request.QueryString);
            if (HttpMethods.IsPost(context.Request.Method))
            {
                var body = new MemoryStream();
                await context.Request.Body.CopyToAsync(body);
                request.Content = new ByteArrayContent(body.ToArray());
                if (context.Request.Headers.ContentEncoding.ToString() is { Length: > 0 } encoding)
                {
                    request.Content.Headers.ContentEncoding.Add(encoding);
                }
            }

            using var response = await client.SendAsync(request);
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
            await response.Content.CopyToAsync(context.Response.Body);
        });
        await relay.StartAsync();
        return relay;
    }

    private static async Task<string> GitAsync(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {await error}");
        return (await output).Trim();
    }

    [Fact]
    public async Task ARealGit_ClonesAnUpload_InFull_Shallow_AndByAPinnedCommit()
    {
        var (client, _) = await SignInAsync();
        var (id, _, first) = await UploadAsync(client, NodeApp);
        var second = await Uploads.CommitAsync(id, "main", "Add Dockerfile", [("Dockerfile", "FROM node:22\n")], [], CancellationToken.None);
        await using var relay = await ListenAsync();
        var url = (await Uploads.GetFetchUrlAsync(id, CancellationToken.None)).Replace(PublicApi, relay.Urls.Single());

        Assert.Equal($"{second}\tHEAD\n{second}\trefs/heads/main", (await GitAsync(_folder, "ls-remote", url)).ReplaceLineEndings("\n"));

        await GitAsync(_folder, "clone", "-b", "main", url, "full");
        var full = Path.Combine(_folder, "full");
        await GitAsync(full, "fsck", "--full", "--strict");
        Assert.Equal($"{second}\n{first}", (await GitAsync(full, "log", "--format=%H")).ReplaceLineEndings("\n"));
        Assert.Equal("FROM node:22\n", (await File.ReadAllTextAsync(Path.Combine(full, "Dockerfile"))).ReplaceLineEndings("\n"));
        Assert.Contains("100755", await GitAsync(full, "ls-files", "-s", "start.sh"));
        Assert.False(File.Exists(Path.Combine(full, ".env")));

        // What Coolify runs: a shallow clone, then a shallow fetch of the commit the deploy is pinned to.
        await GitAsync(_folder, "clone", "--depth=1", "-b", "main", url, "shallow");
        var shallow = Path.Combine(_folder, "shallow");
        Assert.Equal(second, await GitAsync(shallow, "log", "--format=%H"));
        await GitAsync(shallow, "fetch", "--depth=1", "origin", first);
        await GitAsync(shallow, "-c", "advice.detachedHead=false", "checkout", first);
        Assert.False(File.Exists(Path.Combine(shallow, "Dockerfile")));
        await GitAsync(shallow, "fsck", "--full");
    }

    [Fact]
    public async Task TheFetchAddress_AnswersNotFound_WithoutTheSecret()
    {
        var (client, _) = await SignInAsync();
        var (id, _, _) = await UploadAsync(client, NodeApp);
        var anonymous = _app.CreateClient();
        var path = new Uri(await Uploads.GetFetchUrlAsync(id, CancellationToken.None)).AbsolutePath;

        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"{path}/info/refs?service=git-upload-pack")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync($"{path}/info/refs?service=git-receive-pack")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await anonymous.GetAsync($"/api/git/{new string('0', 64)}/{id:N}.git/info/refs?service=git-upload-pack")).StatusCode);
    }

    [Fact]
    public async Task AnUpload_IsScannedLikeARepository_AndSaysWhatWasLeftOut()
    {
        var (client, _) = await SignInAsync();
        var upload = await ReadAsync(await client.PostAsync("/api/uploads?name=shop.zip", Zip(NodeApp)));
        var repository = upload.GetProperty("repositoryFullName").GetString();

        Assert.Equal("shop", upload.GetProperty("name").GetString());
        Assert.Equal(".env", upload.GetProperty("secretFiles")[0].GetString());

        var plan = (await ReadAsync(await client.GetAsync($"/api/github/repos/{repository}/deployment-plan?ref=main"))).GetRawText();
        Assert.Contains(upload.GetProperty("commitSha").GetString()!, plan);
        Assert.DoesNotContain("\"unread\"", plan);
        Assert.Contains("node", plan, StringComparison.OrdinalIgnoreCase);

        var branches = (await ReadAsync(await client.GetAsync($"/api/github/repos/{repository}/branches"))).GetRawText();
        Assert.Contains("\"main\"", branches);
    }

    [Fact]
    public async Task SomeoneElsesUpload_CannotBeRead_Replaced_OrBoundToAProject()
    {
        var (owner, _) = await SignInAsync();
        var (id, repository, _) = await UploadAsync(owner, NodeApp);
        var (stranger, strangerId) = await SignInAsync();
        var credentialId = await AddCoolifyAsync(strangerId);

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/uploads/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/uploads/{id}/versions", Zip(NodeApp))).StatusCode);
        Assert.DoesNotContain("main", await (await stranger.GetAsync($"/api/github/repos/{repository}/branches")).Content.ReadAsStringAsync());

        // The one that would leak: deploy jobs have no user, so the project row is all they go by.
        var bind = await stranger.PostAsJsonAsync("/api/projects", new
        {
            name = "stolen", gitHubRepoFullName = repository, defaultBranch = "main",
            targets = new[] { new { providerName = "coolify", credentialId, providerProjectId = "app-1", config = """{"role":"server"}""" } },
        });
        Assert.Equal(HttpStatusCode.NotFound, bind.StatusCode);

        var create = await stranger.PostAsJsonAsync("/api/credentials/coolify/projects", CreateRequest(credentialId, repository));
        Assert.False(create.IsSuccessStatusCode);
        Assert.DoesNotContain("/api/git/", await create.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CreatingTheCoolifyApp_SendsTheFetchAddress_AsAPublicSource()
    {
        JsonElement? created = null;
        _coolify.When(HttpMethod.Post, $"{CoolifyUrl}/api/v1/applications/public").Respond(async request =>
        {
            created = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{ "uuid": "app-new" }""", Encoding.UTF8, "application/json") };
        });
        _coolify.When(HttpMethod.Get, $"{CoolifyUrl}/api/v1/applications").Respond("application/json", "[]");
        _coolify.When(HttpMethod.Get, $"{CoolifyUrl}/api/v1/applications/app-new").Respond("application/json", """{ "uuid": "app-new", "name": "shop" }""");
        _coolify.When(HttpMethod.Get, $"{CoolifyUrl}/api/v1/projects/proj-1/environments").Respond("application/json", """[{ "uuid": "env-1", "name": "production" }]""");
        _coolify.When(HttpMethod.Get, $"{CoolifyUrl}/api/v1/projects/proj-1")
            .Respond("application/json", """{ "uuid": "proj-1", "name": "x", "environments": [{ "uuid": "env-1", "name": "production" }] }""");
        _coolify.When(HttpMethod.Get, $"{CoolifyUrl}/api/v1/servers").Respond("application/json", """[{ "uuid": "server-1", "name": "s" }]""");
        var (client, userId) = await SignInAsync();
        var (id, repository, _) = await UploadAsync(client, NodeApp);

        await ReadAsync(await client.PostAsJsonAsync("/api/credentials/coolify/projects", CreateRequest(await AddCoolifyAsync(userId), repository)));

        Assert.Equal(await Uploads.GetFetchUrlAsync(id, CancellationToken.None), created!.Value.GetProperty("git_repository").GetString());
        Assert.Equal("main", created.Value.GetProperty("git_branch").GetString());
        Assert.False(created.Value.TryGetProperty("github_app_uuid", out _));
    }

    [Fact]
    public async Task VercelAndRailway_RefuseAnUpload_InPlainWords()
    {
        var (client, _) = await SignInAsync();
        var (_, repository, _) = await UploadAsync(client, NodeApp);

        foreach (var provider in new[] { "vercel", "railway" })
        {
            var response = await client.PostAsJsonAsync($"/api/credentials/{provider}/projects", new
            {
                credentialId = Guid.NewGuid(), name = "shop", gitHubRepoFullName = repository, gitBranch = "main",
            });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("can only publish code from GitHub", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task ANewVersion_KeepsDeployAtsFiles_AndTheSameFilesAgainChangeNothing()
    {
        var (client, _) = await SignInAsync();
        var (id, _, _) = await UploadAsync(client, NodeApp);
        await Uploads.CommitAsync(id, "main", "Add Dockerfile", [("Dockerfile", "FROM node:22\n")], [], CancellationToken.None);

        var same = await ReadAsync(await client.PostAsync($"/api/uploads/{id}/versions", Zip(NodeApp)));
        Assert.False(same.GetProperty("changed").GetBoolean());

        var edited = await ReadAsync(await client.PostAsync($"/api/uploads/{id}/versions", Zip([.. NodeApp.Where(f => f.Item1 != "shop/lib.js"), ("shop/new.js", "3")])));
        Assert.True(edited.GetProperty("changed").GetBoolean());
        var version = (await Uploads.ResolveAsync(id, "main", CancellationToken.None))!;
        Assert.NotNull(version.Find("Dockerfile"));
        Assert.NotNull(version.Find("new.js"));
        Assert.Null(version.Find("lib.js"));
    }

    /// <summary>The setup flow as DeployAt runs it on GitHub: branch, commit, propose, find, merge.</summary>
    [Fact]
    public async Task AProposedChange_MergesOnce_AndIsRefusedWhenItWouldUndoTheUsersOwnEdit()
    {
        var (client, _) = await SignInAsync();
        var (id, _, first) = await UploadAsync(client, NodeApp);
        using var scope = _app.Services.CreateScope();
        var git = scope.ServiceProvider.GetRequiredService<IGitHubService>();
        var repo = id.ToString("N");
        const string owner = UploadRepositoryName.Owner;
        var ct = CancellationToken.None;

        Assert.Equal(first, await git.CreateBranchAsync("", owner, repo, "deployai/setup-1", first, ct));
        Assert.Null(await git.CreateBranchAsync("", owner, repo, "deployai/setup-1", first, ct));
        await git.CommitFilesAsync("", owner, repo, "deployai/setup-1", "Add files", [("Dockerfile", "FROM node\n"), ("index.js", "patched")], ct);
        var opened = (await git.CreatePullRequestAsync("", owner, repo, "Setup", "deployai/setup-1", "main", "", ct))!;
        Assert.Equal(opened.Number, (await git.FindOpenPullRequestAsync("", owner, repo, "main", "deployai/setup", ct))!.Number);
        var compared = await git.CompareCommitsAsync("", owner, repo, "main", "deployai/setup-1", ct);
        Assert.Equal((1, 0), (compared.AheadBy, compared.BehindBy));

        Assert.True(await git.MergePullRequestAsync("", owner, repo, opened.Number, "Merge", ct));
        Assert.False(await git.MergePullRequestAsync("", owner, repo, opened.Number, "Merge", ct));
        Assert.Null(await git.FindOpenPullRequestAsync("", owner, repo, "main", "deployai/setup", ct));
        Assert.Equal("patched", await git.GetFileContentAsync("", owner, repo, "index.js", "main", ct));

        var head = (await git.GetBranchHeadShaAsync("", owner, repo, "main", ct))!;
        await git.CreateBranchAsync("", owner, repo, "deployai/fix-1", head, ct);
        await git.CommitFilesAsync("", owner, repo, "deployai/fix-1", "Fix", [("index.js", "fixed")], ct);
        var fix = (await git.CreatePullRequestAsync("", owner, repo, "Fix", "deployai/fix-1", "main", "", ct))!;
        await git.CommitFilesAsync("", owner, repo, "main", "User edit", [("index.js", "mine")], ct);

        Assert.False(await git.MergePullRequestAsync("", owner, repo, fix.Number, "Merge", ct));
        Assert.Equal("mine", await git.GetFileContentAsync("", owner, repo, "index.js", "main", ct));
    }

    /// <summary>The worker-stage and compose Dockerfile updates wait for a merge; an upload's only merge button is this one.</summary>
    [Fact]
    public async Task AnOpenChange_IsListedOnTheAppsPage_AndAcceptedByItsOwnerOnly()
    {
        var (client, userId) = await SignInAsync();
        var (id, repository, first) = await UploadAsync(client, NodeApp);
        var projectId = Guid.NewGuid();
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.Projects.Add(new Project { Id = projectId, UserId = userId, Name = "shop", GitHubRepoFullName = repository, DefaultBranch = "main" });
        await db.SaveChangesAsync();
        var git = scope.ServiceProvider.GetRequiredService<IGitHubService>();
        var repo = id.ToString("N");
        await git.CreateBranchAsync("", UploadRepositoryName.Owner, repo, "deployai/worker", first, CancellationToken.None);
        await git.CommitFilesAsync("", UploadRepositoryName.Owner, repo, "deployai/worker", "Add stage", [("Dockerfile", "FROM node\n")], CancellationToken.None);
        var opened = await git.CreatePullRequestAsync("", UploadRepositoryName.Owner, repo, "Add worker stage", "deployai/worker", "main", "", CancellationToken.None);

        Assert.EndsWith($"/projects/{projectId}/overview", opened!.HtmlUrl);
        var listed = (await ReadAsync(await client.GetAsync($"/api/uploads/{id}"))).GetProperty("openChanges");
        Assert.Equal("Add worker stage", Assert.Single(listed.EnumerateArray()).GetProperty("title").GetString());

        var (stranger, _) = await SignInAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/uploads/{id}/changes/{opened.Number}/accept", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/uploads/{id}/changes/{opened.Number}/accept", null)).StatusCode);
        Assert.NotNull((await Uploads.ResolveAsync(id, "main", CancellationToken.None))!.Find("Dockerfile"));
        Assert.Empty((await ReadAsync(await client.GetAsync($"/api/uploads/{id}"))).GetProperty("openChanges").EnumerateArray());
    }

    [Fact]
    public async Task TwoCommitsAtOnce_BothLand()
    {
        var (client, _) = await SignInAsync();
        var (id, _, _) = await UploadAsync(client, NodeApp);

        await Task.WhenAll(Enumerable.Range(0, 3).Select(i =>
            Uploads.CommitAsync(id, "main", $"Add {i}", [($"file-{i}", "x")], [], CancellationToken.None)));

        var version = (await Uploads.ResolveAsync(id, "main", CancellationToken.None))!;
        Assert.All(Enumerable.Range(0, 3), i => Assert.NotNull(version.Find($"file-{i}")));
    }

    [Fact]
    public async Task Cleanup_DeletesOnlyWhatNoAppUses()
    {
        var (client, userId) = await SignInAsync();
        var (unused, _, _) = await UploadAsync(client, NodeApp);
        var (used, repository, _) = await UploadAsync(client, NodeApp);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Projects.Add(new Project { Id = Guid.NewGuid(), UserId = userId, Name = "shop", GitHubRepoFullName = repository, DefaultBranch = "main" });
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await Uploads.DeleteUnusedAsync(TimeSpan.FromDays(7), CancellationToken.None));
        await Uploads.DeleteUnusedAsync(TimeSpan.FromMinutes(-1), CancellationToken.None);

        Assert.Null(await Uploads.FindAsync(unused, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(_folder, "store", "uploads", unused.ToString("N"))));
        Assert.NotNull(await Uploads.ResolveAsync(used, "main", CancellationToken.None));
    }

    private static object CreateRequest(Guid credentialId, string repository) => new
    {
        credentialId, name = "shop", gitHubRepoFullName = repository, gitBranch = "main", isPrivateRepository = false, framework = "node",
        dockerfilePath = "Dockerfile", buildPack = "dockerfile", role = "server",
        coolifyProjectUuid = "proj-1", coolifyServerUuid = "server-1", coolifyEnvironmentName = "production",
    };

    private async Task<Guid> AddCoolifyAsync(Guid userId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var credential = new ProviderCredential
        {
            Id = Guid.NewGuid(), UserId = userId, ProviderName = ProviderNameValues.Coolify, IsValid = true, Label = "Mine", CreatedAt = DateTimeOffset.UtcNow,
            TokenEncrypted = scope.ServiceProvider.GetRequiredService<IEncryptionService>().Encrypt(CoolifyCredentialStorage.Serialize(CoolifyUrl, "mine")),
        };
        db.ProviderCredentials.Add(credential);
        await db.SaveChangesAsync();
        return credential.Id;
    }
}
