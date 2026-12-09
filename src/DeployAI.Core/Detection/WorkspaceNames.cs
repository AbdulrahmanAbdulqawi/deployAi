namespace DeployAI.Core.Detection;

/// <summary>
/// The values <see cref="WorkspaceRoot.Manager"/> carries. Persisted inside a stored
/// <see cref="DetectionResult"/>, so these are wire values: extend, never rename.
/// </summary>
public static class PackageManagerNames
{
    /// <summary>npm.</summary>
    public const string Npm = "npm";

    /// <summary>pnpm.</summary>
    public const string Pnpm = "pnpm";

    /// <summary>Yarn 1 ("classic").</summary>
    public const string Yarn = "yarn";

    /// <summary>Yarn 2 and later, configured by <c>.yarnrc.yml</c>.</summary>
    public const string YarnBerry = "yarn-berry";

    /// <summary>Bun.</summary>
    public const string Bun = "bun";

    /// <summary>pip, from <c>requirements.txt</c> or by default for Python.</summary>
    public const string Pip = "pip";

    /// <summary>Poetry (<c>poetry.lock</c>).</summary>
    public const string Poetry = "poetry";

    /// <summary>uv (<c>uv.lock</c>).</summary>
    public const string Uv = "uv";

    /// <summary>Pipenv (<c>Pipfile</c>).</summary>
    public const string Pipenv = "pipenv";

    /// <summary>The dotnet CLI's NuGet restore.</summary>
    public const string DotNet = "dotnet";

    /// <summary>Go modules.</summary>
    public const string Go = "go";

    /// <summary>Cargo.</summary>
    public const string Cargo = "cargo";

    /// <summary>Composer.</summary>
    public const string Composer = "composer";

    /// <summary>Bundler.</summary>
    public const string Bundler = "bundler";

    /// <summary>Maven (<c>pom.xml</c>).</summary>
    public const string Maven = "maven";

    /// <summary>Gradle (<c>build.gradle</c> or <c>build.gradle.kts</c>).</summary>
    public const string Gradle = "gradle";

    /// <summary>Mix, Elixir's build tool (<c>mix.exs</c>).</summary>
    public const string Mix = "mix";

    /// <summary>
    /// Deno's own dependency handling (<c>deno.json</c> / <c>deno.jsonc</c>, plan item 2.23). Never a
    /// <c>package.json</c> package manager: the Node mapper believes only npm, pnpm, Yarn and Bun there.
    /// </summary>
    public const string Deno = "deno";
}

/// <summary>The values <see cref="WorkspaceRoot.Orchestrators"/> carries; wire values.</summary>
public static class OrchestratorNames
{
    /// <summary>Turborepo (<c>turbo.json</c>).</summary>
    public const string Turbo = "turbo";

    /// <summary>Nx (<c>nx.json</c>).</summary>
    public const string Nx = "nx";

    /// <summary>Lerna (<c>lerna.json</c>).</summary>
    public const string Lerna = "lerna";

    /// <summary>Rush (<c>rush.json</c>).</summary>
    public const string Rush = "rush";
}
