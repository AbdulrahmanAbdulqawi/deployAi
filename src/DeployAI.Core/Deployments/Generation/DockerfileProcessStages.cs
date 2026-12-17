using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeployAI.Core.Deployments.Generation;

/// <summary>
/// Per-process build stages appended to a Dockerfile, so each worker process of an app can run as its
/// own application built from its own stage of the app's image (plan 3.31, owner decision 2026-12-10,
/// item (b)). A pure text transform: no I/O, no repository, no provider.
/// </summary>
/// <remarks>
/// <para>
/// The app's final stage is given a name (<see cref="AppStageName"/> when it had none) and one stage
/// per worker is appended after it, each <c>FROM</c> the app stage with only what runs changed. The
/// section ends with an unnamed default stage <c>FROM</c> the app stage, so a build with no target --
/// the web application, and every build made before workers existed -- keeps producing the same
/// image, port and health check (<see cref="GeneratedDockerfile.ResolveExposedPort"/> and
/// <see cref="GeneratedDockerfile.DeclaredHealthcheck"/> follow the inheritance to the same answers).
/// </para>
/// <para>
/// Cron jobs get no stage. Coolify runs a scheduled task inside the owning application's container
/// (plan 3.14 and 3.18), so the job already has the app's image. This deviates from the owner's
/// "worker/cron" wording on purpose: a cron stage would be a second image nothing ever runs.
/// </para>
/// <para>
/// Removing every worker drops the section but leaves the final stage's <c>AS deployat-app</c> name
/// in place. That is harmless -- a named final stage builds the same image -- and undoing it would
/// need DeployAt to remember that it, not the author, chose the name.
/// </para>
/// </remarks>
public static class DockerfileProcessStages
{
    /// <summary>One worker process: the service it runs as, and the shell command it runs.</summary>
    public sealed record ProcessStage(string ServiceName, string Command);

    /// <summary>The name given to the app's final stage when it has none.</summary>
    public const string AppStageName = "deployat-app";

    /// <summary>The first line of the section DeployAt owns. Never reword it: the old wording would
    /// stop being recognised and every file would gain a second section.</summary>
    public const string SectionBegin = "# DeployAt worker stages: begin";

    /// <summary>The last line of the section DeployAt owns.</summary>
    public const string SectionEnd = "# DeployAt worker stages: end";

    private const string StagePrefix = "deployat-worker";

    // The name travels as Coolify's build target and into names later items derive from it; 63, a
    // DNS label's length, keeps it short enough for any of them.
    private const int MaxStageNameLength = 63;

