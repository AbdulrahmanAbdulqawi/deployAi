namespace DeployAI.Core.Providers;

/// <summary>What a provider said when asked for one GitHub App source by its id.</summary>
public enum GithubAppSourceLookup
{
    /// <summary>The provider could not be asked, or answered with something unreadable. Says nothing about the app.</summary>
    Unreadable = 0,

    /// <summary>The provider lists an app with that id that has an installation to read repositories through.</summary>
    Listed = 1,

    /// <summary>
    /// The provider lists no such app, or only Coolify's built-in "Public GitHub" entry, which has no
    /// installation and so can never read a private repository.
    /// </summary>
    NotListed = 2
}

/// <summary>A GitHub App a provider builds from.</summary>
/// <param name="Uuid">The provider's own id for the app (Coolify's <c>uuid</c>).</param>
/// <param name="Name">The app's name as the provider lists it.</param>
/// <param name="InstallUrl">
/// Where a GitHub user installs the app on their repositories, derived from the app's name and GitHub
/// host; null when the listing gave nothing to derive it from.
/// </param>
public sealed record GithubAppSource(string Uuid, string? Name, string? InstallUrl);

/// <param name="Detail">An operator-facing sentence. Never carries a URL or a token.</param>
public sealed record GithubAppSourceResult(GithubAppSourceLookup Lookup, GithubAppSource? App, string Detail);

/// <summary>Whether a GitHub App source's installation can read one repository.</summary>
public enum GithubAppRepositoryAccess
{
    /// <summary>Could not look: the provider would not list the app or its repositories.</summary>
    Unknown = 0,

    /// <summary>The installation lists the repository.</summary>
    CanRead = 1,

    /// <summary>The installation was listed in full and the repository is not in it.</summary>
    CannotRead = 2
}

/// <summary>
/// Reads the GitHub App a provider builds a repository through (plan item 6.7): whether it is there,
/// where it is installed from, and whether its installation can read a given repository.
/// </summary>
/// <remarks>
/// A capability of its own because on DeployAt's servers every app builds through one operator-owned
/// GitHub App, and an app that is not installed on the user's repository fails at Coolify's clone, in
/// the build log, long after the wizard could have said "install it first".
/// </remarks>
public interface IGithubAppSourceReader
{
    /// <summary>The app with this provider id, or why it could not be found. Never throws for a provider answer.</summary>
    Task<GithubAppSourceResult> FindGithubAppAsync(
        ProviderCredentials credentials,
        string uuid,
        CancellationToken cancellationToken);

    /// <summary>
    /// Whether the app's installation can read <paramref name="repositoryFullName"/> (owner/name).
    /// "Could not look" is <see cref="GithubAppRepositoryAccess.Unknown"/>, never "cannot read".
    /// </summary>
    Task<GithubAppRepositoryAccess> CanGithubAppReadAsync(
        ProviderCredentials credentials,
        string uuid,
        string repositoryFullName,
        CancellationToken cancellationToken);
}
