using System.Text.Json;
using System.Text.RegularExpressions;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Infrastructure.Detection.Explicit;

/// <summary>
/// Reads a file named exactly <c>Dockerfile</c> as explicit-config evidence: where it has to be built
/// from, which project the image runs, and the port it listens on. Pure: reads only the snapshot.
/// </summary>
/// <remarks>
/// <para>
/// <b>Context, D12.</b> The legacy Dockerfile analyser decided the context by comparing the first
/// segment of each COPY source with the Dockerfile's directory, so <c>apps/api/Dockerfile</c> with
/// <c>COPY apps/api/package.json ./</c> saw <c>apps</c>, not <c>apps/api</c>, chose <c>apps/api</c>, and
/// the build failed on a path that is not there. A segment comparison is a guess about what the
/// snapshot can simply answer: here each candidate — the Dockerfile's directory, then each ancestor —
/// is tried against the tree, and the deepest one in which every COPY source exists wins.
/// </para>
/// <para>
/// <b>AppRoot, D8.</b> The old analyzer returned the entry project's directory relative to the build
/// context, and callers stored it as if it were repo-relative: <c>backend/Dockerfile</c> copying
/// <c>src/Api/Api.csproj</c> sent every later scan to <c>src/Api</c> at the root, where nothing is. Here
/// the project is resolved against the chosen context before anything is returned.
/// </para>
/// <para>
/// The legacy analyser was deleted once its consumers had moved here (plan item 1.45), and
/// <see cref="ExtractEntryAssemblyName"/> moved with it. Its COPY-source reader did not, because it
/// took the token after <c>COPY</c> as the source — so <c>COPY --from=build /app .</c> yielded
/// <c>--from=build</c>, <c>COPY --chown=node:node web/package.json ./</c> lost the real source, and a
/// COPY of several sources yielded only its first. Judging a context by sources that existence is
/// checked against cannot afford any of the three.
/// </para>
/// </remarks>
public static partial class DockerfileEvidenceReader
{
    /// <summary>The Dockerfile at <paramref name="path"/>, read as evidence.</summary>
    public static ExplicitDockerfile Read(RepositorySnapshot snapshot, string path)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        path = RepositoryPath.Normalize(path)
               ?? throw new ArgumentException($"'{path}' leaves the repository.", nameof(path));
        var directory = RepositoryPath.Parent(path) ?? RepositoryPath.Root;

        if (!snapshot.TryReadText(path, out var text))
        {
            var reason = $"{ExplicitConfig.NotReadReason(snapshot, path)}, so DeployAt cannot say how it builds";
            return new ExplicitDockerfile(
                path,
                // Unread is not "nobody wrote it": a file DeployAt cannot see must never look free to replace.
                DockerfileOwnership.User,
                DetectedValue<string>.Inconclusive(reason),
                DetectedValue<string>.Inconclusive(reason),
                DetectedValue<string>.Inconclusive(reason),
                DetectedValue<int>.Inconclusive(reason));
        }

        var copies = ReadCopies(text);
        var context = ResolveContext(snapshot, path, directory, copies);
        var (entryManifest, appRoot) = ResolveEntry(snapshot, path, directory, text, copies, context);

        var exposed = GeneratedDockerfile.ResolveExposedPort(text);
        var port = exposed is { } p
            ? DetectedValue<int>.Detected(p, 1.0, ExplicitConfig.Evidence(path, $"EXPOSE {p} in the final stage"))
            : DetectedValue<int>.Inconclusive("no EXPOSE DeployAt can read");