    private static readonly Regex FromInstruction = new(
        GeneratedDockerfile.FromInstructionPattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions CmdJson = new()
    {
        // Relaxed so a command reads as written; quotes, backslashes and control characters are still
        // escaped, which is all that keeps the exec form valid JSON. Invalid JSON is not an error to
        // Docker -- it silently runs the line as shell form instead.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// The stage name for one worker service: <c>deployat-worker-&lt;slug&gt;</c>, at most 63
    /// characters, and <c>deployat-worker</c> when nothing of the name survives.
    /// </summary>
    /// <remarks>
    /// Deterministic, because the provider (plan 3.32) and the orchestrator (3.35) derive it
    /// independently. The slug is the name lowercased, with every character outside
    /// <c>[a-z0-9_.-]</c> turned into <c>-</c>, runs of <c>-</c> collapsed and <c>-</c> trimmed from
    /// both ends. Two services whose slugs collide are told apart only inside <see cref="Apply"/>: in
    /// ordinal order of service name, the first keeps this name and the next get <c>-2</c>,
    /// <c>-3</c>, ... -- so this function stays a pure function of one name, and a caller that needs
    /// the name of a colliding service has to ask the file (<see cref="StageNames"/>).
    /// </remarks>
    public static string StageName(string serviceName)
    {
        var slug = new StringBuilder();
        foreach (var c in (serviceName ?? string.Empty).ToLowerInvariant())
        {
            var kept = c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-' ? c : '-';
            if (kept == '-' && slug.Length > 0 && slug[^1] == '-')
            {
                continue;
            }

            slug.Append(kept);
        }

        var trimmed = slug.ToString().Trim('-');
        if (trimmed.Length == 0)
        {
            return StagePrefix;
        }

        return Cut(StagePrefix + "-" + trimmed, MaxStageNameLength);
    }

    /// <summary>
    /// The Dockerfile with DeployAt's worker section rewritten for <paramref name="stages"/>.
    /// </summary>
    /// <remarks>
    /// With no stages only a previous section is removed; a file that had none comes back
    /// byte-identical, so an app with no workers never gets a commit. Applying the same stages twice
    /// gives the same text. Line endings follow the input, and the first line (the
    /// <see cref="GeneratedDockerfile.Marker"/>) stays first. A file with no <c>FROM</c> gets no
    /// section; <see cref="HasStage"/> is how a caller finds out its stage is not there.
    /// A stage name the user already owns (<see cref="OwnerOf"/>, plan item 4.11) is left out, and
    /// their stage left as it is: Docker refuses two stages of one name. Collision suffixes are given
    /// before that, over every stage, so leaving one out never renames another. When every stage is
    /// the user's, no section is written and an old one is removed.
    /// </remarks>
    public static string Apply(string dockerfile, IReadOnlyList<ProcessStage> stages)
    {
        ArgumentNullException.ThrowIfNull(dockerfile);
        ArgumentNullException.ThrowIfNull(stages);

        // Names first, over every stage, then the user's dropped: a user-owned name must not shift the
        // -2/-3 suffixes of the others, which the orchestrator derives without reading the file
        // (StageNameAmong) and would otherwise build the wrong stage by.
        var written = Named(stages)
            .Where(named => OwnerOf(dockerfile, named.Name) != StageOwner.User)
            .ToList();

        var crlf = dockerfile.Contains("\r\n", StringComparison.Ordinal);
        var lines = dockerfile.Replace("\r\n", "\n").Split('\n').ToList();
        var removed = RemoveSection(lines);
        if (written.Count == 0)
        {
            return removed ? Join(lines, crlf) : dockerfile;
        }

        if (FinalFrom(lines) is not { } final)
        {
            return removed ? Join(lines, crlf) : dockerfile;
        }

        var appStage = final.Name;
        if (appStage is null)
        {
            lines[final.LastLine] = lines[final.LastLine].TrimEnd() + " AS " + AppStageName;
            appStage = AppStageName;
        }

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        if (lines.Count > 0)
        {
            lines[^1] = lines[^1].TrimEnd();
        }

        lines.Add(string.Empty);
        lines.AddRange(Section(appStage, written));
        lines.Add(string.Empty);
        return Join(lines, crlf);
    }

    /// <summary>True when the file has a <c>FROM ... AS <paramref name="stageName"/></c>, compared
    /// case-insensitively as Docker does; false for a null file or a name only in a comment.</summary>
    public static bool HasStage(string? dockerfile, string stageName) =>
        StageNames(dockerfile).Any(name => string.Equals(name, stageName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Who wrote the stage of a name: <see cref="OwnerOf"/>'s answer.</summary>
    public enum StageOwner
    {
        /// <summary>The file has no stage of that name (or there is no file).</summary>
        None,
        /// <summary>Every stage of that name is inside DeployAt's section.</summary>
        DeployAt,
        /// <summary>A stage of that name is outside DeployAt's section: the user wrote it.</summary>
        User
    }

    /// <summary>
    /// Whose stage <paramref name="stageName"/> is: DeployAt's when its <c>FROM</c> sits between
    /// <see cref="SectionBegin"/> and <see cref="SectionEnd"/> (a begin with no end runs to the end of
    /// the file, as <see cref="Apply"/> removes it), the user's otherwise. Names compare
    /// case-insensitively, as <see cref="HasStage"/> does. A name both inside and outside the section
    /// is the user's: theirs is the one DeployAt must not build over or shadow.
    /// </summary>
    /// <remarks>
    /// Plan item 4.11 (owner decision D-D). <see cref="HasStage"/> alone called a hand-written
    /// <c>deployat-worker-x</c> present, so the worker was built from a stage that may run something
    /// other than its command, and <see cref="Apply"/> could write a second stage of the same name,
    /// which Docker refuses.
    /// </remarks>
    public static StageOwner OwnerOf(string? dockerfile, string stageName)
    {
        if (dockerfile is null)
        {
            return StageOwner.None;
        }

        var owner = StageOwner.None;
        foreach (var (name, inSection) in NamedFroms(dockerfile))
        {
            if (!string.Equals(name, stageName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!inSection)
            {
                return StageOwner.User;
            }

            owner = StageOwner.DeployAt;
        }

        return owner;
    }

    /// <summary>The stage names <see cref="Apply"/> would write for <paramref name="stages"/> that the
    /// user already owns in <paramref name="dockerfile"/>, in the order Apply names them. Apply leaves
    /// these out, so the workers they belong to have no stage of DeployAt's.</summary>
    public static IReadOnlyList<string> UserOwnedWorkerStageNames(string? dockerfile, IReadOnlyList<ProcessStage> stages)
    {
        ArgumentNullException.ThrowIfNull(stages);
        return Named(stages)
            .Where(named => OwnerOf(dockerfile, named.Name) == StageOwner.User)
            .Select(named => named.Name)
            .ToList();
    }

    /// <summary>Every named stage in the file, in order, for messages.</summary>
    public static IReadOnlyList<string> StageNames(string? dockerfile)
    {
        if (dockerfile is null)
        {
            return [];
        }

        return GeneratedDockerfile.Instructions(dockerfile)
            .Select(instruction => FromInstruction.Match(instruction))
            .Where(match => match.Success && match.Groups["name"].Success)
            .Select(match => match.Groups["name"].Value)
            .ToList();
    }

    private static IEnumerable<string> Section(string appStage, IReadOnlyList<(ProcessStage Stage, string Name)> written)
    {
        yield return SectionBegin;
        yield return "# Written by DeployAt: one stage per worker process, each deployed as its own application";
        yield return "# built with that stage as its target. Each reuses the app's image and changes only what runs.";

        foreach (var (stage, name) in written)
        {
            var command = JsonSerializer.Serialize(new[] { "/bin/sh", "-c", stage.Command ?? string.Empty }, CmdJson);
            yield return string.Empty;
            yield return "# Worker: " + OneLine(stage.ServiceName);
            yield return $"FROM {appStage} AS {name}";
            // A worker listens on nothing, so a health check inherited from the app would probe a port
            // nobody serves and mark it unhealthy forever.
            yield return "HEALTHCHECK NONE";
            yield return "ENTRYPOINT []";
            yield return "CMD " + command;
        }

        yield return string.Empty;
        yield return "# The default stage: a build without a target (the web app) gets exactly the image it got";
        yield return "# before these stages existed.";
        yield return "FROM " + appStage;
        yield return SectionEnd;
    }

    /// <summary>
    /// The stage <see cref="Apply"/> writes for <paramref name="serviceName"/> among
    /// <paramref name="stages"/>: <see cref="StageName"/>, or that with <c>-2</c>, <c>-3</c>, ... when
    /// its slug collides with a service ordered before it. A service not in the list gets
    /// <see cref="StageName"/>.
    /// </summary>
    /// <remarks>
    /// Plan item 3.35's review: the orchestrator derived the bare name, so of two workers whose slugs
    /// collide the second was built from the first one's stage and ran the wrong command.
    /// </remarks>
    public static string StageNameAmong(IReadOnlyList<ProcessStage> stages, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(stages);
        foreach (var (stage, name) in Named(stages))
        {
            if (string.Equals(stage.ServiceName, serviceName, StringComparison.Ordinal))
            {
                return name;
            }
        }

        return StageName(serviceName);
    }

    /// <summary>Each stage with the name <see cref="Apply"/> gives it, in the order it writes them.</summary>
    private static IEnumerable<(ProcessStage Stage, string Name)> Named(IReadOnlyList<ProcessStage> stages)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in stages.OrderBy(s => s.ServiceName, StringComparer.Ordinal))
        {
            yield return (stage, UniqueName(StageName(stage.ServiceName), used));
        }
    }

    private static string UniqueName(string name, HashSet<string> used)
    {
        var candidate = name;
        for (var n = 2; !used.Add(candidate); n++)
        {
            var suffix = "-" + n;
            candidate = Cut(name, MaxStageNameLength - suffix.Length) + suffix;
        }

        return candidate;
    }

    private static string Cut(string name, int max) =>
        name.Length <= max ? name : name[..max].TrimEnd('-');

    private static string OneLine(string? text) =>
        new((text ?? string.Empty).Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    /// <summary>Removes DeployAt's section and the blank lines before it; false when there was none.
    /// A begin line with no end line is taken to run to the end of the file: the section is always
    /// appended last, so nothing after it is anyone else's.</summary>
    private static bool RemoveSection(List<string> lines)
    {
        var begin = lines.FindIndex(l => l.TrimEnd() == SectionBegin);
        if (begin < 0)
        {
            return false;
        }

        var end = lines.FindIndex(begin + 1, l => l.TrimEnd() == SectionEnd);
        var after = end < 0 ? [] : lines.Skip(end + 1).ToList();
        lines.RemoveRange(begin, lines.Count - begin);
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        lines.AddRange(after.Count == 0 ? [string.Empty] : after);
        return true;
    }

    /// <summary>Each named <c>FROM</c> in the file and whether it starts inside DeployAt's section,
    /// with the section bounded as <see cref="RemoveSection"/> bounds it and instructions joined as
    /// <see cref="FinalFrom"/> joins them.</summary>
    private static IEnumerable<(string Name, bool InSection)> NamedFroms(string dockerfile)
    {
        var lines = dockerfile.Replace("\r\n", "\n").Split('\n').ToList();
        var begin = lines.FindIndex(l => l.TrimEnd() == SectionBegin);
        var end = begin < 0 ? -1 : lines.FindIndex(begin + 1, l => l.TrimEnd() == SectionEnd);
        bool Inside(int line) => begin >= 0 && line > begin && (end < 0 || line < end);

        var pending = new StringBuilder();
        var start = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].TrimStart('\uFEFF').Trim();
            if (line.StartsWith('#') || (line.Length == 0 && pending.Length > 0))
            {
                continue;
            }

            if (pending.Length == 0)
            {
                start = i;
            }

            if (line.EndsWith('\\'))
            {
                pending.Append(line[..^1]).Append(' ');
                continue;
            }

            pending.Append(line);
            var match = FromInstruction.Match(pending.ToString().Trim());
            pending.Clear();
            if (match.Success && match.Groups["name"].Success)
            {
                yield return (match.Groups["name"].Value, Inside(start));
            }
        }
    }

    private sealed record FromLine(int LastLine, string? Name);

    /// <summary>The final <c>FROM</c> instruction: the physical line it ends on (a backslash
    /// continuation spans several) and its stage name, if any. Comments are skipped as Docker skips
    /// them, including inside a continuation.</summary>
    private static FromLine? FinalFrom(List<string> lines)
    {
        FromLine? last = null;
        var pending = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].TrimStart('﻿').Trim();
            if (line.StartsWith('#') || (line.Length == 0 && pending.Length > 0))
            {
                continue;
            }

            if (line.EndsWith('\\'))
            {
                pending.Append(line[..^1]).Append(' ');
                continue;
            }

            pending.Append(line);
            var match = FromInstruction.Match(pending.ToString().Trim());
            pending.Clear();
            if (match.Success)
            {
                last = new FromLine(i, match.Groups["name"].Success ? match.Groups["name"].Value : null);
            }
        }

        return last;
    }

    private static string Join(List<string> lines, bool crlf) => string.Join(crlf ? "\r\n" : "\n", lines);
}
