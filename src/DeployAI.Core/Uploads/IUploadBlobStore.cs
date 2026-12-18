namespace DeployAI.Core.Uploads;

/// <summary>
/// Where uploaded projects are kept: DeployAt's own bucket, never a user's. Keys are written once and
/// never changed, so a reader needs no locking.
/// </summary>
public interface IUploadBlobStore
{
    /// <summary>False when the operator configured no storage; uploads are then not offered at all.</summary>
    bool IsConfigured { get; }

    Task WriteAsync(string key, Stream content, CancellationToken cancellationToken);

    /// <summary>
    /// Opens <paramref name="length"/> bytes from <paramref name="offset"/>, or the whole object when
    /// <paramref name="length"/> is null. Throws when the object is missing: an index names only objects
    /// that were written, so a missing one is lost data and never "empty".
    /// </summary>
    Task<Stream> OpenAsync(string key, long offset, long? length, CancellationToken cancellationToken);

    Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken);
}