        return new ExplicitDockerfile(path, GeneratedDockerfile.Classify(text), context, appRoot, entryManifest, port);
    }

    // ---- Context -------------------------------------------------------------------------------

    private static DetectedValue<string> ResolveContext(
        RepositorySnapshot snapshot, string path, string directory, CopySources copies)
    {
        var found = new List<Evidence>();
        var rejected = new List<Evidence>();
        var notes = copies.Unresolvable
            .Select(s => ExplicitConfig.Evidence(path, $"COPY {s} names a build argument, so DeployAt cannot check it"))
            .ToList();

        if (copies.Sources.Count == 0)
        {
            if (copies.CopiesWholeContext)
                return DetectedValue<string>.Detected(directory, 0.6,
                    [ExplicitConfig.Evidence(path, $"copies only the whole context (COPY . .), which any directory satisfies, so {ExplicitConfig.Label(directory)} is assumed"), .. notes]);
            return DetectedValue<string>.Defaulted(directory,
                "the Dockerfile copies nothing DeployAt can check from the repository, so its own directory is used", notes.ToArray());
        }

        string? firstMissing = null;
        for (string? candidate = directory; candidate is not null; candidate = RepositoryPath.Parent(candidate))
        {
            string? missing = null;
            (string Source, string Path)? unseen = null;
            found.Clear();
            foreach (var source in copies.Sources)
            {
                var resolved = ExplicitConfig.Resolve(candidate, source, candidate);
                if (resolved is null)
                {
                    missing = $"COPY {source} reaches above {ExplicitConfig.Label(candidate)}, which Docker cannot copy from";
                    break;
                }

                switch (SourcePresence(snapshot, resolved, candidate))
                {
                    case PathPresence.Missing:
                        missing = $"COPY {source} does not exist under {ExplicitConfig.Label(candidate)}";
                        break;
                    case PathPresence.CouldNotLook:
                        unseen ??= (source, resolved);
                        continue;
                    default:
                        found.Add(ExplicitConfig.Evidence(path, $"COPY {source} exists under {ExplicitConfig.Label(candidate)}"));
                        continue;
                }

                break;
            }

            if (missing is not null)
            {
                rejected.Add(ExplicitConfig.Evidence(path, missing));
                firstMissing = missing;
                continue;
            }

            if (unseen is { } u)
            {
                // This candidate decides if what it could not see is there. Falling through to a wider
                // one would be a guess dressed up as an answer.
                return DetectedValue<string>.Inconclusive(
                    $"COPY {u.Source} would be {u.Path}, and the repository listing could not see inside "
                    + $"{ExplicitConfig.UnseenRegion(snapshot, u.Path)}, so DeployAt cannot tell whether "
                    + $"{ExplicitConfig.Label(candidate)} is the build context",
                    [.. rejected, .. found, .. notes]);
            }

            return DetectedValue<string>.Detected(candidate, candidate == directory ? 1.0 : 0.9,
                [.. rejected, .. found, .. notes]);
        }

        return DetectedValue<string>.Inconclusive(
            $"no directory from {ExplicitConfig.Label(directory)} up to the repository root holds every file the Dockerfile copies: {firstMissing}",
            [.. rejected, .. notes]);
    }

    /// <summary>
    /// Whether a COPY source exists. A glob needs only its non-glob prefix directory; which files it
    /// matches is Docker's business, and an empty match is not a missing context.
    /// </summary>
    internal static PathPresence SourcePresence(RepositorySnapshot snapshot, string resolved, string candidate)
    {
        var segments = resolved.Split('/');
        var glob = Array.FindIndex(segments, IsGlob);
        if (glob < 0)
            return ExplicitConfig.Presence(snapshot, resolved);

        var prefix = string.Join('/', segments.Take(glob));
        return RepositoryPath.IsUnder(candidate, prefix) ? PathPresence.Exists : ExplicitConfig.Presence(snapshot, prefix);
    }

    // ---- Entry manifest and AppRoot ------------------------------------------------------------

    private static (DetectedValue<string> EntryManifest, DetectedValue<string> AppRoot) ResolveEntry(
        RepositorySnapshot snapshot, string path, string directory, string text, CopySources copies,
        DetectedValue<string> context)
    {
        if (context.Status == DetectionStatus.Inconclusive || context.Value is not { } root)
        {
            var reason = $"the build context could not be decided, so the project the image runs cannot be placed: {context.Reason}";
            return (DetectedValue<string>.Inconclusive(reason), DetectedValue<string>.Inconclusive(reason));
        }

        // .NET: the assembly ENTRYPOINT/CMD runs names the project — by identity, not by position.
        if (ExtractEntryAssemblyName(text) is { } assembly)
        {
            var projectFile = assembly + ".csproj";
            foreach (var source in copies.Sources.Where(s => !s.Split('/').Any(IsGlob)))
            {
                if (!string.Equals(RepositoryPath.FileName(source), projectFile, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ExplicitConfig.Resolve(root, source, root) is not { } project
                    || ExplicitConfig.Presence(snapshot, project) != PathPresence.Exists)
                    continue;

                var evidence = ExplicitConfig.Evidence(path, $"the image runs {assembly}.dll, and COPY {source} is {project}");
                return Located(project, 0.9, evidence);
            }

            // `COPY . .` then `dotnet publish`: the project is in the context, named by the assembly.
            var inContext = snapshot.Tree.Files
                .Where(f => RepositoryPath.IsUnder(f.Path, root)
                            && string.Equals(RepositoryPath.FileName(f.Path), projectFile, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (inContext.Count == 1)
            {
                var project = inContext[0].Path;
                return Located(project, 0.7, ExplicitConfig.Evidence(path,
                    $"the image runs {assembly}.dll, and the only {projectFile} under {ExplicitConfig.Label(root)} is {project}"));
            }
        }

        // Node: a single package.json the Dockerfile copies.
        var packages = copies.Sources
            .Select(s => (Source: s, Path: PackageJsonCopied(snapshot, root, s)))
            .Where(p => p.Path is not null)
            .GroupBy(p => p.Path!, StringComparer.Ordinal)
            .ToList();
        if (packages.Count == 1)
        {
            var package = packages[0].Key;
            return Located(package, 0.8, ExplicitConfig.Evidence(path, $"COPY {packages[0].First().Source} copies {package}"));
        }

        return (
            DetectedValue<string>.NotApplicable(
                "the Dockerfile runs no .NET assembly DeployAt can match to a project and copies no single package.json"),
            DetectedValue<string>.Defaulted(directory,
                $"nothing in the Dockerfile names the project it runs, so its own directory ({ExplicitConfig.Label(directory)}) is taken as the app's"));
    }

    private static (DetectedValue<string>, DetectedValue<string>) Located(string manifest, double confidence, Evidence evidence) =>
        (DetectedValue<string>.Detected(manifest, confidence, evidence),
         DetectedValue<string>.Detected(RepositoryPath.Parent(manifest) ?? RepositoryPath.Root, confidence, evidence));

    /// <summary>The <c>package.json</c> a COPY source puts in the image, when it names one (<c>package*.json</c> included).</summary>
    private static string? PackageJsonCopied(RepositorySnapshot snapshot, string root, string source)
    {
        var name = RepositoryPath.FileName(source);
        var candidate = name == "package.json"
            ? ExplicitConfig.Resolve(root, source, root)
            : IsGlob(name) && GlobMatches(name, "package.json") && RepositoryPath.Parent(source) is { } dir && !dir.Split('/').Any(IsGlob)
                ? ExplicitConfig.Resolve(root, RepositoryPath.Combine(dir, "package.json") ?? "package.json", root)
                : null;
        return candidate is not null && ExplicitConfig.Presence(snapshot, candidate) == PathPresence.Exists ? candidate : null;
    }

    // ---- Parsing -------------------------------------------------------------------------------

    /// <summary>The sources of every COPY and ADD that reads from the build context.</summary>
    /// <param name="Sources">Repo-checkable sources, in order, without duplicates.</param>
    /// <param name="CopiesWholeContext">Whether a <c>COPY .</c> (or <c>./</c>) was seen.</param>
    /// <param name="Unresolvable">Sources naming a build argument, which cannot be checked.</param>
    internal sealed record CopySources(IReadOnlyList<string> Sources, bool CopiesWholeContext, IReadOnlyList<string> Unresolvable);

    internal static CopySources ReadCopies(string text)
    {
        var sources = new List<string>();
        var unresolvable = new List<string>();
        var wholeContext = false;

        foreach (var instruction in Instructions(text))
        {
            var match = CopyInstruction().Match(instruction);
            if (!match.Success)
                continue;

            var isAdd = match.Groups["op"].Value.Equals("ADD", StringComparison.OrdinalIgnoreCase);
            var rest = match.Groups["rest"].Value.Trim();

            // Flags come first: --from reads another stage or image, not the context; the rest
            // (--chown, --chmod, --link, --parents) do not change where the source is.
            var readsAnotherStage = false;
            while (rest.StartsWith("--", StringComparison.Ordinal))
            {
                var end = rest.IndexOfAny([' ', '\t']);
                var flag = end < 0 ? rest : rest[..end];
                if (flag.StartsWith("--from", StringComparison.OrdinalIgnoreCase))
                    readsAnotherStage = true;
                rest = end < 0 ? string.Empty : rest[end..].TrimStart();
            }

            if (readsAnotherStage || rest.StartsWith("<<", StringComparison.Ordinal))
                continue;

            var arguments = SplitArguments(rest);
            if (arguments.Count < 2)
                continue;

            foreach (var source in arguments.Take(arguments.Count - 1))
            {
                if (isAdd && (source.Contains("://", StringComparison.Ordinal) || source.StartsWith("git@", StringComparison.Ordinal)))
                    continue;
                if (source.Contains('$'))
                {
                    unresolvable.Add(source);
                    continue;
                }

                if (RepositoryPath.Normalize(source) == RepositoryPath.Root)
                {
                    wholeContext = true;
                    continue;
                }

                if (!sources.Contains(source, StringComparer.Ordinal))
                    sources.Add(source);
            }
        }

        return new CopySources(sources, wholeContext, unresolvable);
    }

    /// <summary>The Dockerfile's instructions, with <c>\</c> continuations joined and comments dropped.</summary>
    private static IEnumerable<string> Instructions(string text)
    {
        var current = new System.Text.StringBuilder();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            // Docker skips comments and blank lines, even in the middle of a continued instruction.
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            if (line.EndsWith('\\'))
            {
                current.Append(line[..^1]).Append(' ');
                continue;
            }

            current.Append(line);
            if (current.Length > 0)
                yield return current.ToString();
            current.Clear();
        }

        if (current.Length > 0)
            yield return current.ToString();
    }

    /// <summary>The exec form (<c>["a", "b"]</c>) or the whitespace-separated form, unquoted.</summary>
    private static List<string> SplitArguments(string rest)
    {
        if (rest.StartsWith('['))
        {
            try
            {
                return JsonSerializer.Deserialize<List<string>>(rest) ?? [];
            }
            catch (JsonException)
            {
                // Docker reads a malformed exec form as the shell form; so does this.
            }
        }

        return rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Trim('"', '\''))
            .Where(token => token.Length > 0)
            .ToList();
    }

    private static bool IsGlob(string segment) => segment.IndexOfAny(['*', '?', '[']) >= 0;

    private static bool GlobMatches(string pattern, string name) =>
        Regex.IsMatch(name, "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$");

    [GeneratedRegex(@"^(?<op>COPY|ADD)\s+(?<rest>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CopyInstruction();

    /// <summary>
    /// The assembly <c>ENTRYPOINT</c>/<c>CMD</c> runs, read from <c>dotnet X.dll</c> — the name a
    /// published .NET image always runs by, and so the name of the project it was published from.
    /// </summary>
    /// <remarks>
    /// Resolved by identity, not by position: a root-context Dockerfile that COPYs several sibling
    /// <c>.csproj</c> files for restore caching publishes one, and "the last COPY" or "the deepest path"
    /// would guess which. Mirqab's API builds that way, and the guess sent every config lookup to the
    /// repository root, where no <c>appsettings.json</c> is.
    /// </remarks>
    internal static string? ExtractEntryAssemblyName(string dockerfileContent)
    {
        var match = EntrypointDll().Match(dockerfileContent);
        return match.Success ? match.Groups["assembly"].Value : null;
    }

    // Matches both exec-form ENTRYPOINT/CMD (["dotnet", "X.dll"]) and the shell form (dotnet X.dll).
    [GeneratedRegex(
        """^\s*(?:ENTRYPOINT|CMD)\s+\[?\s*["']?dotnet["']?[\s,]+["']?(?<assembly>[\w.-]+)\.dll""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex EntrypointDll();
}
