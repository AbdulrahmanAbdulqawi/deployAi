using Microsoft.Extensions.Options;

namespace DeployAI.Infrastructure.Uploads;

/// <summary>
/// DeployAt's own bucket for uploaded projects (<c>Uploads__Endpoint</c>, <c>Uploads__Region</c>,
/// <c>Uploads__AccessKey</c>, <c>Uploads__SecretKey</c>, <c>Uploads__Bucket</c>). All or none: none means
/// uploading is not offered, some fails startup naming the missing ones.
/// </summary>
public sealed class UploadStorageOptions
{
    public const string SectionName = "Uploads";

    public string? Endpoint { get; set; }
    public string? Region { get; set; }
    public string? AccessKey { get; set; }
    public string? SecretKey { get; set; }
    public string? Bucket { get; set; }

    /// <summary>
    /// A folder to keep uploads in instead of a bucket, for running DeployAt on a developer's machine.
    /// Refused outside Development and tests: a container's disk is lost on every deploy of DeployAt.
    /// </summary>
    public string? LocalPath { get; set; }

    public bool UsesBucket => Keys().All(k => !string.IsNullOrWhiteSpace(k.Value));

    public IReadOnlyList<string> MissingKeys() =>
        Keys().Any(k => !string.IsNullOrWhiteSpace(k.Value))
            ? Keys().Where(k => string.IsNullOrWhiteSpace(k.Value)).Select(k => $"{SectionName}__{k.Name}").ToList()
            : [];

    private (string Name, string? Value)[] Keys() =>
    [
        (nameof(Endpoint), Endpoint), (nameof(Region), Region), (nameof(AccessKey), AccessKey),
        (nameof(SecretKey), SecretKey), (nameof(Bucket), Bucket),
    ];
}

public sealed class UploadStorageOptionsValidator(bool allowLocalPath) : IValidateOptions<UploadStorageOptions>
{
    public ValidateOptionsResult Validate(string? name, UploadStorageOptions options)
    {
        var missing = options.MissingKeys();
        if (missing.Count > 0)
        {
            return ValidateOptionsResult.Fail($"Upload storage is partly configured; also set {string.Join(", ", missing)}.");
        }

        return !allowLocalPath && !string.IsNullOrWhiteSpace(options.LocalPath)
            ? ValidateOptionsResult.Fail(
                $"{UploadStorageOptions.SectionName}__LocalPath is for development only: files on this machine's disk are lost when DeployAt is redeployed.")
            : ValidateOptionsResult.Success;
    }
}
