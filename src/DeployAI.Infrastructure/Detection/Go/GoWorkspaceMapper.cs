using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Go;

/// <summary>
/// Go workspaces (plan item 1.40; research §4, the Go row): a <c>go.work</c> whose <c>use</c> directives
/// name module directories is a <see cref="WorkspaceRoot"/>, and every <c>go.mod</c> it uses is a unit of
/// it. A <c>replace</c> in a module's <c>go.mod</c> that points at a local directory is an edge.
/// </summary>
/// <remarks>
/// <para>
/// <c>use</c> paths are explicit — Go has no globs here — so a path with no <c>go.mod</c> behind it is a
/// mistake in the repository or a module the listing could not see, and a reason names it rather than
/// letting the workspace quietly lose a member.
/// </para>
/// <para>
/// Without this mapper each module fell to <see cref="ManifestFallback"/> as a workspace of its own
/// directory, so a module's build context stopped at its own folder and the sibling modules
/// <c>go.work</c> resolves its imports to were outside it. A standalone <c>go.mod</c> is still the
/// fallback's: it is a workspace of one either way.
/// </para>
/// </remarks>
internal sealed class GoWorkspaceMapper : IWorkspaceMapper
{
    private const string GoWork = "go.work";
    private const string GoWorkSum = "go.work.sum";
    private const string GoModFileName = "go.mod";

    /// <inheritdoc />
    public WorkspaceMapperOutput Map(RepositorySnapshot snapshot, ISet<string> claimedManifests)
    {
        var known = SnapshotManifests.KnownFiles(snapshot);
        var modDirs = new HashSet<string>(
            known.Where(f => RepositoryPath.FileName(f) == GoModFileName).Select(f => RepositoryPath.Parent(f)!),
            StringComparer.Ordinal);

        var workspaces = new List<WorkspaceRoot>();
        var units = new List<Unit>();
        var reasons = new List<string>();

        foreach (var manifest in known
                     .Where(f => RepositoryPath.FileName(f) == GoWork && !claimedManifests.Contains(f))
                     .OrderBy(f => f.Count(c => c == '/'))
                     .ThenBy(f => f, StringComparer.Ordinal))
        {
            var root = RepositoryPath.Parent(manifest)!;
            if (!snapshot.TryReadText(manifest, out var text))
            {
                reasons.Add($"'{manifest}' could not be read, so which Go modules it uses is unknown. "
                            + "The Go modules below it are mapped as separate units.");
                continue;
            }

            var uses = GoWorkFile.Uses(text);
            if (uses.Count == 0)
                continue;

            var members = new List<string>();
            foreach (var use in uses)
            {
                var directory = SnapshotManifests.ResolveLocalDirectory(root, use);
                var goMod = directory is null ? null : RepositoryPath.Combine(directory, GoModFileName);
                if (goMod is null)
                {
                    reasons.Add($"'{manifest}' uses '{use}', which is not a directory in this repository, so that module was not mapped.");
                    continue;
                }

                if (!modDirs.Contains(directory!))
                {
                    reasons.Add(SnapshotManifests.CouldNotLook(snapshot, goMod)
                        ? $"'{manifest}' uses '{use}', but the listing could not see '{goMod}', so that module may be missing."
                        : $"'{manifest}' uses '{use}', but there is no '{goMod}' in the repository, so the workspace is missing that module and will not build as it is.");
                    continue;
                }

                if (!claimedManifests.Contains(goMod) && !members.Contains(directory!))
                    members.Add(directory!);
            }

            var sum = RepositoryPath.Combine(root, GoWorkSum)!;
            workspaces.Add(new WorkspaceRoot(
                root,
                Ecosystem.Go,
                DetectedValue<string>.Detected(PackageManagerNames.Go, 1.0,
                    new Evidence(manifest, $"go.work uses {string.Join(", ", uses)}", SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig)),
                manifest,
                SnapshotManifests.FileExists(snapshot, sum) ? sum : null,
                uses.ToList(),
                []));

            foreach (var member in members)
            {
                var goMod = RepositoryPath.Combine(member, GoModFileName)!;
                units.Add(NewUnit(snapshot, goMod, root, modDirs, reasons));
                claimedManifests.Add(goMod);
            }

            claimedManifests.Add(manifest);
        }

        return new WorkspaceMapperOutput(workspaces, units, [], reasons);
    }

