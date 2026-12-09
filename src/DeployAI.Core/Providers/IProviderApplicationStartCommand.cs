namespace DeployAI.Core.Providers;

/// <summary>
/// What the provider says an application's start command is right now.
/// </summary>
/// <param name="Read">Whether DeployAt managed to look. False is "could not look", never "none".</param>
/// <param name="StartCommand">The start command the application holds; null or empty when it holds
/// none. Meaningless when <paramref name="Read"/> is false.</param>
/// <param name="Reason">Why the command could not be read; null when it was.</param>
public sealed record ProviderStartCommandRead(bool Read, string? StartCommand, string? Reason);

/// <summary>
/// Reads the start command a provider application currently holds.
/// </summary>
/// <remarks>
/// A capability of its own (plan item 2.22) rather than a wider config sync. Coolify keeps whatever
/// <c>start_command</c> it was last sent, and the sync omits the field when DeployAt has no start to
/// send — so an app DeployAt once wrapped in its migration (2.5), whose start later disappeared, ran the
/// old wrapped command, old start and old migration included, on every deploy after. Knowing what the
/// application holds is what lets DeployAt take back only a command it wrote itself.
/// </remarks>
public interface IProviderApplicationStartCommand
{
    /// <summary>Reads the application's current start command.</summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerProjectId">The provider-side application id.</param>
    Task<ProviderStartCommandRead> GetStartCommandAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken);
}
