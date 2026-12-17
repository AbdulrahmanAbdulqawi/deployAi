using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Api.Services;

/// <summary>
/// The build the fix sandbox runs to verify a fix: the bound unit's, else the build command the user
/// configured, else none — resolved against the checkout by <see cref="FixBuildPlanRefiner"/>.
/// </summary>
internal static class FixBuildPlanResolver
{
    /// <summary>
    /// The verification build for the target, or <c>null</c> when DeployAt cannot tell how to build it:
    /// no unit it knows how to build and no build command the user set. The caller records that the fix
    /// was not verified by a build; it never runs a guess.
    /// </summary>
    /// <remarks>
    /// D20 and plan item 1.39. Without a unit this used to guess from the role: npm for a website and
    /// <c>dotnet build</c> for everything else, with the project scraped from a Dockerfile or named after
    /// its folder. A Node server's fix was verified with <c>dotnet build</c>, which can never pass, so
    /// every fix for it was rejected on a build that was never its build. Not verifying is honest;
    /// verifying with the wrong toolchain is a false failure.
    /// </remarks>
    internal static FixBuildPlan? Resolve(
        string repoRoot,
        DeployTargetConfig targetConfig,
        DeployableUnit? unit = null)
    {
        if (unit is not null && FixBuildCommandResolver.FromUnit(unit, targetConfig) is { } fromUnit)
        {
            return FixBuildPlanRefiner.Refine(repoRoot, fromUnit);
        }

        if (string.IsNullOrWhiteSpace(targetConfig.BuildCommand))
        {
            return null;
        }

        var root = targetConfig.RootDirectory?.Trim().Replace('\\', '/').Trim('/');
        var configured = new FixBuildPlan(
            string.IsNullOrEmpty(root) ? "." : root,
            string.IsNullOrWhiteSpace(targetConfig.InstallCommand) ? null : targetConfig.InstallCommand.Trim(),
            targetConfig.BuildCommand.Trim());
        return FixBuildPlanRefiner.Refine(repoRoot, configured);
    }
}
