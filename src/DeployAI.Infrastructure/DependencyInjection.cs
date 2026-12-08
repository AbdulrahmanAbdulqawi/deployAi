using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Detection;
using DeployAI.Core.Domains;
using DeployAI.Core.Security;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.Dns;
using DeployAI.Infrastructure.Email;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Vercel;
using DeployAI.Infrastructure.Options;
using DeployAI.Infrastructure.Railway;
using DeployAI.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAI.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<EncryptionOptions>(configuration.GetSection(EncryptionOptions.SectionName));
        services.Configure<GitHubOptions>(configuration.GetSection(GitHubOptions.SectionName));
        services.Configure<VercelOptions>(configuration.GetSection(VercelOptions.SectionName));
        services.Configure<RailwayOptions>(configuration.GetSection(RailwayOptions.SectionName));
        services.Configure<JwtOptions>(configuration.GetSection(JwtOptions.SectionName));
        services.Configure<AppOptions>(configuration.GetSection(AppOptions.SectionName));
        services.Configure<EmailOptions>(configuration.GetSection(EmailOptions.SectionName));

        services.AddSingleton<IEncryptionService, AesEncryptionService>();
        services.AddSingleton<IJwtTokenService, JwtTokenService>();
        services.AddSingleton<DeployAI.Infrastructure.Email.IEmailSender, DeployAI.Infrastructure.Email.SmtpEmailSender>();
        services.AddHttpClient<IGitHubService, GitHubService>();
        // The snapshot's reads (SHA pin, one tree call, batched manifest reads). Kept apart from
        // IGitHubService so the 21 test files that mock that interface are untouched by it.
        services.AddHttpClient<IGitHubTreeReader, GitHubTreeReader>();
        // The snapshot detection reads the repository through (DD-2). Registered as itself and as
        // the interface so plan item 1.7 can re-register IRepositorySnapshotSource with a cache in
        // front while still reaching this class underneath.
        services.AddScoped<RepositorySnapshotService>();
        services.AddScoped<IRepositorySnapshotSource>(sp => sp.GetRequiredService<RepositorySnapshotService>());
        // Pure and stateless: it reads only the snapshot it is handed, so one instance serves everyone.
        services.AddSingleton<IDetectionPipeline, DetectionPipeline>();
        services.AddHttpClient<IVercelOAuthService, VercelOAuthService>();
        services.AddHttpClient<IRailwayOAuthService, RailwayOAuthService>();
        services.AddSingleton<IFrontendBuildDetector, FrontendBuildDetector>();
        services.AddSingleton<IServerBuildDetector, ServerBuildDetector>();
        services.AddSingleton<IDatabaseRequirementDetector, DatabaseRequirementDetector>();
        services.AddSingleton<IEnvVarDetector, EnvVarDetector>();
        // One instance serves both interfaces: resolving a layout and reading through it are the same
        // component, and splitting them would let a caller read against a layout from a different
        // resolver. Registered here rather than in the API so the scanners that live in this
        // assembly can take it — the whole point is that nobody derives the layout independently.
        services.AddScoped<RepositoryLayoutResolver>();
        services.AddScoped<IRepositoryLayoutResolver>(sp => sp.GetRequiredService<RepositoryLayoutResolver>());
        services.AddScoped<IRepositoryReader>(sp => sp.GetRequiredService<RepositoryLayoutResolver>());
        // One answer to "which project is the app in this directory", shared by the signals reader
        // and by config-file lookups. Two copies would drift, and the drift would show up as a
        // deployment missing one file rather than as a disagreement anyone could see.
        services.AddScoped<DotnetProjectLocator>();
        services.AddScoped<IDotnetProjectLocator>(sp => sp.GetRequiredService<DotnetProjectLocator>());
        services.AddScoped<IComposeSignalsReader, ComposeSignalsReader>();
        services.AddScoped<IRepositoryGraphScanner, RepositoryGraphScanner>();

        services.AddScoped<IServerBuildProfileDiscovery, ServerBuildProfileDiscovery>();
        services.AddScoped<IWebsiteBuildProfileDiscovery, WebsiteBuildProfileDiscovery>();
        services.AddScoped<IRepositoryClassifier, RepositoryClassifier>();

        // The two probes a domain is proved with: where the name points, and what certificate the
        // name is served. Both report an invalid or absent answer rather than throwing, so a
        // caller can tell "could not check" from "checked, and it is wrong".
        services.AddSingleton<IDnsResolver, DnsClientResolver>();
        services.AddSingleton<ICertificateInspector, SslStreamCertificateInspector>();

        // Framework adapters: everything framework-specific lives behind IFrameworkAdapter, so
        // adding a stack is one class plus one line here — shapes/planner/generators unchanged.
        services.AddSingleton<IFrameworkAdapter, AngularAdapter>();
        services.AddSingleton<IFrameworkAdapter, ViteAdapter>();
        services.AddSingleton<IFrameworkAdapter, DotnetAdapter>();
        services.AddSingleton<IFrameworkAdapter, NodeExpressAdapter>();
        services.AddSingleton<IFrameworkAdapterFactory, FrameworkAdapterFactory>();

        return services;
    }
}
