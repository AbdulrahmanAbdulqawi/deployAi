using System.IO.Compression;
using System.Text;
using DeployAI.Api.Services.Uploads;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Uploads;
using DeployAI.Infrastructure.Uploads;
using Microsoft.Extensions.Options;

namespace DeployAI.Tests.Uploads;

/// <summary>What an uploaded zip keeps, leaves out and is refused for, and how a second upload meets DeployAt's own files.</summary>
public class UploadArchiveTests
{
    private static MemoryStream Zip(params (string Path, string Content)[] files)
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

        stream.Position = 0;
        return stream;
    }

    private static List<string> Paths(UploadArchive archive) => archive.Files.Select(f => f.Path).Order(StringComparer.Ordinal).ToList();

    [Fact]
    public void Open_StripsTheOneFolderEverythingIsIn()
    {
        using var archive = UploadArchive.Open(Zip(("shop/package.json", "{}"), ("shop/src/index.js", "1")));

        Assert.Equal(["package.json", "src/index.js"], Paths(archive));
    }

    [Fact]
    public void Open_KeepsFolders_WhenThereIsMoreThanOneAtTheTop()
    {
        using var archive = UploadArchive.Open(Zip(("api/a.js", "1"), ("web/b.js", "1")));

        Assert.Equal(["api/a.js", "web/b.js"], Paths(archive));
    }

    [Fact]
    public void Open_LeavesOutSecrets_AndSaysWhich_ButKeepsTheExample()
    {
        using var archive = UploadArchive.Open(Zip(
            ("package.json", "{}"), (".env", "KEY=secret"), ("api/.env.production", "KEY=secret"), (".env.example", "KEY=")));

        Assert.Equal([".env.example", "package.json"], Paths(archive));
        Assert.Equal([".env", "api/.env.production"], archive.SecretFiles);
    }

    [Fact]
    public void Open_LeavesOutInstalledPackagesHistoryAndWhatTheProjectIgnores()
    {
        using var archive = UploadArchive.Open(Zip(
            ("package.json", "{}"), ("node_modules/left-pad/index.js", "1"), (".git/config", "x"), ("dist/out.js", "1"), (".gitignore", "dist/\n")));

        Assert.Equal([".gitignore", "package.json"], Paths(archive));
        Assert.Equal(3, archive.SkippedCount);
    }

    [Fact]
    public void Open_TreatsBinAsBuildOutputBesideADotnetProjectOnly()
    {
        using var archive = UploadArchive.Open(Zip(
            ("Api/Api.csproj", "<Project/>"), ("Api/bin/Debug/Api.dll", "x"), ("Api/obj/x.json", "{}"), ("rails/bin/rails", "#!/usr/bin/env ruby")));

        Assert.Equal(["Api/Api.csproj", "rails/bin/rails"], Paths(archive));
    }

    [Theory]
    [InlineData("../evil.sh")]
    [InlineData("app/../../evil.sh")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/evil.dll")]
    [InlineData("..\\evil.sh")]
    [InlineData("a//b")]
    public void Open_RefusesAPathOutsideTheProject(string path)
    {
        var ex = Assert.Throws<DeployAIException>(() => UploadArchive.Open(Zip(("package.json", "{}"), (path, "x"))));

        Assert.Equal(UploadErrorCodes.InvalidArchive, ex.ErrorCode);
    }

    [Fact]
    public void Open_LeavesOutSymbolicLinks()
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var file = zip.CreateEntry("index.html").Open())
            {
                file.Write("hi"u8);
            }

            var link = zip.CreateEntry("passwd");
            link.ExternalAttributes = unchecked((int)0xA1FF0000);
            using var target = link.Open();
            target.Write("/etc/passwd"u8);
        }

        stream.Position = 0;
        using var archive = UploadArchive.Open(stream);

        Assert.Equal(["index.html"], Paths(archive));
    }

    [Fact]
    public void Read_CountsWhatComesOut_NotWhatTheZipDeclares()
    {
        // 51 MB of zeros is about 50 KB zipped.
        using var archive = UploadArchive.Open(Zip(("bomb.txt", new string('0', (int)UploadLimits.MaxFileBytes + 1024 * 1024))));

        var ex = Assert.Throws<DeployAIException>(() => archive.Files[0].Read());
        Assert.Equal(UploadErrorCodes.TooLarge, ex.ErrorCode);
    }

    [Fact]
    public void Open_RefusesWhatIsNotAZip_AndAZipWithNothingToDeploy()
    {
        Assert.Equal(UploadErrorCodes.InvalidArchive,
            Assert.Throws<DeployAIException>(() => UploadArchive.Open(new MemoryStream("not a zip"u8.ToArray()))).ErrorCode);
        Assert.Equal(UploadErrorCodes.Empty,
            Assert.Throws<DeployAIException>(() => UploadArchive.Open(Zip(("node_modules/a.js", "1")))).ErrorCode);
    }

    [Theory]
    [InlineData("build/", "build/a.js", true)]
    [InlineData("build/", "src/build/a.js", true)]
    [InlineData("/build", "src/build/a.js", false)]
    [InlineData("*.log", "a/b/x.log", true)]
    [InlineData("[Bb]in/", "x/Bin/a", true)]
    [InlineData("docs/**/*.tmp", "docs/a/b/c.tmp", true)]
    [InlineData("docs/*.tmp", "docs/a/c.tmp", false)]
    [InlineData("*.log\n!keep.log", "keep.log", false)]
    [InlineData("out/\n!out/keep.txt", "out/keep.txt", true)]
    [InlineData("# comment", "# comment", false)]
    public void GitIgnore_MatchesAsGitDoes(string rules, string path, bool ignored)
    {
        var ignore = new GitIgnoreRules();
        ignore.Add(string.Empty, rules);

        Assert.Equal(ignored, ignore.IsIgnored(path));
    }

    [Fact]
    public void GitIgnore_InAFolder_AppliesOnlyUnderIt()
    {
        var ignore = new GitIgnoreRules();
        ignore.Add("web", "/dist");

        Assert.True(ignore.IsIgnored("web/dist/a.js"));
        Assert.False(ignore.IsIgnored("dist/a.js"));
    }

    private static UploadFile File(string path, string sha) => new(path, sha, 1, false);

    [Fact]
    public void Merge_KeepsDeployAtsFiles_TakesTheUsersEdits_AndReportsWhatItReplaced()
    {
        var last = new Dictionary<string, string> { ["untouched.js"] = "1", ["edited.js"] = "1", ["removed.js"] = "1", ["Dockerfile"] = "1", ["config.js"] = "1" };
        UploadFile[] current =
        [
            File("untouched.js", "1"), File("edited.js", "1"), File("removed.js", "1"),
            File("Dockerfile", "deployat"), File("config.js", "deployat"), File("docker-compose.yml", "deployat"),
        ];
        UploadFile[] incoming = [File("untouched.js", "1"), File("edited.js", "2"), File("Dockerfile", "1"), File("config.js", "3"), File("new.js", "1")];

        var (files, replaced) = UploadRepository.Merge(last, current, incoming);

        Assert.Equal(
            ["Dockerfile=deployat", "config.js=3", "docker-compose.yml=deployat", "edited.js=2", "new.js=1", "untouched.js=1"],
            files.Select(f => $"{f.Path}={f.Sha}").Order(StringComparer.Ordinal));
        Assert.Equal(["config.js"], replaced);
    }

    [Fact]
    public void Merge_DropsDeployAtsFile_WhenTheUserNowHasAFolderOfThatName()
    {
        var (files, _) = UploadRepository.Merge(
            new Dictionary<string, string>(), [File("deploy", "deployat")], [File("deploy/run.sh", "1")]);

        Assert.Equal(["deploy/run.sh"], files.Select(f => f.Path));
    }

    [Theory]
    [InlineData("_uploads/0123456789abcdef0123456789abcdef", true)]
    [InlineData("_uploads/../other", false)]
    [InlineData("uploads/0123456789abcdef0123456789abcdef", false)]
    [InlineData("acme/shop", false)]
    public void RepositoryName_IsAnUploadOnlyForAnExactId(string name, bool isUpload) =>
        Assert.Equal(isUpload, UploadRepositoryName.IsUpload(name));

    [Fact]
    public void FetchAddress_IsMaskedInText()
    {
        var address = UploadFetchAddress.For("https://api.deployat.test/", new string('a', 64), Guid.Empty);

        var masked = UploadFetchAddress.Mask($"git clone '{address}' /artifacts");

        Assert.DoesNotContain("aaaa", masked);
        Assert.Contains("https://api.deployat.test/api/git/***/00000000000000000000000000000000.git", masked);
    }

    [Fact]
    public void Options_RefuseAHalfConfiguredBucket_AndALocalFolderInProduction()
    {
        var half = new UploadStorageOptionsValidator(allowLocalPath: true).Validate(null, new UploadStorageOptions { Bucket = "b" });
        var local = new UploadStorageOptionsValidator(allowLocalPath: false).Validate(null, new UploadStorageOptions { LocalPath = "x" });

        Assert.Contains("Uploads__SecretKey", half.FailureMessage);
        Assert.True(local.Failed);
        Assert.False(new UploadStorageOptionsValidator(false).Validate(null, new UploadStorageOptions()).Failed);
    }

    private sealed class FakeS3(Func<HttpRequestMessage, HttpResponseMessage> answer) : Amazon.Runtime.HttpClientFactory
    {
        public override HttpClient CreateHttpClient(Amazon.Runtime.IClientConfig clientConfig) => new(new Handler(answer));

        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(answer(request));
        }
    }

    [Fact]
    public async Task S3Store_ReadsExactlyTheRange_FromTheBucketByPath()
    {
        HttpRequestMessage? seen = null;
        var factory = new FakeS3(request =>
        {
            seen = request;
            return new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent) { Content = new ByteArrayContent("cde"u8.ToArray()) };
        });
        using var store = new DeployAI.Providers.HetznerStorage.S3UploadBlobStore(
            Options.Create(new UploadStorageOptions
            {
                Endpoint = "https://fsn1.example.test", Region = "fsn1", AccessKey = "a", SecretKey = "s", Bucket = "deployat-uploads",
            }),
            factory);

        await using var stream = await store.OpenAsync("uploads/x/y.objects", 2, 3, CancellationToken.None);
        using var reader = new StreamReader(stream);

        Assert.Equal("cde", await reader.ReadToEndAsync());
        Assert.Equal("/deployat-uploads/uploads/x/y.objects", seen!.RequestUri!.AbsolutePath);
        Assert.Equal("bytes=2-4", seen.Headers.Range?.ToString() ?? seen.Headers.GetValues("Range").Single());
    }
}
