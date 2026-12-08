using System.Diagnostics.CodeAnalysis;
using DeployAI.Core.Detection;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// The one answer to "does this detected unit get its Dockerfile from the unit (plan item 1.16)?",
/// shared by the deploy (<c>DeploymentOrchestrator</c>) and application creation
/// (<c>CoolifyManagementController</c>).
/// </summary>
/// <remarks>
/// Both places carried their own copy of these checks when creation started using detection (1.27).
/// Creation exists to build the app the way its first deploy will; two copies of the gate are exactly
/// how the two answers drift apart again.
/// </remarks>
internal static class DotnetUnitBuild
{
    /// <summary>
    /// The confidence <c>BuildContextResolver</c> gives a .NET build context it read completely; below
    /// it, something that decides the context could not be read.
    /// </summary>
    public const double FullyReadBuildContextConfidence = 0.9;

    /// <summary>Whether the unit's manifest is a .NET project file.</summary>
    public static bool IsDotnetManifest([NotNullWhen(true)] string? manifestPath) =>
        manifestPath is not null &&
        (manifestPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
         manifestPath.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether detection answered the unit's build context, rather than defaulting or giving up.</summary>
    public static bool HasBuildContext(DeployableUnit unit) =>
        unit.Build.BuildContext.Status is DetectionStatus.Detected or DetectionStatus.UserSet;

    /// <summary>A .NET unit whose build context detection answered: the Dockerfile comes from the unit.</summary>
    public static bool BuildsFromUnit(DeployableUnit unit) =>
        IsDotnetManifest(unit.ManifestPath) && HasBuildContext(unit);
}