    private static Unit NewUnit(RepositorySnapshot snapshot, string goMod, string workspaceRoot, HashSet<string> modDirs, List<string> reasons)
    {
        var appRoot = RepositoryPath.Parent(goMod)!;
        GoModFile? parsed = null;
        if (snapshot.TryReadText(goMod, out var text))
            parsed = GoModFile.Parse(text);
        else
            reasons.Add(SnapshotManifests.UnreadReason(snapshot, goMod)!);

        var dependsOn = (parsed?.LocalReplacements ?? [])
            .Select(r => SnapshotManifests.ResolveLocalDirectory(appRoot, r))
            .Where(d => d is not null && d != appRoot && modDirs.Contains(d))
            .Select(d => d!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();

        return new Unit(
            appRoot,
            parsed?.Module,
            Ecosystem.Go,
            goMod,
            workspaceRoot,
            UnitKind.Unknown,
            dependsOn,
            SnapshotManifests.IsInExampleDirectory(appRoot),
            parsed is not null);
    }
}

/// <summary>The <c>use</c> directives of a <c>go.work</c>.</summary>
internal static class GoWorkFile
{
    /// <summary>Every path <c>use</c> names, single-line or in a <c>use ( … )</c> block, as written.</summary>
    public static IReadOnlyList<string> Uses(string text) => GoDirectives.Values(text, "use").ToList();
}

/// <summary>What a <c>go.mod</c> says that detection needs.</summary>
/// <param name="Module">The module path (<c>github.com/acme/api</c>).</param>
/// <param name="GoVersion">The <c>go</c> directive's version (<c>1.22</c>).</param>
/// <param name="LocalReplacements">The local directories <c>replace</c> directives point at, as written.</param>
internal sealed record GoModFile(string? Module, string? GoVersion, IReadOnlyList<string> LocalReplacements)
{
    /// <summary>Reads <paramref name="text"/>. Never fails: a line it does not understand is skipped.</summary>
    public static GoModFile Parse(string text)
    {
        var module = GoDirectives.Values(text, "module").FirstOrDefault();
        var go = GoDirectives.Values(text, "go").FirstOrDefault();
        var local = new List<string>();
        foreach (var replace in GoDirectives.Values(text, "replace"))
        {
            var arrow = replace.IndexOf("=>", StringComparison.Ordinal);
            if (arrow < 0)
                continue;
            var target = replace[(arrow + 2)..].Trim().Split(' ', '\t', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim('"');
            // A local replacement is a file path, which Go requires to start with ./ or ../ (or be absolute).
            if (target is not null && (target is "." or ".." || target.StartsWith("./", StringComparison.Ordinal)
                                                             || target.StartsWith("../", StringComparison.Ordinal)))
                local.Add(target);
        }

        return new GoModFile(module, go, local);
    }
}

/// <summary>The line-oriented directive syntax <c>go.mod</c> and <c>go.work</c> share.</summary>
internal static class GoDirectives
{
    /// <summary>
    /// The argument text of every <paramref name="verb"/> directive: <c>verb args</c> on one line, and each
    /// line of a <c>verb ( … )</c> block. Comments are dropped and a lone quoted argument is unquoted.
    /// </summary>
    public static IEnumerable<string> Values(string text, string verb)
    {
        var inBlock = false;
        foreach (var raw in text.Split('\n'))
        {
            var comment = raw.IndexOf("//", StringComparison.Ordinal);
            var line = (comment >= 0 ? raw[..comment] : raw).Trim();
            if (line.Length == 0)
                continue;

            if (inBlock)
            {
                if (line == ")")
                {
                    inBlock = false;
                    continue;
                }

                yield return Unquote(line);
                continue;
            }

            if (!line.StartsWith(verb, StringComparison.Ordinal) || line.Length == verb.Length
                || !(char.IsWhiteSpace(line[verb.Length]) || line[verb.Length] == '('))
                continue;

            var rest = line[verb.Length..].Trim();
            if (rest == "(")
            {
                inBlock = true;
                continue;
            }

            if (rest.Length > 0)
                yield return Unquote(rest);
        }
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] is '"' or '`' && value[^1] == value[0] ? value[1..^1] : value;
}
