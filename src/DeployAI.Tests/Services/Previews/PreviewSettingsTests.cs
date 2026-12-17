using DeployAI.Api.Services.Previews;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;

namespace DeployAI.Tests.Services.Previews;

/// <summary>
/// Plan item 5.6 (doc 14 DD-11): a preview gets production's ordinary settings, its references resolved
/// against the preview's own hosts, and none of production's secrets or database and storage connections —
/// those are named, never valued, as left out.
/// </summary>
public class PreviewSettingsTests
{
    private const string ProductionSite = "http://web-prod.203.0.113.7.sslip.io";
    private const string PreviewSite = "http://pr-12-web.203.0.113.7.sslip.io";

    private static ProviderEnvVar Live(string key, string? value, string type = ProviderEnvVarTypes.Plain, bool hidden = false, bool buildTime = false) =>
        new($"id-{key}", key, value, type, [], hidden, buildTime);

    private static EnvBinding Bound(string key, ValueSource source, string value, bool secret = false) =>
        new(key, source, value, BuildTime: false, Secret: secret, Why: "test");

    private static ResolvedService Resolved(params ResolvedEnv[] env) =>
        new("api", ServiceKind.Web, env, [], "0000000000000000");

    private static PreviewSettingsPlan Plan(
        IReadOnlyList<ProviderEnvVar>? production,
        IReadOnlyList<EnvBinding>? bindings = null,
        ResolvedService? resolved = null,
        IReadOnlyCollection<string>? userSecrets = null) =>
        PreviewSettings.Plan(new PreviewSettingsInput(
            production,
            bindings ?? [],
            resolved ?? Resolved(),
            userSecrets ?? [],
            new Dictionary<string, string> { [ProductionSite] = PreviewSite }));

    private static string? Written(PreviewSettingsPlan plan, string key) =>
        plan.Writes.SingleOrDefault(w => w.Key == key)?.Value;

    [Fact]
    public void OrdinarySettingsAreCopied_InProductionScope_AsPlainOrBuildTime()
    {
        var plan = Plan([Live("LOG_LEVEL", "info"), Live("VITE_FEATURE", "on", ProviderEnvVarTypes.BuildTime, buildTime: true)]);

        Assert.Equal("info", Written(plan, "LOG_LEVEL"));
        Assert.Equal(ProviderEnvVarTypes.BuildTime, plan.Writes.Single(w => w.Key == "VITE_FEATURE").Type);
        // No "preview" target: the copy is an app of its own, and is_preview false is stated on every write.
        Assert.All(plan.Writes, w => Assert.Empty(w.Targets));
        Assert.Empty(plan.LeftOut);
    }

    [Fact]
    public void ASecretIsNeverCopied_WhetherTheProviderHidesIt_TheUserMarkedIt_OrTheAppModelDid()
    {
        var plan = Plan(
            [
                Live("STRIPE_KEY", "sk_live_1", ProviderEnvVarTypes.Secret),
                Live("HIDDEN", null, hidden: true),
                Live("MAIL_PASSWORD", "hunter2"),
                Live("Jwt__Key", "generated-key")
            ],
            bindings: [Bound("Jwt__Key", ValueSource.Generated, "generated", secret: true)],
            userSecrets: ["MAIL_PASSWORD"]);

        Assert.Empty(plan.Writes);
        Assert.Equal(["HIDDEN", "Jwt__Key", "MAIL_PASSWORD", "STRIPE_KEY"], plan.LeftOut);
        Assert.DoesNotContain(plan.Writes, w => w.Value.Contains("sk_live") || w.Value.Contains("hunter2"));
    }

    [Fact]
    public void DatabaseAndStorageConnectionsAreNeverCopied_AndSayADatabaseIsNeeded()
    {
        var plan = Plan(
            [
                Live("ConnectionStrings__Default", "Host=db;Password=p"),
                Live("DATABASE_URL", "postgres://u:p@db:5432/app"),
                Live("REDIS_URL", "redis://cache:6379"),
                Live("S3_BUCKET", "uploads"),
                Live("Storage__SecretKey", "abc"),
                Live("APP_NAME", "breeze")
            ]);

        Assert.Equal(["APP_NAME"], plan.Writes.Select(w => w.Key));
        Assert.Equal(["ConnectionStrings__Default", "DATABASE_URL", "REDIS_URL", "S3_BUCKET", "Storage__SecretKey"], plan.LeftOut);
        Assert.True(plan.NeedsDatabase);
    }

    [Fact]
    public void AReferenceIsResolvedAgainstThePreviewsHosts_NeverProductions()
    {
        var plan = Plan(
            [Live("Cors__Origins__0", ProductionSite), Live("FRONTEND_URL", ProductionSite)],
            bindings: [Bound("Cors__Origins__0", ValueSource.Reference, "${{web.PUBLIC_URL}}")],
            resolved: Resolved(new ResolvedEnv("Cors__Origins__0", PreviewSite, false, false, "reference web.PUBLIC_URL")));

        Assert.Equal(PreviewSite, Written(plan, "Cors__Origins__0"));
        // Not bound by a reference, but holding production's address: it is moved to the preview's.
        Assert.Equal(PreviewSite, Written(plan, "FRONTEND_URL"));
        Assert.DoesNotContain(plan.Writes, w => w.Value.Contains("web-prod"));
    }

    [Fact]
    public void AReferenceThePreviewCannotAnswer_IsLeftOut_NotCopiedFromProduction()
    {
        var resolved = new ResolvedService(
            "api", ServiceKind.Web, [],
            [new UnresolvedEnv("DATABASE_URL", "${{postgres.URL}}", "This preview has no database yet", CouldNotLook: false)],
            "0000000000000000");

        var plan = Plan(
            [Live("DATABASE_URL", "postgres://u:p@db:5432/app")],
            bindings: [Bound("DATABASE_URL", ValueSource.Reference, "${{postgres.URL}}")],
            resolved: resolved);

        Assert.Empty(plan.Writes);
        Assert.Equal(["DATABASE_URL"], plan.LeftOut);
        Assert.True(plan.NeedsDatabase);
    }

    [Fact]
    public void ASystemSettingIsWrittenForThePreview()
    {
        var plan = Plan(
            [],
            resolved: Resolved(new ResolvedEnv("DEPLOYAT_ENVIRONMENT", "pr-12", false, false, "system")));

        Assert.Equal("pr-12", Written(plan, "DEPLOYAT_ENVIRONMENT"));
    }

    [Fact]
    public void ProductionSettingsThatCouldNotBeRead_LeaveOnlyWhatReferencesGive()
    {
        var plan = Plan(
            production: null,
            resolved: Resolved(new ResolvedEnv("Cors__Origins__0", PreviewSite, false, false, "reference web.PUBLIC_URL")));

        Assert.Equal(["Cors__Origins__0"], plan.Writes.Select(w => w.Key));
    }
}
