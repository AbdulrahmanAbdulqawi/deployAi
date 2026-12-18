using DeployAI.Core.Uploads;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Uploads;
using DeployAI.Providers.HetznerStorage;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Uploads;

/// <summary>Deletes uploads that no app uses any more; daily.</summary>
public sealed class UploadCleanupJob(UploadRepository uploads, ILogger<UploadCleanupJob> logger)
{
    /// <summary>Long enough that someone who left the wizard over a weekend still finds their upload.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromDays(7);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var deleted = await uploads.DeleteUnusedAsync(Grace, cancellationToken);
        if (deleted > 0)
        {
            logger.LogInformation("Deleted {Count} uploaded project(s) no app uses.", deleted);
        }
    }
}

public static class UploadServices
{
    /// <summary>
    /// Project uploads, kept in DeployAt's own bucket (<c>Uploads__*</c>). Call after
    /// <c>AddInfrastructure</c>: it replaces the GitHub readers with ones that also know an upload.
    /// </summary>
    public static IServiceCollection AddProjectUploads(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var isLocal = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        services.AddOptions<UploadStorageOptions>().Bind(configuration.GetSection(UploadStorageOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<UploadStorageOptions>>(new UploadStorageOptionsValidator(isLocal));
        services.AddSingleton<IUploadBlobStore>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<UploadStorageOptions>>();
            return !options.Value.UsesBucket && !string.IsNullOrWhiteSpace(options.Value.LocalPath)
                ? new FileUploadBlobStore(options.Value.LocalPath)
                : new S3UploadBlobStore(options);
        });
        services.AddSingleton<UploadRepository>();
        services.AddScoped<UploadCleanupJob>();

        services.AddHttpClient<GitHubService>();
        services.Replace(ServiceDescriptor.Transient<IGitHubService, UploadAwareGitHubService>());
        services.AddHttpClient<GitHubTreeReader>();
        services.Replace(ServiceDescriptor.Transient<IGitHubTreeReader, UploadAwareTreeReader>());
        return services;
    }
}
