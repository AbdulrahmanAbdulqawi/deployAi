using System.Text;
using DeployAI.Api.Services.DeploymentTemplates;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services;

/// <summary>
/// Drives a Claude tool-use loop to fix a failed deployment target or verification check: preloads
/// relevant repo files and templates as context, lets Claude read/write files and (optionally) run
/// build commands via <see cref="IFixBuildWorkspaceService"/> to validate its own fix, then returns
/// the final file changes.
/// </summary>
public sealed class ClaudeDeploymentFixGenerator : IDeploymentFixGenerator
{
    private const int MaxPreloadedFiles = 12;
    private const int MaxPreloadedFileChars = 8_000;

    private readonly AnthropicMessageClient _anthropic;
    private readonly IGitHubService _gitHubService;
    private readonly IFixBuildWorkspaceService _buildWorkspace;
    private readonly DeploymentTemplateResolver _templateResolver;
    private readonly FixBuildOptions _fixBuildOptions;
    private readonly DeployAIDbContext _db;
    private readonly AnthropicOptions _options;

    public ClaudeDeploymentFixGenerator(
        AnthropicMessageClient anthropic,
        IGitHubService gitHubService,
        IFixBuildWorkspaceService buildWorkspace,
        DeploymentTemplateResolver templateResolver,
        IOptions<FixBuildOptions> fixBuildOptions,
        DeployAIDbContext db,
        IOptions<AnthropicOptions> options)
    {
        _anthropic = anthropic;
        _gitHubService = gitHubService;
        _buildWorkspace = buildWorkspace;
        _templateResolver = templateResolver;
        _fixBuildOptions = fixBuildOptions.Value;
        _db = db;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<GeneratedDeploymentFile>> GenerateFixFilesAsync(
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
        DeployableUnit? unit = null)
    {
        if (!_anthropic.IsConfigured)
        {
            throw new DeployAIException(
                "claude_not_configured",
                "Anthropic API key is not configured. Add Anthropic:ApiKey to fix build errors with Claude.");
        }

        var repoRef = new GitHubRepoRef(githubAccessToken, owner, repo, gitRef);
        var allowAgentBuilds = verificationContext is null && _fixBuildOptions.AllowAgentBuildCommands;
        var verifyOnSubmit = verificationContext is null && _fixBuildOptions.VerifyOnSubmitLocally;

        await ReportAsync(reportActivity, "Preparing fix workspace…");
        await using var buildSession = await _buildWorkspace.CreateSessionAsync(
            githubAccessToken,
            owner,
            repo,
            gitRef,
            providerName,
            targetConfig,
            framework,
            failureAnalysis,
            cancellationToken,
            unit);

        var memory = _options.MemoryEnabled ? new AgentMemoryToolHandler(_db, projectId) : null;
        var toolExecutor = new ClaudeFixToolExecutor(
            buildSession,
            _anthropic.FixMaxCommands,
            allowAgentBuilds,
            reportActivity,
            memory);

        var repoContext = await BuildRepoContextAsync(repoRef, targetConfig, failureAnalysis, cancellationToken);
        var referenceTemplates = ResolveFixReferenceTemplates(providerName, framework, targetConfig, failureAnalysis);

        var prompt = verificationContext is not null
            ? ClaudeDeploymentPrompts.BuildVerificationFixPrompt(
                owner,
                repo,
                gitRef,
                providerName,
                framework,
                failureAnalysis,
                verificationContext,
                targetConfig,
                repoContext,
                referenceTemplates)
            : ClaudeDeploymentPrompts.BuildFixPrompt(
                owner,
                repo,
                gitRef,
                providerName,
                framework,
                failureAnalysis,
                repoContext,
                referenceTemplates,
                buildSession.VerificationPlan,
                allowAgentBuilds,
                includeMemoryTool: memory is not null);

        await ReportAsync(reportActivity, verificationContext is not null
            ? "Starting Claude verification fix agent…"
            : "Starting Claude fix agent…");

        var tools = ClaudeDeploymentAgentTools.FixAgentTools(allowAgentBuilds, includeMemory: memory is not null);

        var responseText = await _anthropic.RunAgentWithToolsAsync(
            prompt,
            tools,
            (toolName, input, ct) => toolExecutor.ExecuteAsync(toolName, input, ct),
            _anthropic.FixAgentMaxTurns,
            cancellationToken,
            reportActivity,
            ClaudeDeploymentAgentTools.SubmitFilesToolName,
            _anthropic.FixForceSubmitAfterToolCalls,
            () => toolExecutor.CanProactiveSubmit);

        await ReportAsync(reportActivity, "Parsing Claude fix files…");

        var changedFiles = ResolveChangedFiles(toolExecutor, responseText);
        if (changedFiles.Count == 0)
        {
            throw new DeployAIException("fix_generation_failed", "Claude returned an empty or invalid fix.");
        }

        GeneratedDeploymentFileValidator.ValidateOrThrow(changedFiles);

        if (verifyOnSubmit)
        {
            await ReportAsync(reportActivity, "Running final local build verification…");
            var gateResult = await buildSession.RunBuildAsync(changedFiles, cancellationToken);

            if (!gateResult.Succeeded)
            {
                throw new DeployAIException(
                    "fix_generation_failed",
                    $"Claude's fix did not pass a local build verification. Build output:{Environment.NewLine}{gateResult.Output}");
            }

            await ReportAsync(reportActivity, gateResult.Verified
                ? $"Build verification passed ({changedFiles.Count} file(s))."
                : gateResult.Output);
        }

        if (memory is not null)
        {
            var fileList = string.Join(", ", changedFiles.Select(f => f.Path));
            await memory.AppendHistoryAsync(
                $"Fixed {failureAnalysis.Category} failure on {providerName} ({fileList}).",
                cancellationToken);
        }

        return changedFiles
            .Select(file => new GeneratedDeploymentFile(file.Path, file.Content))
            .ToArray();
    }

    /// <summary>
    /// The authoritative set of files to commit is what Claude wrote via write_file. As a fallback
    /// (e.g. the agent submitted files without using write_file), parse the submission payload.
    /// </summary>
    private static IReadOnlyList<(string Path, string Content)> ResolveChangedFiles(
        ClaudeFixToolExecutor toolExecutor,
        string responseText)
    {
        var changed = toolExecutor.ChangedFiles
            .Where(file => GeneratedDeploymentFilePathRules.IsAllowedPath(file.Path))
            .ToArray();
        if (changed.Length > 0)
        {
            return changed;
        }

        return AnthropicJsonFileParser.ParseFilesResponse(
            responseText,
            GeneratedDeploymentFilePathRules.IsAllowedPath);
    }

    private IReadOnlyList<ResolvedDeploymentTemplate> ResolveFixReferenceTemplates(
        string providerName,
        string? framework,
        DeployTargetConfig targetConfig,
        DeploymentFailureAnalysis failureAnalysis)
    {
        if (failureAnalysis.Category != DeploymentFailureCategory.CodeBuild)
        {
            return [];
        }

        var parts = DeploymentFixPlanBuilder.BuildSyntheticSplitOriginParts(providerName, framework, targetConfig);
        if (parts.Count == 0)
        {
            return [];
        }

        return _templateResolver.ResolveForSplitOriginFix(parts, failureAnalysis.ReferencedFiles);
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    private async Task<string?> BuildRepoContextAsync(
        GitHubRepoRef repoRef,
        DeployTargetConfig targetConfig,
        DeploymentFailureAnalysis failureAnalysis,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();

        var treeListing = await TryListRootAsync(repoRef, targetConfig, cancellationToken);
        if (!string.IsNullOrWhiteSpace(treeListing))
        {
            builder.AppendLine("### Repository layout (root)");
            builder.AppendLine("```");
            builder.AppendLine(treeListing.TrimEnd());
            builder.AppendLine("```");
            builder.AppendLine();
        }

        var referencedFiles = failureAnalysis.ReferencedFiles
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxPreloadedFiles)
            .ToArray();

        if (referencedFiles.Length > 0)
        {
            var contents = await Task.WhenAll(referencedFiles.Select(path =>
                TryReadFileAsync(repoRef, path, cancellationToken)));

            var appendedAny = false;
            for (var i = 0; i < referencedFiles.Length; i++)
            {
                var content = contents[i];
                if (content is null)
                {
                    continue;
                }

                if (!appendedAny)
                {
                    builder.AppendLine("### Preloaded files referenced by the errors");
                    builder.AppendLine(
                        "These files are already included below — do NOT call github_read_file for them again unless you need a newer version.");
                    builder.AppendLine();
                    appendedAny = true;
                }

                builder.AppendLine($"#### {referencedFiles[i]}");
                builder.AppendLine("```");
                builder.AppendLine(content.TrimEnd());
                builder.AppendLine("```");
                builder.AppendLine();
            }
        }

        return builder.Length == 0 ? null : builder.ToString().TrimEnd();
    }

    private async Task<string?> TryListRootAsync(
        GitHubRepoRef repoRef,
        DeployTargetConfig targetConfig,
        CancellationToken cancellationToken)
    {
        try
        {
            var rootDirectory = targetConfig.RootDirectory ?? targetConfig.ServiceDirectory;
            var normalizedRoot = string.IsNullOrWhiteSpace(rootDirectory)
                ? null
                : rootDirectory.Trim().Trim('/');

            var entries = await _gitHubService.ListContentsAsync(
                repoRef.AccessToken,
                repoRef.Owner,
                repoRef.Repo,
                normalizedRoot,
                repoRef.GitRef,
                cancellationToken);

            if (entries.Count == 0)
            {
                return null;
            }

            var builder = new StringBuilder();
            foreach (var entry in entries.Take(100))
            {
                builder.AppendLine($"- [{entry.Type}] {entry.Path}");
            }

            return builder.ToString();
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> TryReadFileAsync(
        GitHubRepoRef repoRef,
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            var content = await _gitHubService.GetFileContentAsync(
                repoRef.AccessToken,
                repoRef.Owner,
                repoRef.Repo,
                path,
                repoRef.GitRef,
                cancellationToken);

            if (string.IsNullOrEmpty(content) || content.Contains('\0', StringComparison.Ordinal))
            {
                return null;
            }

            return content.Length > MaxPreloadedFileChars
                ? content[..MaxPreloadedFileChars] +
                  $"\n\n... truncated ({content.Length - MaxPreloadedFileChars} additional characters not shown)"
                : content;
        }
        catch
        {
            return null;
        }
    }

    private static Task ReportAsync(Func<string, Task>? reportActivity, string message) =>
        reportActivity is null ? Task.CompletedTask : reportActivity(message);
}
