using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Dotnet;

/// <summary>
/// The ASP.NET SPA templates (plan item 1.40; research §6.4 fixture 10): a web project whose
/// <c>SpaRoot</c> property, or whose <c>Microsoft.AspNetCore.SpaProxy</c> or
/// <c>Microsoft.AspNetCore.SpaServices.Extensions</c> reference, says MSBuild builds the client app in a
/// folder inside it. That folder's <c>package.json</c> is part of the project, not an app of its own.
/// </summary>
/// <remarks>
/// <para>
/// Without this mapper the SPA proxy template became two targets: <c>ClientApp/package.json</c> was
/// mapped as an Angular website, deployed beside the server that already serves the same pages from
/// <c>wwwroot</c> after <c>dotnet publish</c> runs the SPA build.
/// </para>
/// <para>
/// It runs first, so the Node mapper and the fallback never see the claimed <c>package.json</c>. The
/// unit is kept, as a <see cref="UnitKind.Library"/> with a reason, so the result still says what the
/// folder is. A project file that cannot be read claims nothing: "could not look" must not read as
/// "part of the server", so the folder stays its own unit and a reason says why.
/// </para>
/// <para>
/// Open (plan item 1.40 notes): a <c>SpaRoot</c> outside the project's folder (<c>..\client\</c>) is
/// claimed too, but the .NET unit builds from the project's folder, so MSBuild's SPA step cannot reach
/// it; and the image needs Node at build time for that step in every case.
/// </para>
/// </remarks>
internal sealed class DotnetSpaClientMapper : IWorkspaceMapper
{
    private const string DefaultSpaRoot = "ClientApp";
    private const string PackageJson = "package.json";

    /// <summary>The packages that mean the project builds or proxies an SPA inside itself.</summary>
    private static readonly string[] SpaPackages =
        ["Microsoft.AspNetCore.SpaProxy", "Microsoft.AspNetCore.SpaServices.Extensions"];

    /// <inheritdoc />
    public WorkspaceMapperOutput Map(RepositorySnapshot snapshot, ISet<string> claimedManifests)
    {
        var known = SnapshotManifests.KnownFiles(snapshot);
        var units = new List<Unit>();
        var reasons = new List<string>();

        foreach (var project in known.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        {
            var projectDir = RepositoryPath.Parent(project)!;
            var facts = snapshot.TryReadText(project, out var text) ? CsprojFacts.Parse(project, text) : null;
            if (facts is null)
            {
                // A client folder directly inside a project DeployAI could not read may be the project's
                // own SPA; it is left to be mapped as its own unit, and this says why it might not be one.
                foreach (var client in known.Where(f => RepositoryPath.FileName(f) == PackageJson
                                                        && RepositoryPath.Parent(RepositoryPath.Parent(f)) == projectDir
                                                        && !claimedManifests.Contains(f)))
                    reasons.Add($"'{project}' could not be read, so whether it builds the app in '{RepositoryPath.Parent(client)}' "
                                + "itself (an ASP.NET SPA template) is unknown; that folder is mapped as an app of its own.");
                continue;
            }

            var package = facts.PackageReferences?.FirstOrDefault(p => SpaPackages.Contains(p, StringComparer.OrdinalIgnoreCase));
            if (facts.SpaRoot is null && package is null)
                continue;

            var spaDir = facts.SpaRoot is { } spaRoot
                ? MsBuildPath.Resolve(projectDir, spaRoot)
                : RepositoryPath.Combine(projectDir, DefaultSpaRoot);
            if (spaDir is null)
                continue;
            var manifest = RepositoryPath.Combine(spaDir, PackageJson)!;
            if (!SnapshotManifests.FileExists(snapshot, manifest) || claimedManifests.Contains(manifest))
                continue;

            var why = facts.SpaRoot is { } root
                ? $"SpaRoot is {root}"
                : $"it references {package} and sets no SpaRoot, so the template's {DefaultSpaRoot}";
            units.Add(new Unit(
                spaDir,
                NodeName(snapshot, manifest),
                Ecosystem.Node,
                manifest,
                null,
                UnitKind.Library,
                [],
                SnapshotManifests.IsInExampleDirectory(spaDir),
                snapshot.TryReadText(manifest, out _),
                $"built by MSBuild as part of {project} ({why}), not deployed on its own",
                project));
            claimedManifests.Add(manifest);
        }

        return new WorkspaceMapperOutput([], units, [], reasons);
    }

    private static string? NodeName(RepositorySnapshot snapshot, string manifest) =>
        snapshot.TryReadText(manifest, out var text) && SnapshotManifests.ParseJsonObject(text) is { } json
            ? SnapshotManifests.StringProperty(json, "name")
            : null;
}
