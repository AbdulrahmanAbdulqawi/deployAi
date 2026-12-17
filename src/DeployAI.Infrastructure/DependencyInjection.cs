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
        services.AddSingleton<IDatabaseRequirementDetector, DatabaseRequirementDetector>();
        services.AddSingleton<IEnvVarDetector, EnvVarDetector>();
        // Reads named files along a layout detection decided. Where the app lives is answered only by
        // the detection pipeline: the classifier, the two build-profile discoveries, the layout
        // resolver and the project locator that each answered it on their own are gone (plan item
        // 1.45), and LayoutAnswerArchitectureTests fails if one comes back.
        services.AddScoped<IRepositoryReader, RepositoryFileReader>();
        services.AddScoped<IRepositoryGraphScanner, RepositoryGraphScanner>();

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
