using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DeployAI.Infrastructure.Uploads;

/// <summary>What a git client asked for.</summary>
public sealed record GitFetchRequest(IReadOnlyList<string> Wants, int Depth, bool HasHaves, bool Done);

/// <summary>
/// The read-only half of git's smart HTTP protocol (version 0, which every client speaks): enough for
/// <c>git ls-remote</c>, <c>git clone</c> and <c>git fetch --depth=1 origin &lt;sha&gt;</c>, which is all
/// Coolify runs. Always answers with a complete pack; a client that already has some of it loses nothing.
/// </summary>
public static class GitUploadPack
{
    public const string AdvertisementContentType = "application/x-git-upload-pack-advertisement";
    public const string ResultContentType = "application/x-git-upload-pack-result";

    /// <summary>The largest side-band packet is 65520 bytes with its length and band.</summary>
    private const int MaxBandPayload = 65515;

    private const int MaxRequestBytes = 1024 * 1024;

    private static readonly byte[] FlushPacket = "0000"u8.ToArray();

    public static byte[] Advertise(string defaultBranch, IReadOnlyDictionary<string, string> branches)
    {
        using var output = new MemoryStream();
        output.Write(Packet("# service=git-upload-pack\n"));
        output.Write(FlushPacket);
        output.Write(Packet(
            $"{branches[defaultBranch]} HEAD\0side-band-64k shallow no-progress allow-tip-sha1-in-want allow-reachable-sha1-in-want "
            + $"symref=HEAD:refs/heads/{defaultBranch} object-format=sha1 agent=deployat\n"));
        foreach (var (name, sha) in branches.OrderBy(b => b.Key, StringComparer.Ordinal))
        {
            output.Write(Packet($"{sha} refs/heads/{name}\n"));
        }

        output.Write(FlushPacket);
        return output.ToArray();
    }

    /// <summary>Reads a fetch request; throws <see cref="InvalidDataException"/> for one that is not git's.</summary>
    public static async Task<GitFetchRequest> ReadRequestAsync(Stream body, CancellationToken cancellationToken)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            bytes.Write(buffer, 0, read);
            if (bytes.Length > MaxRequestBytes)
            {
                throw new InvalidDataException("The fetch request is too large.");
            }
        }

        var wants = new List<string>();
        var (depth, haves, done) = (0, false, false);
        foreach (var line in Lines(bytes.ToArray()))
        {
            var parts = line.Split(' ', '\0');
            switch (parts[0])
            {
                case "want" when parts.Length > 1:
                    wants.Add(parts[1]);
                    break;
                case "deepen" when parts.Length > 1 && int.TryParse(parts[1], CultureInfo.InvariantCulture, out var asked):
                    depth = asked;
                    break;
                case "have":
                    haves = true;
                    break;
                case "done":
                    done = true;
                    break;
            }
        }

        return wants.Count > 0
            ? new GitFetchRequest(wants, depth, haves, done)
            : throw new InvalidDataException("The fetch request names no commit.");
    }

    /// <summary>
    /// Writes the answer: which commits were cut off by the depth, then the pack of every object in
    /// <paramref name="objects"/>.
    /// </summary>
    /// <param name="copyRange">Copies a byte range (offset, length) of a version's object file to a stream.</param>
    public static async Task WriteResponseAsync(
        Stream output,
        GitFetchRequest request,
        IReadOnlyList<string> shallow,
        IReadOnlyList<UploadObject> objects,
        Func<string, long, long, Stream, CancellationToken, Task> copyRange,
        CancellationToken cancellationToken)
    {
        if (request.Depth > 0)
        {
            foreach (var sha in shallow)
            {
                await output.WriteAsync(Packet($"shallow {sha}"), cancellationToken);
            }

            await output.WriteAsync(FlushPacket, cancellationToken);
        }

        // A shallow client first asks only which commits are cut off, and reads nothing after that list.
        if (!request.Done && !request.HasHaves)
        {
            return;
        }

        await output.WriteAsync(Packet("NAK\n"), cancellationToken);
        if (!request.Done)
        {
            return;
        }

        await using var pack = new SideBandPackStream(output);
        var header = new byte[12];
        "PACK"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), (uint)objects.Count);
        await pack.WriteAsync(header, cancellationToken);

        // Neighbouring objects are read in one request: a project's thousands of files are mostly one run.
        foreach (var file in objects.GroupBy(o => o.Pack))
        {
            long start = -1, end = -1;
            foreach (var item in file.OrderBy(o => o.Offset))
            {
                if (item.Offset != end)
                {
                    if (start >= 0)
                    {
                        await copyRange(file.Key, start, end - start, pack, cancellationToken);
                    }

                    start = item.Offset;
                }

                end = item.Offset + item.Length;
            }

            await copyRange(file.Key, start, end - start, pack, cancellationToken);
        }

        await pack.FinishAsync(cancellationToken);
        await output.WriteAsync(FlushPacket, cancellationToken);
    }

    private static byte[] Packet(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        return [.. Encoding.ASCII.GetBytes((payload.Length + 4).ToString("x4", CultureInfo.InvariantCulture)), .. payload];
    }

    private static IEnumerable<string> Lines(byte[] bytes)
    {
        for (var at = 0; at + 4 <= bytes.Length;)
        {
            if (!int.TryParse(Encoding.ASCII.GetString(bytes, at, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var length)
                || length is > 0 and < 4
                || at + length > bytes.Length)
            {
                throw new InvalidDataException("The fetch request is not in git's format.");
            }

            if (length > 4)
            {
                yield return Encoding.UTF8.GetString(bytes, at + 4, length - 4).TrimEnd('\n');
            }

            at += Math.Max(length, 4);
        }
    }

    /// <summary>Wraps the pack in side-band packets and ends it with the checksum git verifies.</summary>
    private sealed class SideBandPackStream(Stream output) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        private readonly byte[] _buffer = new byte[MaxBandPayload];
        private int _used;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            _hash.AppendData(data.Span);
            await SendAsync(data, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public async Task FinishAsync(CancellationToken cancellationToken)
        {
            await SendAsync(_hash.GetHashAndReset(), cancellationToken);
            await EmitAsync(cancellationToken);
        }

        private async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            while (data.Length > 0)
            {
                var take = Math.Min(data.Length, _buffer.Length - _used);
                data[..take].CopyTo(_buffer.AsMemory(_used));
                _used += take;
                data = data[take..];
                if (_used == _buffer.Length)
                {
                    await EmitAsync(cancellationToken);
                }
            }
        }

        private async Task EmitAsync(CancellationToken cancellationToken)
        {
            if (_used == 0)
            {
                return;
            }

            // Band 1 carries pack data.
            await output.WriteAsync(Encoding.ASCII.GetBytes((_used + 5).ToString("x4", CultureInfo.InvariantCulture) + "\u0001"), cancellationToken);
            await output.WriteAsync(_buffer.AsMemory(0, _used), cancellationToken);
            _used = 0;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Write asynchronously.");

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
