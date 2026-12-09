using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection;

/// <summary>The manifests a snapshot reads, in read order, and the ones it decided not to read.</summary>
/// <param name="Paths">Paths to read, most important first.</param>
/// <param name="NotRead">
/// Manifests the listing shows but the snapshot will not read: too large, or past the read budget.
/// Recorded so a detector sees "could not look", not "no such file".
/// </param>
public sealed record ManifestSelection(IReadOnlyList<string> Paths, IReadOnlyList<UnreadablePath> NotRead);

/// <summary>
/// Chooses which files a <see cref="RepositorySnapshot"/> reads: every manifest-class file a detector
/// may need, and nothing else. Everything else — source files, lockfiles — is answered from the tree
/// listing, which already says whether a path exists and how large it is.
/// </summary>
public static class ManifestSelector
{
    /// <summary>Above this size (from the tree listing) a manifest is not read. No real manifest is this large.</summary>
    public const long MaxFileSize = 256 * 1024;

    /// <summary>The most files one snapshot reads; at 40 per GraphQL query, at most 8 round trips.</summary>
    public const int ReadBudget = 300;

    private static readonly HashSet<string> ExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Node and its workspace tools
        "package.json", "pnpm-workspace.yaml", "lerna.json", "rush.json", "nx.json", "turbo.json",
        "project.json", "angular.json", ".yarnrc.yml", "bunfig.toml", ".nvmrc", ".node-version",
        // .NET
        "Directory.Build.props", "Directory.Packages.props", "global.json",
        "appsettings.json", "appsettings.Production.json",
        // Other ecosystems
        // manage.py names Django's settings package (the start command); .python-version pins the runtime.
        "pyproject.toml", "requirements.txt", "Pipfile", "manage.py", ".python-version", "go.mod", "go.work", "Cargo.toml",
        // .ruby-version pins the Ruby runtime when the Gemfile has no ruby directive.
        "composer.json", "Gemfile", ".ruby-version",
        // JVM builds. settings.gradle* says whether a Gradle build is multi-project. `build`/`target` stay
        // readable directories: excluding them would hide a source package someone named build.
        "pom.xml", "build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts",
        // Elixir's Mix project (plan item 2.20): deps, aliases, the elixir requirement and umbrella keys.
        "mix.exs",
        // Deno (plan item 2.23): tasks, imports (Fresh) and exports (a JSR package).
        "deno.json", "deno.jsonc",
        // How the repository says it wants to be built and run
        "Procfile", "Dockerfile", "compose.yml", "compose.yaml", "render.yaml", "railway.json",
        "railway.toml", "vercel.json", "netlify.toml", "nixpacks.toml", "railpack.json", "app.json",
        "deployat.json",
    };

    private static readonly HashSet<string> ViteConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "js", "ts", "mjs", "mts", "cjs", "cts",
    };

    private static readonly string[] FrameworkConfigPrefixes =
    [
        "next.config.", "nuxt.config.", "svelte.config.", "astro.config.",
    ];

    private static readonly string[] ProjectExtensions = [".sln", ".slnx", ".csproj", ".fsproj"];

    /// <summary>
    /// Lockfiles. Their presence decides the package manager, and it is read from the index; their
    /// text is often megabytes and says nothing a detector needs.
    /// </summary>
    public static readonly IReadOnlySet<string> Lockfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "pnpm-lock.yaml", "yarn.lock", "bun.lock", "bun.lockb", "uv.lock",
        "poetry.lock", "Cargo.lock", "packages.lock.json",
    };

    /// <summary>
    /// Directories whose contents are someone else's code or a build's output. A vendored
    /// <c>package.json</c> describes a dependency, not the user's app.
    /// </summary>
    private static readonly HashSet<string> ExcludedSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "bin", "obj", "dist", "vendor",
    };

    /// <summary>Directories that hold sample apps rather than the app: read last, so a budget cut lands on them.</summary>
    private static readonly HashSet<string> LowPrioritySegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "examples", "templates", "fixtures", "docs",
    };

    /// <summary>
    /// The manifests in <paramref name="index"/> to read, ranked so the files most likely to describe
    /// the deployed app come first: shallower before deeper, and anything under an examples,
    /// templates, fixtures, test or docs directory after everything else.
    /// </summary>
    public static ManifestSelection Select(PathIndex index, int readBudget = ReadBudget)
    {
        ArgumentNullException.ThrowIfNull(index);

        var notRead = new List<UnreadablePath>();
        var candidates = new List<PathEntry>();
        foreach (var entry in index.Files)
        {
            if (!IsManifest(entry.Path))
                continue;

            if (entry.Size > MaxFileSize)
            {
                notRead.Add(new UnreadablePath(entry.Path, UnreadableReason.TooLarge,
                    $"{entry.Size} bytes; manifests over {MaxFileSize / 1024} KB are not read."));
                continue;
            }

            candidates.Add(entry);
        }

        var ranked = candidates
            .OrderBy(e => IsLowPriority(e.Path) ? 1 : 0)
            .ThenBy(e => Depth(e.Path))
            .ThenBy(e => e.Path, StringComparer.Ordinal)
            .Select(e => e.Path)
            .ToList();

        var budget = Math.Max(0, readBudget);
        foreach (var path in ranked.Skip(budget))
        {
            notRead.Add(new UnreadablePath(path, UnreadableReason.ReadBudgetExceeded,
                $"The snapshot reads at most {budget} manifests."));
        }

        return new ManifestSelection(ranked.Take(budget).ToList(), notRead);
    }

    /// <summary>Whether <paramref name="path"/> is a manifest the snapshot reads, before size and budget.</summary>
    public static bool IsManifest(string path)
    {
        var normalized = RepositoryPath.Normalize(path);
        if (string.IsNullOrEmpty(normalized))
            return false;

        var segments = normalized.Split('/');
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (ExcludedSegments.Contains(segments[i]))
                return false;
        }

        return IsManifestName(segments[^1]);
    }

    private static bool IsManifestName(string name)
    {
        if (Lockfiles.Contains(name))
            return false;
        if (ExactNames.Contains(name))
            return true;

        if (name.StartsWith("vite.config.", StringComparison.OrdinalIgnoreCase))
            return ViteConfigExtensions.Contains(name["vite.config.".Length..]);

        if (FrameworkConfigPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase) && name.Length > p.Length))
            return true;

        if (ProjectExtensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && name.Length > ext.Length))
            return true;

        if (name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)
            || (name.EndsWith(".dockerfile", StringComparison.OrdinalIgnoreCase) && name.Length > ".dockerfile".Length))
            return true;

        return name.StartsWith("docker-compose", StringComparison.OrdinalIgnoreCase)
            && (name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLowPriority(string path)
    {
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (LowPrioritySegments.Contains(segments[i])
                || segments[i].StartsWith("test", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static int Depth(string path) => path.Count(c => c == '/');
}
