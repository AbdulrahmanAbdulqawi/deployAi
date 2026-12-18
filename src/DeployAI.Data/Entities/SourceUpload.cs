namespace DeployAI.Data.Entities;

/// <summary>
/// A project uploaded as a zip or a folder instead of connected from GitHub. Its files live in DeployAt's
/// object storage as git commits; this row says who owns it and where its branches point.
/// </summary>
/// <remarks>
/// A <see cref="Project"/> names it through <see cref="Project.GitHubRepoFullName"/> as
/// <c>_uploads/&lt;id&gt;</c>, so everything that reads a repository reads an upload the same way.
/// </remarks>
public class SourceUpload
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }

    /// <summary>What the user called it: the zip's or the folder's name.</summary>
    public string Name { get; set; } = string.Empty;

    public string DefaultBranch { get; set; } = "main";

    /// <summary>Branch name to commit sha, as JSON. <see cref="Revision"/> guards it against two writers.</summary>
    public string BranchesJson { get; set; } = "{}";

    /// <summary>The change sets DeployAt proposed on its own branches, as JSON; GitHub's pull requests, kept here.</summary>
    public string ChangesJson { get; set; } = "[]";

    /// <summary>
    /// The secret in the address Coolify fetches the code from, encrypted. The address is the only
    /// credential: Coolify's public-repository source has nowhere to put another.
    /// </summary>
    public byte[] FetchSecretEncrypted { get; set; } = [];

    /// <summary>Goes up with every write; a write that read an older value is retried.</summary>
    public int Revision { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public User User { get; set; } = null!;
}
