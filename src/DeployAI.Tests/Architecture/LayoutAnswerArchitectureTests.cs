using System.Reflection;
using System.Text.RegularExpressions;

namespace DeployAI.Tests.Architecture;

/// <summary>
/// Phase 1's third "done when" (plan item 1.45): no code outside the detection pipeline reads GitHub
/// to answer a layout question — where an app lives, what its build context is, which project is
/// the entry point.
/// </summary>
/// <remarks>
/// Before the pipeline, that question had two or three independent answers, each re-derived at the
/// moment it was needed: a classifier for the plan, two discoveries for the wizard's scan endpoints,
/// a one-level resolver for deploy-time reads, a project locator, a compose signals reader, a
/// Dockerfile analyser and two folder-name rankers. They disagreed — the plan named one folder, the
/// deploy built another, and the config check read a third — and every disagreement surfaced as a
/// deployment missing a file rather than as an error anyone could see
/// (<c>docs/research/deployat-current-detection.md</c> §3). Plan items 1.39, 1.41 and 1.43 moved
/// every caller onto <c>IDetectionService</c>, and 1.45 deleted the answerers.
/// <para>
/// Deleting them is not enough on its own: the shape is easy to write again — list a directory,
/// look for a manifest, decide — and nothing would notice until two answers disagreed in production.
/// So these tests fail on the shape itself. The banned-name list is a ratchet at zero; the listing
/// allowlist names each caller and how many calls it makes, so a new listing has to be argued for
/// here, in review, rather than slipped in.
/// </para>
/// </remarks>
public class LayoutAnswerArchitectureTests
{
    private const string Remedy =
        "Put a layout question through IDetectionService (the detection pipeline) instead of reading GitHub to answer it.";

    /// <summary>
    /// The deleted answerers and their contracts. Nothing in the Api or Infrastructure assemblies may
    /// be named one of these, or take one as a constructor parameter.
    /// </summary>
    internal static readonly IReadOnlyList<string> BannedNames =
    [
        "RepositoryClassifier", "IRepositoryClassifier", "RepositoryClassificationOptions",
        "WebsiteBuildProfileDiscovery", "IWebsiteBuildProfileDiscovery",
        "ServerBuildProfileDiscovery", "IServerBuildProfileDiscovery",
        "DotnetProjectLocator", "IDotnetProjectLocator", "LocatedDotnetProject",
        "RepositoryLayoutResolver", "IRepositoryLayoutResolver",
        "ComposeSignalsReader", "IComposeSignalsReader", "ComposeSignalsScan",
        "DockerfileBuildAnalyzer",
        "CsprojBuildAnalyzer",
        "ServerBuildDetector", "IServerBuildDetector",
        "WebsiteProjectDiscoverer", "ServerProjectDiscoverer",
        "IFrontendBuildDetector",
    ];

    /// <summary>
    /// Exemptions from <see cref="BannedNames"/>. Empty, and meant to stay empty: a ratchet at zero.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> BannedNameAllowlist = new Dictionary<string, string>();

    /// <summary>
    /// Every file in the Api and Infrastructure projects allowed to list a GitHub directory, with how
    /// many calls it makes and why none of them answers a layout question. A count that rises fails;
    /// a count that falls fails too, so a stale entry is tightened rather than left as headroom.
    /// </summary>
    private static readonly IReadOnlyList<ListingAllowance> ListingAllowlist =
    [
        new("src/DeployAI.Infrastructure/GitHub/GitHubService.cs", 4,
            "the definition: the interface's two declarations and their two implementations"),
        new("src/DeployAI.Api/Controllers/GitHubController.cs", 1,
            "the contents endpoint behind the wizard's folder picker: it shows the user folders, it decides nothing"),
        new("src/DeployAI.Api/Services/ClaudeGitHubToolExecutor.cs", 1,
            "Claude's own list_directory tool while it reads a repository — its browsing, not a layout answer"),
        new("src/DeployAI.Api/Services/ClaudeDeploymentFixGenerator.cs", 1,
            "the directory listing Claude is shown when proposing a build fix — context for Claude, not a layout answer"),
        new("src/DeployAI.Infrastructure/GitHub/RepositoryFileReader.cs", 1,
            "FindAllBySuffixAsync lists the directories a bound layout already names to read every *.csproj in them; it reads files, it does not decide where the app is"),
        new("src/DeployAI.Api/Services/Uploads/UploadAwareGitHubService.cs", 4,
            "the same two members answered for an uploaded project, each with its pass-through to GitHubService; it decides nothing"),
    ];

