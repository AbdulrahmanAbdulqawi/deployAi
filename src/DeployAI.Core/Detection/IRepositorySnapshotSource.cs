namespace DeployAI.Core.Detection;

/// <summary>What to snapshot, and with which credential.</summary>
/// <param name="AccessToken">The user's token for the repository host.</param>
/// <param name="Owner">Repository owner.</param>
/// <param name="Repo">Repository name.</param>
/// <param name="GitRef">Branch, tag or SHA; resolved to a commit SHA once, at the start (DD-1).</param>
/// <remarks>
/// <see cref="ToString"/> masks <see cref="AccessToken"/>. A record prints every member, so a request
/// logged whole, interpolated into an exception message or shown in a debugger carried the user's
/// GitHub token with it (1.1 review finding). Equality still compares the token.
/// </remarks>
public sealed record RepositorySnapshotRequest(string AccessToken, string Owner, string Repo, string GitRef)
{
    /// <summary>The request with its token masked: <c>AccessToken = ***</c>.</summary>
    public override string ToString() =>
        $"{nameof(RepositorySnapshotRequest)} {{ {nameof(Owner)} = {Owner}, {nameof(Repo)} = {Repo}, "
        + $"{nameof(GitRef)} = {GitRef}, {nameof(AccessToken)} = *** }}";
}

/// <summary>
/// Takes a <see cref="RepositorySnapshot"/> from the repository host. The only component in detection
/// that reads the repository (DD-2).
/// </summary>
public interface IRepositorySnapshotSource
{
    /// <summary>
    /// Resolves <see cref="RepositorySnapshotRequest.GitRef"/> to a commit and reads the tree and
    /// manifests at it. What could not be listed or read is recorded on the snapshot rather than thrown.
    /// </summary>
    Task<RepositorySnapshot> GetAsync(RepositorySnapshotRequest request, CancellationToken ct);
}
