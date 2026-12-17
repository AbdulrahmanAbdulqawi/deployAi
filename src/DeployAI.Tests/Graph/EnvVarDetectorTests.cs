using DeployAI.Core.Deployments.Graph;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Tests.Graph;

public class EnvVarDetectorTests
{
    /// <summary>
    /// The variables alone. Detect now also reports which sources it read, so that an empty result
    /// can be told apart from "none of those files exist here" — see the InconclusiveWhen… tests.
    /// </summary>
    private IReadOnlyList<DetectedEnvVar> DetectVars(EnvScanInputs inputs) => _detector.Detect(inputs).Variables;

    // Taken from yemenBreeze's real docker-compose.coolify.yml — the file this detector must
    // read correctly for the live end-to-end to work.
    private const string YemenBreezeCompose = """
        services:
          api:
            build: ./server/YemeniBreeze.Api
            environment:
              - ConnectionStrings__Default=Data Source=/data/yemenibreeze.db
              - Jwt__Key=${JWT_KEY}
              - Admin__Email=${ADMIN_EMAIL}
              - Admin__Password=${ADMIN_PASSWORD}
              - Cors__Origins__0=${SITE_ORIGIN}
              - Email__SmtpHost=${EMAIL_SMTP_HOST:-smtp-relay.brevo.com}
              - Email__SmtpPort=${EMAIL_SMTP_PORT:-587}
              - Email__SmtpUser=${EMAIL_SMTP_USER}
              - Email__SmtpKey=${EMAIL_SMTP_KEY}
              - Email__FromAddress=${EMAIL_FROM_ADDRESS}
              - Email__PublicBaseUrl=${SITE_ORIGIN}
              - Storage__Endpoint=${STORAGE_ENDPOINT}
              - Storage__Bucket=${STORAGE_BUCKET}
              - Storage__AccessKey=${STORAGE_ACCESS_KEY}
              - Storage__SecretKey=${STORAGE_SECRET_KEY}
        """;

    private readonly EnvVarDetector _detector = new();

    [Fact]
    public void Detect_ReadsYemenBreezeCompose_Completely()
    {
        var vars = DetectVars(new EnvScanInputs(ComposeContent: YemenBreezeCompose));
        var byName = vars.ToDictionary(v => v.Name);

        // SITE_ORIGIN appears twice (CORS + email base URL) and must dedupe to one entry.
        Assert.Single(vars, v => v.Name == "SITE_ORIGIN");

        Assert.True(byName["JWT_KEY"].IsSecret);
        Assert.True(byName["ADMIN_PASSWORD"].IsSecret);
        Assert.True(byName["STORAGE_SECRET_KEY"].IsSecret);
        Assert.False(byName["ADMIN_EMAIL"].IsSecret);

        // ${VAR:-default} carries its default; plain ${VAR} is required.
        Assert.True(byName["EMAIL_SMTP_HOST"].HasDefault);
        Assert.Equal("smtp-relay.brevo.com", byName["EMAIL_SMTP_HOST"].DefaultValue);
        Assert.Equal("587", byName["EMAIL_SMTP_PORT"].DefaultValue);
        Assert.False(byName["JWT_KEY"].HasDefault);
    }

    [Fact]
    public void Detect_ClassifiesForSmartFill()
    {
        var vars = DetectVars(new EnvScanInputs(ComposeContent: YemenBreezeCompose));
        var byName = vars.ToDictionary(v => v.Name);

        Assert.Equal(EnvVarCategory.Storage, byName["STORAGE_ENDPOINT"].Category);
        Assert.Equal(EnvVarCategory.Storage, byName["STORAGE_BUCKET"].Category);
        Assert.Equal(EnvVarCategory.AdminEmail, byName["ADMIN_EMAIL"].Category);
        Assert.Equal(EnvVarCategory.Domain, byName["SITE_ORIGIN"].Category);
        Assert.Equal(EnvVarCategory.Generic, byName["EMAIL_SMTP_USER"].Category);
    }

