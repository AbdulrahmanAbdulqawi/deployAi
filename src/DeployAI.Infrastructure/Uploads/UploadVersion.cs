using System.IO.Compression;
using System.Text.Json;

namespace DeployAI.Infrastructure.Uploads;

/// <summary>Where one git object's pack entry lies: the version whose object file holds it, and the byte range.</summary>
public sealed record UploadObject(string Sha, string Pack, long Offset, long Length);

/// <summary>
/// One version (commit) of an uploaded project: its files, and where every object it needs is stored.
/// A version stores only the objects its parent did not have, and points at the earlier ones for the
/// rest, so DeployAt regenerating one Dockerfile does not store the whole project again.
/// </summary>
/// <param name="Uploaded">
/// Path to blob of exactly what the user uploaded, before DeployAt's own files were kept beside it; null
/// on a version DeployAt wrote itself. The next upload is compared against this.
/// </param>
public sealed record UploadVersion(
    string Commit,
    string? Parent,
    string Tree,
    string Message,
    DateTimeOffset CreatedAt,
    IReadOnlyList<UploadFile> Files,
    IReadOnlyList<UploadObject> Objects,
    IReadOnlyDictionary<string, string>? Uploaded)
{
    public static string Prefix(Guid uploadId) => $"uploads/{uploadId:N}/";

    public static string ObjectsKey(Guid uploadId, string pack) => $"{Prefix(uploadId)}{pack}.objects";

    public static string IndexKey(Guid uploadId, string commit) => $"{Prefix(uploadId)}{commit}.json.gz";

    public UploadFile? Find(string path) => Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.Ordinal));

    public async Task<MemoryStream> SerializeAsync(CancellationToken cancellationToken)
    {
        var output = new MemoryStream();
        await using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            await JsonSerializer.SerializeAsync(gzip, this, cancellationToken: cancellationToken);
        }

        output.Position = 0;
        return output;
    }

    public static async Task<UploadVersion> DeserializeAsync(Stream stream, CancellationToken cancellationToken)
    {
        await using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        return await JsonSerializer.DeserializeAsync<UploadVersion>(gzip, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The upload's index is empty.");
    }
}
