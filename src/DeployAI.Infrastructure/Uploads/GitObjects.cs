using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace DeployAI.Infrastructure.Uploads;

/// <summary>The pack type numbers git gives each kind of object.</summary>
public enum GitObjectType
{
    Commit = 1,
    Tree = 2,
    Blob = 3,
}

/// <summary>A file in an uploaded version.</summary>
public sealed record UploadFile(string Path, string Sha, long Size, bool Executable);

/// <summary>
/// Git's object format: just enough to turn an upload into a real commit, so Coolify can clone it and
/// everything in DeployAt that pins, compares or restores a commit works on an upload unchanged.
/// </summary>
public static class GitObjects
{
    private const string Identity = "DeployAt <noreply@deployat.com>";

    public static string Hash(GitObjectType type, byte[] content)
    {
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha1.AppendData(Encoding.ASCII.GetBytes($"{type.ToString().ToLowerInvariant()} {content.Length}\0"));
        sha1.AppendData(content);
        return Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>One whole (never delta-compressed) pack entry: the type-and-size header, then the zlib data.</summary>
    public static byte[] PackEntry(GitObjectType type, byte[] content)
    {
        using var output = new MemoryStream();
        var size = (ulong)content.Length;
        var head = (byte)(((int)type << 4) | (int)(size & 0xF));
        size >>= 4;
        while (size > 0)
        {
            output.WriteByte((byte)(head | 0x80));
            head = (byte)(size & 0x7F);
            size >>= 7;
        }

        output.WriteByte(head);
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(content);
        }

        return output.ToArray();
    }

    /// <summary>The content of an entry <see cref="PackEntry"/> wrote.</summary>
    public static byte[] ReadPackEntry(byte[] entry)
    {
        var start = 0;
        while ((entry[start] & 0x80) != 0)
        {
            start++;
        }

        using var zlib = new ZLibStream(new MemoryStream(entry, start + 1, entry.Length - start - 1), CompressionMode.Decompress);
        using var content = new MemoryStream();
        zlib.CopyTo(content);
        return content.ToArray();
    }

    /// <summary>Builds every tree object for <paramref name="files"/>; returns the root's sha.</summary>
    public static string BuildTrees(IEnumerable<UploadFile> files, Action<string, byte[]> emit)
    {
        var root = new Folder();
        foreach (var file in files)
        {
            var segments = file.Path.Split('/');
            var folder = root;
            foreach (var segment in segments[..^1])
            {
                if (!folder.Folders.TryGetValue(segment, out var next))
                {
                    folder.Folders[segment] = next = new Folder();
                }

                folder = next;
            }

            folder.Files[segments[^1]] = file;
        }

        return Write(root, emit);
    }

    public static byte[] Commit(string treeSha, string? parentSha, string message, DateTimeOffset at)
    {
        var time = $"{at.ToUnixTimeSeconds()} +0000";
        var text = new StringBuilder().Append("tree ").Append(treeSha).Append('\n');
        if (parentSha is not null)
        {
            text.Append("parent ").Append(parentSha).Append('\n');
        }

        text.Append("author ").Append(Identity).Append(' ').Append(time).Append('\n')
            .Append("committer ").Append(Identity).Append(' ').Append(time).Append("\n\n")
            .Append(message.Trim()).Append('\n');
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static string Write(Folder folder, Action<string, byte[]> emit)
    {
        // Git orders entries by raw bytes, a directory as if its name ended in "/". Any other order is a
        // corrupt tree to git fsck and to some clients.
        var entries = folder.Files
            .Select(f => (Key: Encoding.UTF8.GetBytes(f.Key), Name: f.Key, Mode: f.Value.Executable ? "100755" : "100644", f.Value.Sha))
            .Concat(folder.Folders.Select(d => (Key: Encoding.UTF8.GetBytes(d.Key + "/"), Name: d.Key, Mode: "40000", Sha: Write(d.Value, emit))))
            .ToList();
        entries.Sort((a, b) => a.Key.AsSpan().SequenceCompareTo(b.Key));

        using var content = new MemoryStream();
        foreach (var (_, name, mode, sha) in entries)
        {
            content.Write(Encoding.UTF8.GetBytes($"{mode} {name}\0"));
            content.Write(Convert.FromHexString(sha));
        }

        var bytes = content.ToArray();
        var hash = Hash(GitObjectType.Tree, bytes);
        emit(hash, bytes);
        return hash;
    }

    private sealed class Folder
    {
        public Dictionary<string, UploadFile> Files { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Folder> Folders { get; } = new(StringComparer.Ordinal);
    }
}