    /// <summary>
    /// Types named <c>*Detector</c> outside <c>DeployAI.Infrastructure.Detection</c>, each a content
    /// reader that takes files it is handed and decides nothing about where an app lives.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> DetectorOutsidePipelineAllowlist = new Dictionary<string, string>
    {
        ["EnvVarDetector"] = "reads the environment keys out of file contents it is handed",
        ["IEnvVarDetector"] = "its contract",
        ["DatabaseRequirementDetector"] = "reads database evidence out of file contents it is handed",
        ["IDatabaseRequirementDetector"] = "its contract",
        ["ObjectStorageNeedDetector"] = "reads storage evidence out of file contents it is handed",
        ["IObjectStorageNeedDetector"] = "its contract",
        ["MissingConfigurationDetector"] = "compares declared keys with a target's variables; no repository reads",
        ["IMissingConfigurationDetector"] = "its contract",
        ["FrontendBuildDetector"] =
            "AngularAdapter's build profile for the compose graph, over the angular.json and package.json it is handed; it lists nothing",
    };

    private const string DetectionNamespace = "DeployAI.Infrastructure.Detection";

    private static readonly Assembly[] Assemblies =
    [
        typeof(DeployAI.Api.Controllers.GitHubController).Assembly,
        typeof(DeployAI.Infrastructure.DependencyInjection).Assembly,
    ];

    private static readonly string[] SourceProjects = ["src/DeployAI.Api", "src/DeployAI.Infrastructure"];

    // ---- (a) no legacy answerer by name -------------------------------------------------------