    // DATABASE_URL ends in _URL; misfiling it as Domain would smart-fill it with the site
    // domain — precisely wrong. Order of classification checks is what this pins.
    [Theory]
    [InlineData("DATABASE_URL", EnvVarCategory.Database)]
    [InlineData("REDIS_URL", EnvVarCategory.Database)]
    [InlineData("ConnectionStrings__Default", EnvVarCategory.Database)]
    [InlineData("S3_ENDPOINT", EnvVarCategory.Storage)]
    [InlineData("PUBLIC_BASE_URL", EnvVarCategory.Domain)]
    public void Classify_ChecksSpecificCategoriesFirst(string name, EnvVarCategory expected)
    {
        Assert.Equal(expected, EnvVarDetector.Classify(name));
    }

    [Fact]
    public void Detect_MergesMentionsAcrossSources()
    {
        var vars = DetectVars(new EnvScanInputs(
            ComposeContent: "  - Jwt__Key=${JWT_KEY}",
            DotEnvExampleContent: "JWT_KEY=\nAPI_RATE_LIMIT=100",
            GithubWorkflowContents: ["run: deploy\nenv:\n  JWT_KEY: ${{ secrets.JWT_KEY }}"]));

        var jwt = Assert.Single(vars, v => v.Name == "JWT_KEY");
        Assert.Equal(["compose", "dotenv", "github-actions"], jwt.SeenIn.Order().ToArray()
            is var s && s.SequenceEqual(["compose", "dotenv", "github-actions"]) ? s : jwt.SeenIn.Order().ToArray());

        var rateLimit = Assert.Single(vars, v => v.Name == "API_RATE_LIMIT");
        Assert.Equal("100", rateLimit.DefaultValue);
    }

    // "changeme" and "your-key-here" are instructions, not defaults — treating them as values
    // would deploy an app with a literal placeholder secret.
    [Fact]
    public void DotEnvPlaceholders_AreRequired_NotDefaults()
    {
        var vars = DetectVars(new EnvScanInputs(
            DotEnvExampleContent: "API_KEY=changeme\nSMTP_HOST=your-smtp-host\nREAL_DEFAULT=587"));

        Assert.False(vars.Single(v => v.Name == "API_KEY").HasDefault);
        Assert.False(vars.Single(v => v.Name == "SMTP_HOST").HasDefault);
        Assert.True(vars.Single(v => v.Name == "REAL_DEFAULT").HasDefault);
    }

    [Fact]
    public void AppsettingsEmptyLeaves_BecomeSectionKeyNames()
    {
        var vars = DetectVars(new EnvScanInputs(AppsettingsContent: """
            {
              "Logging": { "LogLevel": { "Default": "" } },
              "Jwt": { "Key": "" },
              "Email": { "SmtpHost": "smtp.example.com", "SmtpKey": "" }
            }
            """));

        var names = vars.Select(v => v.Name).ToArray();
        Assert.Contains("Jwt__Key", names);
        Assert.Contains("Email__SmtpKey", names);
        // Populated values are real config; Logging is framework noise.
        Assert.DoesNotContain("Email__SmtpHost", names);
        Assert.DoesNotContain(names, n => n.StartsWith("Logging"));
    }

    /// <summary>
    /// DeployAt's own appsettings.json commits nothing empty: its JWT secret reads
    /// "change-this-to-a-long-random-secret-for-development", its GitHub client id
    /// "your-github-client-id", its frontend URL http://localhost:4200. Counting only empty values
    /// as required, the compose generated for it passed two settings into the API container and
    /// would have run production on the JWT secret committed to a public repository — anyone could
    /// have signed their own login. A placeholder is an instruction, and a localhost address cannot
    /// be right inside a deployed container; neither is a value the deployment may keep.
    /// </summary>
    [Fact]
    public void AppsettingsPlaceholdersAndLocalhostValues_AreRequired_NotDefaults()
    {
        var vars = DetectVars(new EnvScanInputs(AppsettingsContent: """
            {
              "App": { "FrontendUrl": "http://localhost:4200", "Name": "DeployAt" },
              "GitHub": { "ClientId": "your-github-client-id", "CallbackPath": "/api/auth/github/callback" },
              "Jwt": { "Secret": "change-this-to-a-long-random-secret-for-development", "Issuer": "DeployAI" },
              "Encryption": { "Key": "change-this-encryption-key-for-development" },
              "Email": { "FromAddress": "deployai@localhost" }
            }
            """));

        var names = vars.Select(v => v.Name).ToArray();
        Assert.Contains("App__FrontendUrl", names);
        Assert.Contains("GitHub__ClientId", names);
        Assert.Contains("Jwt__Secret", names);
        Assert.Contains("Encryption__Key", names);
        Assert.All(vars, v => Assert.False(v.HasDefault));

        // Real values stay out, including an address that merely names localhost as a mail domain.
        Assert.DoesNotContain("App__Name", names);
        Assert.DoesNotContain("GitHub__CallbackPath", names);
        Assert.DoesNotContain("Jwt__Issuer", names);
        Assert.DoesNotContain("Email__FromAddress", names);
    }

