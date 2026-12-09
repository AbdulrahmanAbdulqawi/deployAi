using DeployAI.Core.Detection;

namespace DeployAI.Core.Deployments;

/// <summary>Uses Claude to generate file changes that fix a failed deployment target or a specific failed verification check.</summary>
public interface IDeploymentFixGenerator

{

    /// <summary>Generates the fix files for a failed target (or, if <paramref name="verificationContext"/> is given, a specific failed check), reporting progress as it works.</summary>
    /// <param name="unit">
    /// The deployable detection binds the failed target to at <paramref name="gitRef"/>, or <c>null</c> when
    /// detection could not read the repository or bind a unit. When given, the fix's verification build
    /// (working directory, install, build) comes from it rather than from the target's role, so a Node or
    /// Python server is not verified with <c>dotnet build</c> (plan item 1.28, D20).
    /// </param>
    Task<IReadOnlyList<GeneratedDeploymentFile>> GenerateFixFilesAsync(

        Guid projectId,

        string owner,

        string repo,

        string gitRef,

        string githubAccessToken,

        string providerName,

        string? framework,

        DeployTargetConfig targetConfig,

        DeploymentFailureAnalysis failureAnalysis,

        Func<string, Task>? reportActivity,

        CancellationToken cancellationToken,

        DeploymentVerificationFixContext? verificationContext = null,

        DeployableUnit? unit = null);

}


