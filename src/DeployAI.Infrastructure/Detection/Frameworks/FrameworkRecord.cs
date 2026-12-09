using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Frameworks;

/// <summary>What a <see cref="FrameworkRule"/> looks at.</summary>
public enum FrameworkRuleKind
{
    /// <summary>A dependency declared in the unit's own <c>package.json</c> (tier 4).</summary>
    Dependency,

    /// <summary>A file matching a glob relative to the unit's app root (tier 3).</summary>
    File,

    /// <summary>
    /// No file at a literal path relative to the app root, and a listing complete enough to say so
    /// (tier 3). A listing that could not look never satisfies it.
    /// </summary>
    NoFile,

    /// <summary>A <c>package.json</c> script whose text contains a fragment (tier 4).</summary>
    Script,

    /// <summary>
    /// No <c>package.json</c> script (any, or the named one) contains a fragment, compared without
    /// case (tier 4). Holds when the script is absent.
    /// </summary>
    NoScript,

    /// <summary>
    /// The workspace's package manager is the named one, settled by its own committed lockfile (tier 4).
    /// A <c>packageManager</c> field alone does not hold: Nixpacks picks Bun from <c>bun.lock</c> or
    /// <c>bun.lockb</c>, and without one it installs with npm and has no <c>bun</c> to run anything with.
    /// </summary>
    PackageManager,

    /// <summary>
    /// <c>package.json</c>'s <c>module</c> (or else <c>main</c>) field names a file committed in the tree
    /// (tier 4). A listing that could not show the file is "could not look", never a miss.
    /// </summary>
    EntryFile,
}

/// <summary>One condition a <see cref="FrameworkRecord"/> tests against a unit.</summary>
/// <param name="Kind">What it looks at.</param>
/// <param name="Value">
/// The dependency name, the glob or path relative to the app root, or the script fragment. An empty
/// fragment on a <see cref="FrameworkRuleKind.Script"/> rule means "the script exists".
/// </param>
/// <param name="IncludeDev">For a dependency: whether <c>devDependencies</c> count as well as <c>dependencies</c>.</param>
/// <param name="ScriptName">For a script: the one script to look in; <c>null</c> looks in every script.</param>
public sealed record FrameworkRule(FrameworkRuleKind Kind, string Value, bool IncludeDev = true, string? ScriptName = null)
{
    /// <summary>
    /// <paramref name="name"/> is a dependency of the unit itself. A server framework passes
    /// <paramref name="includeDev"/> false: <c>express</c> in a Vite app's devDependencies is a mock
    /// server, not the app.
    /// </summary>
    public static FrameworkRule Dependency(string name, bool includeDev = true) =>
        new(FrameworkRuleKind.Dependency, name, includeDev);

    /// <summary>A file matching <paramref name="glob"/>, relative to the app root (<c>vite.config.*</c>).</summary>
    public static FrameworkRule File(string glob) => new(FrameworkRuleKind.File, glob);

    /// <summary>No file at <paramref name="path"/>, relative to the app root, as far as a complete listing shows.</summary>
    public static FrameworkRule NoFile(string path) => new(FrameworkRuleKind.NoFile, path);

    /// <summary>A script (any, or <paramref name="scriptName"/>) whose text contains <paramref name="contains"/>.</summary>
    public static FrameworkRule Script(string contains, string? scriptName = null) =>
        new(FrameworkRuleKind.Script, contains, ScriptName: scriptName);

    /// <summary>
    /// No script (any, or <paramref name="scriptName"/>) contains <paramref name="contains"/>, ignoring
    /// case: a <c>start</c> that runs <c>vite</c> is a dev server, not a server.
    /// </summary>
    public static FrameworkRule NoScript(string contains, string? scriptName = null) =>
        new(FrameworkRuleKind.NoScript, contains, ScriptName: scriptName);

    /// <summary>The package declares a <c>start</c> script.</summary>
    public static FrameworkRule StartScript() => Script(string.Empty, "start");