    [Fact]
    public void DotEnvChangeThisPlaceholder_IsRequired_NotADefault()
    {
        var vars = DetectVars(new EnvScanInputs(DotEnvExampleContent: "JWT_SECRET=change-this-in-production"));

        Assert.False(vars.Single().HasDefault);
    }

    // Platform-injected names must never be asked of the user.
    [Fact]
    public void PlatformVariables_AreExcluded()
    {
        var vars = DetectVars(new EnvScanInputs(ComposeContent: """
            environment:
              - X=${COOLIFY_URL}
              - Y=${SERVICE_FQDN_WEB}
              - Z=${PORT}
              - K=${JWT_KEY}
            """));

        Assert.Single(vars);
        Assert.Equal("JWT_KEY", vars[0].Name);
    }

    [Fact]
    public void Detect_OrdersRequiredSecretsFirst()
    {
        var vars = DetectVars(new EnvScanInputs(ComposeContent: YemenBreezeCompose));

        Assert.True(vars[0].IsSecret && !vars[0].HasDefault);
        // Defaults sink to the bottom.
        Assert.True(vars[^1].HasDefault || !vars[^1].IsSecret);
    }

    [Fact]
    public void ReadmeFencedBlocks_AreScanned_ProseIsNot()
    {
        var vars = DetectVars(new EnvScanInputs(ReadmeContent: """
            Set these before deploying:

            ```
            APP_SECRET=
            ```

            NOT_A_VAR=this line is prose outside the fence
            """));

        Assert.Single(vars);
        Assert.Equal("APP_SECRET", vars[0].Name);
    }

    [Fact]
    public void Detect_IsInconclusive_WhenNoSourceFileWasFound()
    {
        // Regression: an empty result used to be indistinguishable from "this repo declares no
        // configuration". A real deploy went out on that ambiguity — the scan found nothing for a
        // repo whose API reads Jwt settings (its appsettings.json is nested under a monorepo path
        // the scan never read), the wizard skipped its environment step because there was nothing
        // to show, and the container died on startup with "Jwt configuration missing", restarting
        // until Coolify stopped it at 10 attempts.
        var scan = _detector.Detect(new EnvScanInputs());

        Assert.Empty(scan.Variables);
        Assert.Empty(scan.SourcesRead);
        Assert.True(scan.IsInconclusive);
        Assert.Contains("appsettings", scan.SourcesMissing);
        Assert.Contains("compose", scan.SourcesMissing);
    }

    [Fact]
    public void Detect_IsNotInconclusive_WhenAFileWasReadButDeclaredNothing()
    {
        // The other empty case, and the only one safe to deploy on: a file was read and genuinely
        // declares no variables. Distinguishing this from the case above is the whole point.
        var scan = _detector.Detect(new EnvScanInputs(AppsettingsContent: """
            { "Logging": { "LogLevel": { "Default": "Information" } } }
            """));

        Assert.Empty(scan.Variables);
        Assert.Contains("appsettings", scan.SourcesRead);
        Assert.False(scan.IsInconclusive);
    }

    [Fact]
    public void Detect_ReportsEverySourceAsReadOrMissing()
    {
        // No source may go unaccounted for: a scanner that is never fed has to show up as missing
        // rather than vanish, or coverage silently overstates itself as more scanners are added.
        var scan = _detector.Detect(new EnvScanInputs(ComposeContent: YemenBreezeCompose));

        Assert.Contains("compose", scan.SourcesRead);
        Assert.Equal(
            new[] { "appsettings", "compose", "dockerfile", "dotenv", "readme", "source", "workflows" },
            scan.SourcesRead.Concat(scan.SourcesMissing).OrderBy(s => s, StringComparer.Ordinal));
    }
}
