using DeployAI.Core.Deployments;

namespace DeployAI.Api.Services;

/// <summary>Chooses which <see cref="IDeploymentFileGenerator"/> implementation to use for a setup run.</summary>
public interface IDeploymentFileGeneratorSelector
{
    /// <summary>
    /// Selects a generator for this plan: by shape first, then by whether an Anthropic API key is
    /// configured. Nothing a user sets takes part.
    /// </summary>
    Task<DeploymentFileGeneratorSelection> SelectAsync(
        IReadOnlyList<DeploymentPlanPart> parts,
        Func<string, Task>? reportActivity);
}

/// <summary>The chosen generator and which mode it's running in ("graph", "ai" or "template").</summary>
public sealed record DeploymentFileGeneratorSelection(
    IDeploymentFileGenerator Generator,
    string Mode);

/// <summary>
/// Chooses between the Claude-powered generator and the built-in template generator: Claude when
/// an Anthropic API key is configured, the templates otherwise.
/// </summary>
/// <remarks>
/// <para>
/// Who writes the files is not a user decision (owner decision D-L, plan 4.26). It used to be a
/// per-project switch on the Troubleshoot page that read off on every device that had never touched
/// it, so with a key configured most setups still went to the templates because a checkbox nobody
/// had seen said so. An old client may still send its stored <c>useAi</c>; the request no longer
/// carries the field, so it is ignored.
/// </para>
/// <para>
/// A single-origin compose plan is decided before any of that, by shape. Its files are topology —
/// which services exist, what builds them, what the proxy routes where — and that is derived from
/// the repository, not written prose-first. Leaving it to the AI path is what let <c>nginx.conf</c>
/// vanish from a commit for its file extension without anything noticing; leaving it to the
/// templates is what kept the whole shape keyed to the literal framework name "angular".
/// </para>
/// </remarks>
public sealed class DeploymentFileGeneratorSelector : IDeploymentFileGeneratorSelector
{
    public const string AiMode = "ai";
    public const string TemplateMode = "template";
    public const string GraphMode = "graph";

    private readonly HybridDeploymentFileGenerator _hybridGenerator;
    private readonly TemplateDeploymentFileGenerator _templateGenerator;
    private readonly GraphComposeFileGenerator _graphGenerator;
    private readonly AnthropicMessageClient _anthropic;

    public DeploymentFileGeneratorSelector(
        HybridDeploymentFileGenerator hybridGenerator,
        TemplateDeploymentFileGenerator templateGenerator,
        GraphComposeFileGenerator graphGenerator,
        AnthropicMessageClient anthropic)
    {
        _hybridGenerator = hybridGenerator;
        _templateGenerator = templateGenerator;
        _graphGenerator = graphGenerator;
        _anthropic = anthropic;
    }

    public async Task<DeploymentFileGeneratorSelection> SelectAsync(
        IReadOnlyList<DeploymentPlanPart> parts,
        Func<string, Task>? reportActivity)
    {
        if (SplitOriginDetection.PlanUsesSingleOriginCompose(parts))
        {
            await ReportAsync(
                reportActivity,
                "Building the deployment from the repository's own structure.");
            return new DeploymentFileGeneratorSelection(_graphGenerator, GraphMode);
        }

        if (_anthropic.IsConfigured)
        {
            return new DeploymentFileGeneratorSelection(_hybridGenerator, AiMode);
        }

        await ReportAsync(reportActivity, "Writing the deployment files from DeployAt's built-in templates.");
        return new DeploymentFileGeneratorSelection(_templateGenerator, TemplateMode);
    }

    private static Task ReportAsync(Func<string, Task>? reportActivity, string message) =>
        reportActivity is null ? Task.CompletedTask : reportActivity(message);
}