    /// <summary>The package declares no <c>start</c> script (a blank one counts as none).</summary>
    public static FrameworkRule NoStartScript() => NoScript(string.Empty, "start");

    /// <summary>The workspace installs with <paramref name="manager"/>, as its committed lockfile says.</summary>
    public static FrameworkRule PackageManager(string manager) => new(FrameworkRuleKind.PackageManager, manager);

    /// <summary><c>package.json</c>'s <c>module</c> or <c>main</c> names a committed file.</summary>
    public static FrameworkRule EntryFile() => new(FrameworkRuleKind.EntryFile, string.Empty);
}

/// <summary>
/// What a framework does when the repository does not say. Each value is a default, never evidence:
/// the detector reports it as <see cref="DetectionStatus.Defaulted"/>.
/// </summary>
/// <param name="BuildScript">
/// The build command when the package declares no <c>build</c> script, written as a script body
/// (<c>next build</c>) — it runs with <c>node_modules/.bin</c> on the path, as <c>npm run</c> does.
/// </param>
/// <param name="OutputDirectory">
/// The build output relative to the app root (<c>.next</c>, <c>dist</c>); <c>.</c> is the app root
/// itself. The detector turns it into a path from the repository root.
/// </param>
/// <param name="StartCommand">
/// The start command when the package declares no <c>start</c> script. <c>null</c> for a static
/// bundle: it is served as files, and a <c>start</c> script there is a dev server.
/// </param>
/// <param name="Port">The port the framework listens on by default; evidence only, DeployAI sets the port.</param>
/// <param name="StartsEntryWithBun">
/// With no <c>start</c> script, the app is started by <c>bun run</c> on its <c>module</c> (or <c>main</c>)
/// file — Bun's own idiom, which a Bun server rarely wraps in a script. Settled only when the workspace
/// installs with Bun.
/// </param>
public sealed record FrameworkDefaults(
    string? BuildScript = null,
    string? OutputDirectory = null,
    string? StartCommand = null,
    int? Port = null,
    bool StartsEntryWithBun = false);

/// <summary>
/// One framework as data, evaluated per unit (doc 14 §2.3; research §6.1 step 7, after Vercel's
/// <c>@vercel/frameworks</c>). A record matches a unit when every <see cref="Every"/> rule holds and,
/// when <see cref="Some"/> is not empty, at least one of its rules does.
/// </summary>
/// <param name="Slug">The framework's wire name (<c>next</c>, <c>vite</c>, <c>express</c>).</param>
/// <param name="Role">What a unit built with it does once deployed.</param>
/// <param name="Every">Rules that must all hold.</param>
/// <param name="Some">Rules of which at least one must hold; empty means none is needed.</param>
/// <param name="Supersedes">
/// Slugs this record removes when both match: Next is built on React and often carries Vite, and is
/// neither.
/// </param>
/// <param name="Fallback">Considered only when no non-fallback record matched the unit.</param>
/// <param name="Defaults">What the framework does when the repository does not say.</param>
/// <param name="PublicEnvPrefix">
/// The prefix of variables the framework inlines into the browser bundle at build time, when it has one.
/// </param>
/// <param name="NotDeployedWhen">
/// Rules of which any one, holding on a unit this record matched, means the unit is read and deliberately
/// not deployed: a Hono app with a <c>wrangler.toml</c> is a Cloudflare Worker, not a server.
/// </param>
/// <param name="NotDeployedReason">Why, in words a user can read; required with <paramref name="NotDeployedWhen"/>.</param>
public sealed record FrameworkRecord(
    string Slug,
    UnitRole Role,
    IReadOnlyList<FrameworkRule> Every,
    IReadOnlyList<FrameworkRule> Some,
    IReadOnlyList<string> Supersedes,
    bool Fallback,
    FrameworkDefaults Defaults,
    string? PublicEnvPrefix,
    IReadOnlyList<FrameworkRule>? NotDeployedWhen = null,
    string? NotDeployedReason = null);
