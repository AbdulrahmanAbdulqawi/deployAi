namespace DeployAI.Api.Services;

/// <summary>The resolved commands a fix-generation build sandbox should run to install and build a target, to validate a Claude-generated fix before submitting it.</summary>
public sealed record FixBuildPlan(
    string WorkingDirectory,
    string? InstallCommand,
    string BuildCommand);

/// <summary>The outcome of running a <see cref="FixBuildPlan"/> in the sandbox.</summary>
public sealed record FixBuildResult(
    bool Succeeded,
    int ExitCode,
    string Output)
{
    /// <summary>
    /// Whether a build actually ran. <c>false</c> when DeployAt could not tell how to build the app, so
    /// the fix passes the gate unverified and <see cref="Output"/> says so — "passed" and "not checked"
    /// are different answers, and only the first may be reported as a passing build.
    /// </summary>
    public bool Verified { get; init; } = true;
}
