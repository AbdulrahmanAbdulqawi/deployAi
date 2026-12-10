using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;

namespace DeployAI.Tests.Deployments;

/// <summary>
/// The fingerprints a release records of what it pushed (plan item 4.1). They exist to answer "did
/// anything change since the last release" and "what exactly would a rollback restore", so two equal
/// inputs must hash equal however they were assembled, and any real change must move the hash.
/// </summary>
public class ReleaseFingerprintTests
{
    private const string HashPattern = "^sha256:[0-9a-f]{64}$";

    [Fact]
    public void SettingsHash_IsTheSameHoweverTheRequestWasConstructed()
    {
        var positional = new UpdateProviderApplicationConfigRequest(
            "nextjs", "web", ".next", "npm run build", "npm ci", "npm start", null, "nixpacks", "3000",
            HealthCheck: new ApplicationHealthCheck("/", "3000"));
        var named = new UpdateProviderApplicationConfigRequest(
            HealthCheck: new ApplicationHealthCheck(Port: "3000", Path: "/"),
            ExposedPort: "3000",
            CoolifyBuildPack: "nixpacks",
            StartCommand: "npm start",
            InstallCommand: "npm ci",
            BuildCommand: "npm run build",
            OutputDirectory: ".next",
            RootDirectory: "web",
            Framework: "nextjs");

        Assert.Equal(ReleaseFingerprint.SettingsHash(positional), ReleaseFingerprint.SettingsHash(named));
    }

    [Fact]
    public void SettingsHash_IsAPrefixedLowercaseSha256()
    {
        Assert.Matches(HashPattern, ReleaseFingerprint.SettingsHash(new UpdateProviderApplicationConfigRequest("dotnet")));
    }

    [Fact]
    public void SettingsHash_ChangesWhenOneFieldChanges()
    {
        var before = new UpdateProviderApplicationConfigRequest("dotnet", ExposedPort: "8080");
        var after = before with { ExposedPort = "8081" };

        Assert.NotEqual(ReleaseFingerprint.SettingsHash(before), ReleaseFingerprint.SettingsHash(after));
    }

    [Fact]
    public void SettingsHash_ChangesWhenANestedFieldChanges()
    {
        var before = new UpdateProviderApplicationConfigRequest("dotnet", HealthCheck: new ApplicationHealthCheck("/health", "8080"));
        var after = before with { HealthCheck = new ApplicationHealthCheck("/healthz", "8080") };

        Assert.NotEqual(ReleaseFingerprint.SettingsHash(before), ReleaseFingerprint.SettingsHash(after));
    }

    [Fact]
    public void SettingsHash_TellsAClearedStartFromAKeptOne()
    {
        var keep = new UpdateProviderApplicationConfigRequest("rails");
        var clear = keep with { ClearStartCommand = true };

        Assert.NotEqual(ReleaseFingerprint.SettingsHash(keep), ReleaseFingerprint.SettingsHash(clear));
    }

    [Fact]
    public void EnvHash_IgnoresOrder()
    {
        var a = new Dictionary<string, string> { ["A"] = "1", ["B"] = "2", ["C"] = "3" };
        var b = new[]
        {
            KeyValuePair.Create("C", "3"),
            KeyValuePair.Create("A", "1"),
            KeyValuePair.Create("B", "2"),
        };

        Assert.Equal(ReleaseFingerprint.EnvHash(a), ReleaseFingerprint.EnvHash(b));
        Assert.Matches(HashPattern, ReleaseFingerprint.EnvHash(a));
    }

    [Fact]
    public void EnvHash_ChangesWhenAValueChanges()
    {
        var before = new Dictionary<string, string> { ["DATABASE_URL"] = "postgres://a", ["PORT"] = "8080" };
        var after = new Dictionary<string, string> { ["DATABASE_URL"] = "postgres://b", ["PORT"] = "8080" };

        Assert.NotEqual(ReleaseFingerprint.EnvHash(before), ReleaseFingerprint.EnvHash(after));
    }

    [Fact]
    public void EnvHash_ChangesWhenAKeyIsRenamed()
    {
        var before = new Dictionary<string, string> { ["API_URL"] = "x" };
        var after = new Dictionary<string, string> { ["APP_URL"] = "x" };

        Assert.NotEqual(ReleaseFingerprint.EnvHash(before), ReleaseFingerprint.EnvHash(after));
    }

    [Fact]
    public void EnvHash_KeepsTheLastValueOfADuplicatedKey()
    {
        var duplicated = new[] { KeyValuePair.Create("A", "old"), KeyValuePair.Create("A", "new") };
        var single = new[] { KeyValuePair.Create("A", "new") };

        Assert.Equal(ReleaseFingerprint.EnvHash(single), ReleaseFingerprint.EnvHash(duplicated));
    }

    [Fact]
    public void EnvHash_TreatsANullValueAsEmpty()
    {
        var nullValue = new[] { KeyValuePair.Create("A", (string)null!) };
        var empty = new[] { KeyValuePair.Create("A", "") };

        Assert.Equal(ReleaseFingerprint.EnvHash(empty), ReleaseFingerprint.EnvHash(nullValue));
    }

    [Fact]
    public void EnvHash_OfNothingIsStableAndNotNull()
    {
        var first = ReleaseFingerprint.EnvHash([]);
        var second = ReleaseFingerprint.EnvHash(new Dictionary<string, string>());

        Assert.Matches(HashPattern, first);
        Assert.Equal(first, second);
        Assert.NotEqual(first, ReleaseFingerprint.EnvHash(new Dictionary<string, string> { ["A"] = "" }));
    }

    [Fact]
    public void EnvHash_PinsTheCanonicalForm()
    {
        // Golden vectors: a silent change to the canonical text (sort order, separator, newline,
        // algorithm) would change every stored fingerprint, so it must fail here.
        Assert.Equal(
            "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            ReleaseFingerprint.EnvHash([]));
        Assert.Equal(
            "sha256:c7a825d3c7e2bf2fdabb5e4281e29c23ed15818b77fd7267a3eb105e0819e9a8",
            ReleaseFingerprint.EnvHash(new Dictionary<string, string> { ["B"] = "", ["A"] = "1" }));
    }

    [Fact]
    public void ImageTag_IsTheApplicationThenTheCommit()
    {
        Assert.Equal("abc123:0f1e2d", ReleaseFingerprint.ImageTag("abc123", "0f1e2d"));
    }

    [Theory]
    [InlineData(null, "0f1e2d")]
    [InlineData("", "0f1e2d")]
    [InlineData("  ", "0f1e2d")]
    [InlineData("abc123", null)]
    [InlineData("abc123", "")]
    [InlineData("abc123", " ")]
    public void ImageTag_IsNullWhenEitherPartIsMissing(string? applicationId, string? commitSha)
    {
        Assert.Null(ReleaseFingerprint.ImageTag(applicationId, commitSha));
    }
}
