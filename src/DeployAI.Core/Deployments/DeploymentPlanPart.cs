namespace DeployAI.Core.Deployments;

/// <summary>
/// One piece of a <see cref="DeploymentPlan"/> - a website, server, or database - with its
/// suggested provider and build config. The same shape is reused for both classified plans and the
/// deploy target configs actually persisted (see <see cref="DeployTargetConfig.FromProfile"/>).
/// <remarks>
/// <c>ComposeFileLocation</c> is the app's shape, set where the shape is decided: the scan's plan kind
/// before creation, the stored compose target after. A part that carries it is served by that one
/// compose resource; nothing else makes a plan compose, however compose-like its frameworks look.
/// </remarks>
/// </summary>
public sealed record DeploymentPlanPart(
    string Role,
    string ProviderName,
    string? RootDirectory = null,
    string? ServiceDirectory = null,
    string? BuildCommand = null,
    string? InstallCommand = null,
    string? StartCommand = null,
    string? OutputDirectory = null,
    string? Framework = null,
    string? DockerfilePath = null,
    string? DatabaseEngine = null,
    string? ComposeFileLocation = null);
