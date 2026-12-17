using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeployAI.Core.Detection;

/// <summary>
/// The JSON form of snapshots and detection results, as the snapshot store persists them.
/// </summary>
/// <remarks>
/// Enums are written as their names, never as numbers, so a stored result stays readable when an
/// enum gains a member in the middle. Deserialising malformed or incomplete JSON returns <c>null</c>
/// rather than throwing: the store treats an unreadable row as a cache miss and re-detects, which is
/// always safe because a commit's contents never change.
/// </remarks>
public static class DetectionJson
{
    /// <summary>camelCase properties, enums as strings, no indentation.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Serialises a snapshot.</summary>
    public static string SerializeSnapshot(RepositorySnapshot snapshot) => JsonSerializer.Serialize(snapshot, Options);

    /// <summary>Reads a snapshot back, or <c>null</c> when the JSON is not a whole snapshot.</summary>
    public static RepositorySnapshot? DeserializeSnapshot(string? json)
    {
        var snapshot = TryDeserialize<RepositorySnapshot>(json);
        return snapshot is not null && IsWhole(snapshot) ? snapshot : null;
    }

    /// <summary>Serialises a detection result.</summary>
    public static string SerializeResult(DetectionResult result) => JsonSerializer.Serialize(result, Options);

    /// <summary>Reads a detection result back, or <c>null</c> when the JSON is not a whole result.</summary>
    public static DetectionResult? DeserializeResult(string? json)
    {
        var result = TryDeserialize<DetectionResult>(json);
        return result is not null && IsWhole(result) ? result : null;
    }

    private static T? TryDeserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    // System.Text.Json on net8 fills a missing or null reference with null whatever the nullable
    // annotation says, so "{}" would come back as a snapshot with no tree. A half-read row is a cache
    // miss, not a repository with nothing in it.
    private static bool IsWhole(RepositorySnapshot s) =>
        !string.IsNullOrEmpty(s.Owner)
        && !string.IsNullOrEmpty(s.Repo)
        && !string.IsNullOrEmpty(s.CommitSha)
        && s.Tree is not null
        && s.Files is not null && s.Files.Values.All(f => f is not null && f.Path is not null && f.Text is not null)
        && s.Unreadable is not null && s.Unreadable.All(u => u is not null && u.Path is not null);

    private static bool IsWhole(DetectionResult r) =>
        !string.IsNullOrEmpty(r.CommitSha)
        && r.Workspaces is not null && r.Workspaces.All(w => w is not null && w.Path is not null && IsWhole(w.Manager) && w.MemberGlobs is not null && w.Orchestrators is not null)
        && r.Units is not null && r.Units.All(u => u is not null && u.AppRoot is not null && u.ManifestPath is not null && u.DependsOn is not null)
        && r.Deployables is not null && r.Deployables.All(IsWhole)
        && r.Ambiguities is not null && r.Ambiguities.All(a => a is not null && a.Candidates is not null && IsWhole(a.Alternatives))
        && r.OverridesApplied is not null && r.OverridesApplied.All(o => o is not null)
        && r.InconclusiveReasons is not null
        && (r.Processes is null || r.Processes.All(p => p is not null && p.UnitPath is not null && p.Name is not null
                                                        && p.Command is not null && p.Evidence is not null && p.Evidence.All(e => e is not null)
                                                        && (p.Schedule is null || IsWhole(p.Schedule))))
        && (r.Datastores is null || r.Datastores.All(d => d is not null && d.Name is not null && d.Engine is not null
                                                          && d.SourcePath is not null && d.Evidence is not null && d.Evidence.All(e => e is not null)))
        && (r.Volumes is null || r.Volumes.All(v => v is not null && v.ServiceName is not null && v.Name is not null && v.MountPath is not null
                                                    && v.SourcePath is not null && v.Evidence is not null && v.Evidence.All(e => e is not null)));

    // A question's alternatives are what applying its answer writes; one with a hole in it would apply a
    // value with no evidence behind it, so the row is a cache miss instead. Absent (a version-4 row) is fine.
    private static bool IsWhole(IReadOnlyDictionary<string, IReadOnlyList<CandidateValue>>? alternatives) =>
        alternatives is null
        || alternatives.Values.All(values => values is not null && values.All(v =>
            v is not null && v.UnitPath is not null && v.Field is not null && v.Value is not null
            && v.Evidence is not null && v.Evidence.Path is not null && v.Evidence.Fact is not null));

    private static bool IsWhole(DeployableUnit d) =>
        d is not null
        && d.AppRoot is not null
        && IsWhole(d.Framework)
        && IsWhole(d.RuntimeVersion)
        && d.Build is not null
        && IsWhole(d.Build.Builder) && IsWhole(d.Build.BuildContext) && IsWhole(d.Build.WorkingDirectory)
        && IsWhole(d.Build.InstallCommand) && IsWhole(d.Build.BuildCommand) && IsWhole(d.Build.OutputDirectory)
        && IsWhole(d.Build.DockerfilePath)
        && d.Run is not null
        && IsWhole(d.Run.StartCommand) && IsWhole(d.Run.Port) && IsWhole(d.Run.HealthPath)
        && (d.Run.ReleaseCommand is null || IsWhole(d.Run.ReleaseCommand));

    private static bool IsWhole<T>(DetectedValue<T>? v) =>
        v is not null && v.Evidence is not null && v.Evidence.All(e => e is not null);
}
