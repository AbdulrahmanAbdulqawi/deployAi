using DeployAI.Core.Deployments.Graph;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Tests.Graph;

/// <summary>
/// The settings an app's own code reads. A Go test app that refused to start without ADMIN_EMAIL and
/// ADMIN_PASSWORD (2026-12-15) declared them nowhere but in <c>os.Getenv</c>; the settings scan read only
/// configuration files, found nothing, and the wizard deployed it without asking for either.
/// </summary>
public class EnvVarDetectorSourceTests
{
    private static DetectedEnvVar[] Scan(params string[] sources) =>
        new EnvVarDetector().Detect(new EnvScanInputs(SourceContents: sources)).Variables.ToArray();

    [Theory]
    [InlineData("go", """email := os.Getenv("ADMIN_EMAIL")""")]
    [InlineData("python", """email = os.environ["ADMIN_EMAIL"]""")]
    [InlineData("node", """const email = process.env.ADMIN_EMAIL;""")]
    [InlineData("node-bracket", """const email = process.env['ADMIN_EMAIL'];""")]
    [InlineData("php", """'email' => env('ADMIN_EMAIL'),""")]
    [InlineData("ruby", """email = ENV["ADMIN_EMAIL"]""")]
    [InlineData("ruby-fetch", """email = ENV.fetch("ADMIN_EMAIL")""")]
    public void ASettingTheCodeReadsWithNoFallback_IsRequired(string language, string code)
    {
        var found = Assert.Single(Scan(code));

        Assert.True(found.Name == "ADMIN_EMAIL", language);
        Assert.False(found.HasDefault, language);
    }

    [Theory]
    [InlineData("python", """level = os.environ.get("LOG_LEVEL", "info")""", "info")]
    [InlineData("python-getenv", """level = os.getenv('LOG_LEVEL', 'info')""", "info")]
    [InlineData("node", """const level = process.env.LOG_LEVEL || 'info';""", "info")]
    [InlineData("node-nullish", """const level = process.env.LOG_LEVEL ?? "info";""", "info")]
    [InlineData("php", """'level' => env('LOG_LEVEL', 'info'),""", "info")]
    [InlineData("ruby", """level = ENV.fetch("LOG_LEVEL", "info")""", "info")]
    public void ASettingTheCodeReadsWithAFallback_IsOptional_WithThatDefault(string language, string code, string expected)
    {
        var found = Assert.Single(Scan(code));

        Assert.True(found.Name == "LOG_LEVEL", language);
        Assert.True(found.HasDefault, language);
        Assert.Equal(expected, found.DefaultValue);
    }

    [Fact]
    public void ASecretTheCodeReads_IsMarkedSecret_AndPlatformNamesAreLeftOut()
    {
        var found = Scan("""
            password := os.Getenv("ADMIN_PASSWORD")
            port := os.Getenv("PORT")
            env := os.Getenv("NODE_ENV")
            """);

        var password = Assert.Single(found);
        Assert.Equal("ADMIN_PASSWORD", password.Name);
        Assert.True(password.IsSecret);
    }

    /// <summary>
    /// The Next.js test app's instrumentation.js reads NEXT_RUNTIME, which Next.js sets itself; Settings asked
    /// the user to type it (2026-12-15).
    /// </summary>
    [Fact]
    public void AFrameworksOwnRuntimeName_IsLeftOut()
    {
        var found = Scan("""
            if (process.env.NEXT_RUNTIME === "nodejs") {}
            const secret = process.env.SESSION_SECRET;
            """);

        Assert.Equal("SESSION_SECRET", Assert.Single(found).Name);
    }

    [Fact]
    public void ReadingSource_IsCountedAsLookedAt()
    {
        var scan = new EnvVarDetector().Detect(new EnvScanInputs(SourceContents: ["package main"]));

        Assert.Contains("source", scan.SourcesRead);
        Assert.False(scan.IsInconclusive);
    }
}