    [Fact]
    public void NoTypeOrConstructorParameter_IsNamedAfterADeletedLayoutAnswerer()
    {
        var violations = new List<string>();

        foreach (var type in Assemblies.SelectMany(LoadableTypes))
        {
            var name = SimpleName(type);
            if (BannedNames.Contains(name) && !BannedNameAllowlist.ContainsKey(name))
            {
                violations.Add($"{Locate(name, declaration: true)}: type {type.FullName} is a deleted layout answerer.");
            }

            foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                foreach (var parameter in ctor.GetParameters())
                {
                    // A record's copy constructor takes the record itself, already reported above.
                    if (parameter.ParameterType == type)
                        continue;

                    foreach (var named in NamesIn(parameter.ParameterType))
                    {
                        if (BannedNames.Contains(named) && !BannedNameAllowlist.ContainsKey(named))
                        {
                            violations.Add(
                                $"{Locate(named, declaration: false, near: name)}: {type.FullName}'s constructor takes " +
                                $"'{parameter.Name}' of type {named}, a deleted layout answerer.");
                        }
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, Report(violations));
    }

    [Fact]
    public void TheBannedNameAllowlist_IsEmpty()
    {
        // A ratchet at zero: an entry here would be a second answer to "where is the app" coming back.
        Assert.Empty(BannedNameAllowlist);
    }

    // ---- (b) no directory listing outside the named callers ------------------------------------

    [Fact]
    public void OnlyTheAllowlistedFiles_ListGitHubDirectories()
    {
        var root = RepositoryRoot();
        var violations = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var (relative, lineNumber) in ListingCalls(root))
        {
            counts[relative] = counts.GetValueOrDefault(relative) + 1;
            if (ListingAllowlist.All(a => a.File != relative))
            {
                violations.Add($"{relative}:{lineNumber}: lists a GitHub directory (ListContentsAsync/ListAllContentsAsync).");
            }
        }

        foreach (var allowance in ListingAllowlist)
        {
            var actual = counts.GetValueOrDefault(allowance.File);
            if (actual > allowance.Calls)
            {
                var lines = ListingCalls(root).Where(c => c.File == allowance.File).Select(c => $"{c.File}:{c.Line}");
                violations.Add(
                    $"{allowance.File} lists GitHub directories {actual} times; the allowlist permits {allowance.Calls} " +
                    $"({allowance.Reason}). Calls at: {string.Join(", ", lines)}.");
            }
            else if (actual < allowance.Calls)
            {
                violations.Add(
                    $"{allowance.File} now lists GitHub directories {actual} times but the allowlist still permits " +
                    $"{allowance.Calls}. Lower the entry in {nameof(LayoutAnswerArchitectureTests)} so the headroom is not reused.");
            }
        }

        Assert.True(violations.Count == 0, Report(violations));
    }

    // ---- (c) layout knowledge lives in the pipeline -------------------------------------------

    [Fact]
    public void EveryWorkspaceMapper_LivesInTheDetectionNamespace()
    {
        var mapperInterface = typeof(DeployAI.Infrastructure.DependencyInjection).Assembly
            .GetType("DeployAI.Infrastructure.Detection.IWorkspaceMapper", throwOnError: true)!;

        var mappers = Assemblies.SelectMany(LoadableTypes)
            .Where(t => t is { IsAbstract: false, IsInterface: false } && mapperInterface.IsAssignableFrom(t))
            .ToList();

        // Guard the test itself: if the interface moved or was renamed, an empty list would pass vacuously.
        Assert.NotEmpty(mappers);

        var violations = mappers
            .Where(t => !InDetectionNamespace(t))
            .Select(t => $"{Locate(SimpleName(t), declaration: true)}: workspace mapper {t.FullName} is outside {DetectionNamespace}.")
            .ToList();

        Assert.True(violations.Count == 0, Report(violations));
    }

    [Fact]
    public void EveryDetectorType_LivesInTheDetectionNamespace_OrIsANamedContentReader()
    {
        var violations = Assemblies.SelectMany(LoadableTypes)
            .Where(t => !IsCompilerGenerated(t))
            .Where(t => SimpleName(t).EndsWith("Detector", StringComparison.Ordinal))
            .Where(t => !InDetectionNamespace(t) && !DetectorOutsidePipelineAllowlist.ContainsKey(SimpleName(t)))
            .Select(t => $"{Locate(SimpleName(t), declaration: true)}: detector {t.FullName} is outside {DetectionNamespace}.")
            .ToList();

        Assert.True(violations.Count == 0, Report(violations));
    }

    // ---- plumbing -----------------------------------------------------------------------------

    internal sealed record ListingAllowance(string File, int Calls, string Reason);

    private static readonly Regex ListingCall = new(@"\bList(All)?ContentsAsync\s*\(", RegexOptions.CultureInvariant);

    private static IEnumerable<(string File, int Line)> ListingCalls(string root)
    {
        foreach (var path in SourceFiles(root))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                var code = CodeOf(lines[i]);
                if (ListingCall.IsMatch(code))
                {
                    yield return (relative, i + 1);
                }
            }
        }
    }

    /// <summary>The line without a trailing or whole-line comment, so prose naming a call is not a call.</summary>
    private static string CodeOf(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*') || trimmed.StartsWith("/*", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var comment = line.IndexOf("//", StringComparison.Ordinal);
        return comment < 0 ? line : line[..comment];
    }

    private static IEnumerable<string> SourceFiles(string root) =>
        SourceProjects
            .Select(p => Path.Combine(root, p))
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            .Where(f =>
            {
                var normalized = f.Replace('\\', '/');
                return !normalized.Contains("/obj/", StringComparison.Ordinal) && !normalized.Contains("/bin/", StringComparison.Ordinal);
            })
            .OrderBy(f => f, StringComparer.Ordinal);

    /// <summary>The folder holding <c>src/DeployAI.slnx</c>, walked up to from the test assembly.</summary>
    internal static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "DeployAI.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException(
            $"No folder holding src/DeployAI.slnx above {AppContext.BaseDirectory}; the source scan has nothing to read.");
    }

    /// <summary>
    /// Where in the Api or Infrastructure sources <paramref name="name"/> appears: its declaration, or
    /// for a parameter the first use in the file declaring <paramref name="near"/>.
    /// </summary>
    private static string Locate(string name, bool declaration, string? near = null)
    {
        string root;
        try
        {
            root = RepositoryRoot();
        }
        catch (InvalidOperationException)
        {
            return "(source not found)";
        }

        var declares = new Regex($@"\b(class|interface|record|struct|enum)\s+{Regex.Escape(declaration ? name : near ?? name)}\b");
        var uses = new Regex($@"\b{Regex.Escape(name)}\b");
        foreach (var path in SourceFiles(root))
        {
            var lines = File.ReadAllLines(path);
            var declaredAt = Array.FindIndex(lines, l => declares.IsMatch(CodeOf(l)));
            if (declaredAt < 0)
            {
                continue;
            }

            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (declaration)
            {
                return $"{relative}:{declaredAt + 1}";
            }

            var usedAt = Array.FindIndex(lines, declaredAt, l => uses.IsMatch(CodeOf(l)));
            return $"{relative}:{(usedAt < 0 ? declaredAt : usedAt) + 1}";
        }

        return "(source not found)";
    }

    private static string Report(IReadOnlyList<string> violations) =>
        violations.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, violations.Prepend($"{violations.Count} layout answer(s) outside the detection pipeline:"))
              + Environment.NewLine + Remedy;

    /// <summary>Every type name a parameter's type is made of: itself, its element type, and its generic arguments.</summary>
    private static IEnumerable<string> NamesIn(Type type)
    {
        yield return SimpleName(type);
        if (type.HasElementType && type.GetElementType() is { } element)
        {
            foreach (var name in NamesIn(element))
                yield return name;
        }

        if (type.IsGenericType)
        {
            foreach (var argument in type.GetGenericArguments())
            {
                foreach (var name in NamesIn(argument))
                    yield return name;
            }
        }
    }

    private static string SimpleName(Type type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`');
        return tick < 0 ? name : name[..tick];
    }

    private static bool InDetectionNamespace(Type type) =>
        type.Namespace is { } ns
        && (ns == DetectionNamespace || ns.StartsWith(DetectionNamespace + ".", StringComparison.Ordinal));

    private static bool IsCompilerGenerated(Type type) =>
        type.Name.Contains('<', StringComparison.Ordinal)
        || type.GetCustomAttribute<System.Runtime.CompilerServices.CompilerGeneratedAttribute>() is not null;

    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null)!;
        }
    }
}
