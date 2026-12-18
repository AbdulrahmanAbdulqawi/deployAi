using System.Text;
using DeployAI.Api.Hubs;
using DeployAI.Api.Middleware;
using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Checks;
using DeployAI.Api.Services.Detection;
using DeployAI.Api.Services.DeploymentTemplates;
using DeployAI.Api.Services.Releases;
using DeployAI.Api.Services.Uploads;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Data;
using DeployAI.Infrastructure;
using DeployAI.Infrastructure.Options;
using DeployAI.Providers;
using Hangfire;
using Hangfire.PostgreSql;
using Hangfire.MemoryStorage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<AppOptions>(builder.Configuration.GetSection(AppOptions.SectionName));
var appOptions = builder.Configuration.GetSection(AppOptions.SectionName).Get<AppOptions>() ?? new AppOptions();

// Enums ship as their names, not their integers, for every response DTO. Written once as a
// convention rather than per-enum [JsonConverter] attributes: an enum shipped as an integer is
// invisible until a TypeScript comparison silently misses, which is how a DNS-pending domain came to
// be labelled "Removed" in the domains panel. A rule that depends on remembering an attribute on each
// new enum is one someone will eventually not remember.
builder.Services.AddControllers()
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(
            new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    // Several controllers declare a nested request DTO with the same short name (e.g.
    // ProvisionRailwayDatabasesRequest exists on both ProjectsController and
    // RailwayManagementController) - Swashbuckle's default schemaId is just the type name, so it
    // throws on the first collision. Use the full type name (including declaring type) instead.
    options.CustomSchemaIds(type => type.ToString());

    var xmlPath = Path.Combine(AppContext.BaseDirectory, "DeployAI.Api.xml");
    if (File.Exists(xmlPath))
    {
        options.IncludeXmlComments(xmlPath);
    }
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddSignalR();

builder.Services.AddDbContext<DeployAIDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Default")));

builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddDeploymentProviders();
builder.Services.AddProjectUploads(builder.Configuration, builder.Environment);

// The (repo, sha) snapshot cache (doc 14 DD-1, DD-2). Infrastructure registers the GitHub-reading
// RepositorySnapshotService as the source; it is replaced here, not added beside, so every consumer
// of IRepositorySnapshotSource goes through the cache and the uncached service is reachable only
// as the decorator's inner. The store lives in the API because Infrastructure does not reference Data.
builder.Services.AddScoped<IRepositorySnapshotStore, EfRepositorySnapshotStore>();
builder.Services.Replace(ServiceDescriptor.Scoped<IRepositorySnapshotSource, CachingRepositorySnapshotSource>());

// The one entry point deploy-time consumers call for detection. Scoped because it memoises per
// (project, ref) for one Hangfire job, so the orchestrator and the SSR provisioner detect once.
// It needs an IDetectionPipeline, which the pipeline's own change (plan item 1.13) registers.
builder.Services.AddScoped<IDetectionService, DetectionService>();
builder.Services.AddScoped<ISpecOverrideService, SpecOverrideService>();
// Puts every project on the service/environment model (plan item 3.5), on every deploy and at
// creation, so a project made before the model existed gets it on its next deploy.
builder.Services.AddScoped<IAppModelService, AppModelService>();
builder.Services.AddScoped<IServiceEnvironmentWriter, ServiceEnvironmentWriter>();
builder.Services.AddScoped<IAppReconcileService, AppReconcileService>();
// Confirmed cron services as scheduled tasks on the app that runs their code (plan item 3.15).
// Not yet called by the deploy; plan item 3.18 wires it.
builder.Services.AddScoped<ICronTaskSync, CronTaskSync>();
builder.Services.AddScoped<IVolumeSync, VolumeSync>();
builder.Services.AddScoped<IDatastoreProvisioningService, DatastoreProvisioningService>();
// What each plan proposes to remove and the user's consent to it (DD-7, plan item 3.21). Records only;
// nothing calls it to delete anything yet.
builder.Services.AddScoped<IRemovalConsentService, RemovalConsentService>();
// Worker build stages for a user's own Dockerfile, offered as one pull request (plan item 3.34).
// Not yet called by the deploy; plan item 3.35 wires it.
builder.Services.AddScoped<IWorkerStagePullRequestService, WorkerStagePullRequestService>();
// The layout the server-side deploy-time file readers read through: the detected unit at the
// pinned ref, the one-level resolver only when detection has no unit (plan item 1.19).
builder.Services.AddScoped<IBoundUnitLayoutSource, BoundUnitLayoutSource>();
builder.Services.AddScoped<IDetectionPlanService, DetectionPlanService>();

builder.Services.AddSingleton<IOAuthStateStore, InMemoryOAuthStateStore>();
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
builder.Services.AddScoped<IProviderCredentialTokenService, ProviderCredentialTokenService>();

// DeployAt's own Coolify (plan item 6.1, D-S): from Platform__* environment variables, all or none.
// ValidateOnStart because options here used to bind unvalidated, and a blank secret then failed at first
// use inside a feature instead of at boot (docs/gaps/operator-credentials.md). The write check runs in
// the background: an unreachable Coolify must not keep the rest of DeployAt from starting.
builder.Services.AddOptions<PlatformOptions>()
    .Bind(builder.Configuration.GetSection(PlatformOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<PlatformOptions>, PlatformOptionsValidator>();
// Plan item 6.6: every platform app's <app>.deployat.com record, written through the operator's DNS account
// (Platform__DnsProvider, Platform__DnsCredentials__*); a misspelt provider or a missing field fails boot.
builder.Services.AddSingleton<IValidateOptions<PlatformOptions>, DeployAI.Api.Services.Platform.PlatformDnsOptionsValidator>();
builder.Services.AddScoped<DeployAI.Api.Services.Platform.IPlatformDomainService, DeployAI.Api.Services.Platform.PlatformDomainService>();
builder.Services.AddSingleton<DeployAI.Api.Services.Platform.IPlatformStatus, DeployAI.Api.Services.Platform.PlatformStatusService>();
builder.Services.AddSingleton<DeployAI.Api.Services.Platform.PlatformSecretRedactor>();
builder.Services.AddScoped<DeployAI.Api.Services.Platform.IPlatformConnectionService, DeployAI.Api.Services.Platform.PlatformConnectionService>();
builder.Services.AddScoped<DeployAI.Api.Services.Platform.IPlatformDestinationService, DeployAI.Api.Services.Platform.PlatformDestinationService>();
builder.Services.AddScoped<DeployAI.Api.Services.Platform.IPlatformGithubSourceCheck, DeployAI.Api.Services.Platform.PlatformGithubSourceCheck>();
builder.Services.AddHostedService<DeployAI.Api.Services.Platform.PlatformWriteCheckHostedService>();
// Dedicated servers (plan item 6.5, D-Q): switched on per user by an operator, built by the job below,
// and where that user's new platform apps go once Coolify validates them.
builder.Services.AddScoped<DeployAI.Api.Services.Platform.DedicatedServerService>();
builder.Services.AddScoped<DeployAI.Api.Services.Platform.IDedicatedServerService>(sp => sp.GetRequiredService<DeployAI.Api.Services.Platform.DedicatedServerService>());
builder.Services.AddScoped<DeployAI.Api.Services.Platform.IPlatformPlacement>(sp => sp.GetRequiredService<DeployAI.Api.Services.Platform.DedicatedServerService>());
builder.Services.AddScoped<DeployAI.Api.Services.Platform.DedicatedServerProvisioningJob>();
builder.Services.AddScoped<IFrontendEnvironmentWiringService, FrontendEnvironmentWiringService>();
builder.Services.AddScoped<IServerDockerfileProvisioner, ServerDockerfileProvisioner>();
builder.Services.AddScoped<ISsrWebsiteBuildProvisioner, SsrWebsiteBuildProvisioner>();
builder.Services.AddScoped<IDeploymentVerificationService, DeploymentVerificationService>();
builder.Services.AddScoped<IDeploymentReadinessService, DeploymentReadinessService>();
builder.Services.AddScoped<IDeploymentSetupService, DeploymentSetupService>();
builder.Services.AddScoped<IProjectBranchDeployService, ProjectBranchDeployService>();
// Plan 4.6: tells GitHub a commit is being released and where it went live; wired into the run by 4.9.
builder.Services.AddScoped<IGitHubReleaseStatusReporter, GitHubReleaseStatusReporter>();
builder.Services.Configure<FixBuildOptions>(builder.Configuration.GetSection(FixBuildOptions.SectionName));
builder.Services.AddScoped<IProcessBuildRunner, ProcessBuildRunner>();
builder.Services.AddScoped<IFixBuildWorkspaceService, FixBuildWorkspaceService>();
builder.Services.AddScoped<IDeploymentFailureAnalyzer, DeploymentFailureAnalyzer>();
builder.Services.AddScoped<IMissingConfigurationDetector, MissingConfigurationDetector>();
builder.Services.AddScoped<IDeploymentFixService, DeploymentFixService>();
builder.Services.AddScoped<IDeploymentFixGenerator, ClaudeDeploymentFixGenerator>();
builder.Services.AddSingleton<DeploymentTemplateCatalog>();
builder.Services.AddSingleton<DeploymentTemplateResolver>();
builder.Services.AddScoped<DeploymentFileScaffolder>();
builder.Services.AddScoped<DeploymentSetupFileFetcher>();
builder.Services.AddScoped<TemplateDeploymentFileGenerator>();
builder.Services.AddScoped<HybridDeploymentFileGenerator>();
builder.Services.AddScoped<GraphComposeFileGenerator>();
builder.Services.AddScoped<IDeploymentFileGeneratorSelector, DeploymentFileGeneratorSelector>();
builder.Services.Configure<DeployAI.Infrastructure.Options.AnthropicOptions>(
    builder.Configuration.GetSection(DeployAI.Infrastructure.Options.AnthropicOptions.SectionName));
builder.Services.AddHttpClient<AnthropicMessageClient>((sp, client) =>
{
    var options = sp.GetRequiredService<IOptions<AnthropicOptions>>().Value;
    client.Timeout = TimeSpan.FromSeconds(Math.Max(60, options.RequestTimeoutSeconds));
});
builder.Services.AddRequestTimeouts(options =>
{
    var anthropic = builder.Configuration
        .GetSection(AnthropicOptions.SectionName)
        .Get<AnthropicOptions>() ?? new AnthropicOptions();
    options.AddPolicy(
        "claude-agent",
        TimeSpan.FromMinutes(Math.Max(5, anthropic.AgentRequestTimeoutMinutes)));
});
builder.Services.AddScoped<EnvironmentDriftCheckJob>();
builder.Services.AddScoped<ProjectHealthMonitorJob>();
builder.Services.AddScoped<PreviewTeardownJob>();

builder.Services.Configure<FleetVerificationOptions>(
    builder.Configuration.GetSection(FleetVerificationOptions.SectionName));
// Singleton, because it owns the concurrency and must not hold a scoped DbContext; the per-project
// work it hands out is scoped, one scope per project.
builder.Services.AddSingleton<IFleetVerificationService, FleetVerificationService>();
builder.Services.AddScoped<IProjectSweepRunner, ProjectSweepRunner>();
builder.Services.AddScoped<IProjectVerificationService, ProjectVerificationService>();
builder.Services.AddScoped<IProjectVerificationRecorder, ProjectVerificationRecorder>();
builder.Services.AddScoped<IFleetHealthNotificationService, FleetHealthNotificationService>();
builder.Services.AddScoped<DeployAI.Api.Services.Platform.IPlatformOperatorAlerts, DeployAI.Api.Services.Platform.PlatformOperatorAlerts>();
// Each contributor is one family of checks. Adding a kind of check is a registration here, not an
// edit to a method that every other check also lives in.
builder.Services.AddScoped<IProjectCheckContributor, DeploymentUrlChecks>();
builder.Services.AddScoped<IProjectCheckContributor, ProviderExistenceCheck>();
builder.Services.AddScoped<IProjectCheckContributor, ProviderConnectionCheck>();
builder.Services.AddScoped<IProjectCheckContributor, RuntimeExceptionVerificationCheck>();
builder.Services.AddScoped<IProjectCheckContributor, DomainHealthCheck>();
builder.Services.AddScoped<IProjectCheckContributor, ConfigurationCheck>();
// Plan item 6.8: a real connection attempt between two users' containers on DeployAt's shared server.
builder.Services.AddScoped<IProjectCheckContributor, PlatformIsolationCheck>();
// Singleton: the point of the cache is to be shared across the sweep's per-project scopes.
builder.Services.AddSingleton<IProviderCredentialValidationCache, ProviderCredentialValidationCache>();
builder.Services.AddScoped<IGitHubWebhookRegistrationService, GitHubWebhookRegistrationService>();
builder.Services.AddScoped<IGitHubWebhookHandler, GitHubWebhookHandler>();
// Plan items 5.4-5.8: a pull request's preview environment, and the job that deploys it.
builder.Services.AddScoped<DeployAI.Api.Services.Previews.IPullRequestPreviewHandler, DeployAI.Api.Services.Previews.PullRequestPreviewHandler>();
builder.Services.AddScoped<DeployAI.Api.Services.Previews.PreviewDeployJob>();
// A push replaces a deployment of its project that has not started (plan item 4.5, DD-14).
builder.Services.AddScoped<IDeploymentCoalescer, DeploymentCoalescer>();
// Plan item 5.3: a push to a project that waits for its GitHub checks is held until they finish.
builder.Services.AddScoped<DeployAI.Api.Services.Releases.CommitChecksGateJob>();
builder.Services.AddScoped<IDeploymentNotificationService, DeploymentNotificationService>();
builder.Services.AddScoped<IDeploymentRestoreService, DeploymentRestoreService>();
builder.Services.AddSingleton<IProviderHealthService, ProviderHealthService>();
builder.Services.AddHttpClient();
builder.Services.AddScoped<IDeploymentOrchestrator, DeploymentOrchestrator>();
builder.Services.AddScoped<IPublishService, PublishService>();
builder.Services.AddScoped<IBranchDivergenceCheck, BranchDivergenceCheck>();
builder.Services.AddScoped<IProjectShapeService, ProjectShapeService>();
builder.Services.AddScoped<DeploymentJobRunner>();
builder.Services.AddScoped<DeployAI.Api.Services.Releases.IReleaseLedger, DeployAI.Api.Services.Releases.ReleaseLedger>();
// One running deploy per app: two overlapping deploys of one Coolify app raced on its single pinned
// commit. TimeProvider.System is registered below.
builder.Services.Configure<DeployRunGateOptions>(builder.Configuration.GetSection(DeployRunGateOptions.SectionName));
builder.Services.AddScoped<IDeployTargetRunGate, DeployTargetRunGate>();
builder.Services.AddScoped<CommitPinReleaseJob>();
// Plan item 4.37: a release's first minutes of runtime output, kept in its deploy log.
builder.Services.Configure<RuntimeLogCaptureOptions>(builder.Configuration.GetSection(RuntimeLogCaptureOptions.SectionName));
builder.Services.AddScoped<RuntimeLogCaptureJob>();
// Going back to an earlier release of one service (plan item 4.7, DD-8), and the job that watches it.
builder.Services.AddScoped<DeployAI.Api.Services.Releases.IReleaseRollbackService, DeployAI.Api.Services.Releases.ReleaseRollbackService>();
builder.Services.AddScoped<DeployAI.Api.Services.Releases.ReleaseRollbackJob>();
// Domains advance on a schedule of their own rather than only during a deploy: DNS appears when
// the user's provider gets round to it, and a certificate is issued a minute or two after that.
builder.Services.AddScoped<IDomainService, DomainService>();
builder.Services.AddScoped<IDomainReconciliationScheduler, DomainReconciliationScheduler>();
builder.Services.AddScoped<DomainReconciliationJob>();
builder.Services.AddScoped<IDomainPurchaseService, DomainPurchaseService>();
builder.Services.AddSingleton(TimeProvider.System);
// Holds an in-flight approval's PKCE verifier for the ten minutes the provider's link is valid.
// Deliberately not persisted: losing one on restart costs a click, and it is a secret whose whole
// purpose is to be short-lived.
builder.Services.AddMemoryCache();
builder.Services.AddScoped<IRailwayDatabaseProvisioningService, RailwayDatabaseProvisioningService>();
builder.Services.AddScoped<IObjectStorageVerifier, ObjectStorageVerifier>();
builder.Services.AddScoped<IObjectStorageProvisioningService, ObjectStorageProvisioningService>();
builder.Services.AddSingleton<DeployAI.Infrastructure.GitHub.IObjectStorageNeedDetector, DeployAI.Infrastructure.GitHub.ObjectStorageNeedDetector>();
builder.Services.AddScoped<IObjectStorageAutoProvisioner, ObjectStorageAutoProvisioner>();
builder.Services.AddScoped<IRequiredConfigurationCheck, RequiredConfigurationCheck>();
builder.Services.AddScoped<IRuntimeExceptionCheck, RuntimeExceptionCheck>();
builder.Services.AddScoped<IProjectTeardownService, ProjectTeardownService>();
builder.Services.AddScoped<IDataServiceInspectionService, DataServiceInspectionService>();

var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidAudience = jwtOptions.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.Secret)),
            NameClaimType = "sub"
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;
                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs/deployments"))
                {
                    context.Token = accessToken;
                }

                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

if (builder.Environment.IsEnvironment("Testing"))
{
    // Hangfire's configuration is process-static, and the test suite runs many hosts in one
    // process. AddHangfire points the global log provider at each host's own ILoggerFactory, so once
    // any host was disposed the next one to build a BackgroundJobClient threw
    // ObjectDisposedException, and an unrelated settings save answered 500 about once in 30 parallel
    // runs (plan item 1.30). A log provider that belongs to no host cannot be disposed under another.
    // No server either: a job enqueued by one test must not run inside whichever host happens to own
    // the static storage and activator, and no test relies on a job actually running.
    builder.Services.AddHangfire(config => config
        .UseMemoryStorage()
        .UseLogProvider(new NoHangfireLogging()));
}
else
{
    builder.Services.AddHangfire(config =>
        config.UsePostgreSqlStorage(
            options => options.UseNpgsqlConnection(builder.Configuration.GetConnectionString("Default")),
            HangfireStorageOptionsFactory.Create()));
    builder.Services.AddHangfireServer();
}

builder.Services.AddCors(options =>
{
    options.AddPolicy("Frontend", policy =>
    {
        if (builder.Environment.IsDevelopment())
        {
            policy.SetIsOriginAllowed(DevCorsOriginPolicy.IsLocalDevOrigin);
        }
        else
        {
            policy.WithOrigins(appOptions.FrontendUrl);
        }

        policy.AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

var app = builder.Build();

if (!app.Environment.IsEnvironment("Testing"))
{
    var connectionString = app.Configuration.GetConnectionString("Default");
    if (!string.IsNullOrWhiteSpace(connectionString))
    {
        EnsureDatabaseExists(connectionString);
    }

    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.Database.Migrate();
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseMiddleware<ExceptionHandlingMiddleware>();
app.UseRequestTimeouts();
app.UseCors("Frontend");
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<DeploymentHub>("/hubs/deployments");
app.MapHangfireDashboard("/hangfire");

if (!app.Environment.IsEnvironment("Testing"))
{
    RecurringJob.AddOrUpdate<EnvironmentDriftCheckJob>(
        "environment-drift-check",
        job => job.RunAsync(CancellationToken.None),
        "0 */6 * * *");
    RecurringJob.AddOrUpdate<ProjectHealthMonitorJob>(
        "project-health-monitor",
        job => job.RunAsync(CancellationToken.None),
        "0 * * * *");
    // Plan item 5.7: a preview past its expiry is torn down, and a partial teardown is retried here.
    RecurringJob.AddOrUpdate<PreviewTeardownJob>(
        "preview-teardown",
        job => job.RunAsync(CancellationToken.None),
        "30 * * * *");
    RecurringJob.AddOrUpdate<UploadCleanupJob>(
        "upload-cleanup",
        job => job.RunAsync(CancellationToken.None),
        "15 3 * * *");
    // Plan item 6.5: a dedicated server that is wanted or still validating moves one step on. The
    // switch-on enqueues the same method, so a run that stopped anywhere is picked up here.
    RecurringJob.AddOrUpdate<DeployAI.Api.Services.Platform.DedicatedServerProvisioningJob>(
        "dedicated-server-provisioning",
        job => job.RunAsync(CancellationToken.None),
        "*/2 * * * *");
}

app.Run();

static void EnsureDatabaseExists(string connectionString)
{
    var builder = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
    var databaseName = builder.Database;
    if (string.IsNullOrWhiteSpace(databaseName))
    {
        return;
    }

    builder.Database = "postgres";
    using var connection = new Npgsql.NpgsqlConnection(builder.ConnectionString);
    connection.Open();

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT 1 FROM pg_database WHERE datname = @name
        """;
    command.Parameters.AddWithValue("name", databaseName);
    var exists = command.ExecuteScalar() is not null;
    if (exists)
    {
        return;
    }

    command.Parameters.Clear();
    command.CommandText = $"""CREATE DATABASE "{databaseName.Replace("\"", "\"\"")}" """;
    command.ExecuteNonQuery();
}

public partial class Program;

/// <summary>Hangfire logging for the Testing environment: owned by no host, so no host's disposal breaks it.</summary>
internal sealed class NoHangfireLogging : Hangfire.Logging.ILogProvider, Hangfire.Logging.ILog
{
    public Hangfire.Logging.ILog GetLogger(string name) => this;

    public bool Log(Hangfire.Logging.LogLevel logLevel, Func<string>? messageFunc, Exception? exception = null) => false;
}
