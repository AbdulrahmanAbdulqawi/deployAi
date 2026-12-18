namespace DeployAI.Core.Uploads;

/// <summary>
/// The name an uploaded project goes by wherever DeployAt expects <c>owner/repo</c>:
/// <c>_uploads/&lt;id&gt;</c>.
/// </summary>
/// <remarks>
/// GitHub allows only letters, digits and hyphens in an account name, so no real repository can ever be
/// taken for an upload, or an upload for someone's repository.
/// </remarks>
public static class UploadRepositoryName
{
    public const string Owner = "_uploads";

    public static string For(Guid uploadId) => $"{Owner}/{uploadId:N}";

    public static bool IsUpload(string? repositoryFullName) => TryParse(repositoryFullName, out _);

    public static bool IsUploadOwner(string? owner) => string.Equals(owner, Owner, StringComparison.Ordinal);

    public static bool TryParse(string? repositoryFullName, out Guid uploadId)
    {
        uploadId = Guid.Empty;
        var parts = (repositoryFullName ?? string.Empty).Trim().Split('/');
        return parts.Length == 2 && TryParse(parts[0], parts[1], out uploadId);
    }

    public static bool TryParse(string? owner, string? repo, out Guid uploadId)
    {
        uploadId = Guid.Empty;
        return IsUploadOwner(owner) && Guid.TryParseExact(repo, "N", out uploadId);
    }
}
