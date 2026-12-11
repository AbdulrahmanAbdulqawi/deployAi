namespace DeployAI.Api.Services;

/// <summary>Guards which file paths Claude is allowed to write during setup/fix generation - rejects path traversal and any extension outside an allowlist, so a generated file can't overwrite something unexpected.</summary>
internal static class GeneratedDeploymentFilePathRules
{
    /// <remarks>
    /// <c>.conf</c> earns its place from an incident rather than from tidiness: <c>nginx.conf</c> is
    /// the file that makes a compose app single-origin, the compose gate calls it Blocking when
    /// absent, and without the extension here <see cref="AnthropicMessageClient.ParseFilesResponse"/>
    /// dropped it — silently, because that filter has no way to report a refusal. The generator
    /// produced the file, the commit did not contain it, and the next scan reported the same
    /// Blocking finding with nothing anywhere explaining why. Only the template path could deliver
    /// it, since that path does not pass through these rules, which is what kept it hidden.
    /// <see cref="DeployAI.Tests.Services.GeneratedDeploymentFilePathRulesTests"/> now asserts the
    /// list against the gate rather than against a remembered set of extensions.
    /// </remarks>
    private static readonly string[] AllowedExtensions =
    [
        ".json", ".mjs", ".ts", ".tsx", ".js", ".jsx", ".cs", ".csproj", ".esproj",
        ".html", ".scss", ".css", ".conf", ".toml", ".sln", ".props", ".targets", ".xml",
        ".yaml", ".yml", ".razor", ".md", ".dockerignore"
    ];

    /// <summary>Whether a generated file's path is safe to write: no path traversal, and an allowlisted extension or a Dockerfile.</summary>
    internal static bool IsAllowedPath(string path)
    {
        var normalized = Normalize(path);
        if (normalized is null)
        {
            return false;
        }

        var fileName = Path.GetFileName(normalized);
        if (IsRailwayConfigAsCode(fileName))
        {
            return false;
        }

        if (IsDockerfileName(fileName))
        {
            return true;
        }

        return AllowedExtensions.Any(ext => normalized.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether DeployAt may delete the file at <paramref name="path"/>, given what it holds now: only a
    /// file named exactly <c>Dockerfile</c> that DeployAt generated -- carrying
    /// <see cref="DeployAI.Core.Deployments.Generation.GeneratedDockerfile.Marker"/>, or the old
    /// generators' unmarked output.
    /// </summary>
    /// <remarks>
    /// Plan item 2.15 gave DeployAt its first deletion in a user's repository: the Dockerfile it left
    /// behind when a build context moved. A deletion is the one write a user cannot see in the file
    /// afterwards, so the rule is narrower than <see cref="IsAllowedPath"/>: no other file name, and
    /// never a Dockerfile someone wrote, whatever the caller believes about it.
    /// </remarks>
    internal static bool IsAllowedDeletion(string path, string? currentContent)
    {
        var normalized = Normalize(path);
        if (string.IsNullOrEmpty(normalized) ||
            !string.Equals(Path.GetFileName(normalized), "Dockerfile", StringComparison.Ordinal))
        {
            return false;
        }

        return DeployAI.Core.Deployments.Generation.GeneratedDockerfile.Classify(currentContent) is
            DeployAI.Core.Deployments.Generation.DockerfileOwnership.DeployAt or
            DeployAI.Core.Deployments.Generation.DockerfileOwnership.DeployAtLegacy;
    }

    /// <summary>The branch prefix DeployAt opens worker-stage pull requests from (plan item 3.34).</summary>
    internal const string WorkerStagesBranchPrefix = "deployat/worker-stages-";

    /// <summary>The branch prefix DeployAt offers an update to its own Dockerfile from, where it may not
    /// commit to the deployed branch: a compose app, which builds the repository as it is.</summary>
    internal const string GeneratedDockerfileBranchPrefix = "deployat/dockerfile-";

    /// <summary>
    /// Whether DeployAt may commit a change to the Dockerfile at <paramref name="path"/> on
    /// <paramref name="branch"/> for a pull request into <paramref name="baseBranch"/>: only a
    /// Dockerfile, only on one of DeployAt's pull-request branches, and never on the branch it merges into.
    /// </summary>
    /// <remarks>
    /// Plan item 3.34. A Dockerfile without the marker is the user's, and DeployAt never commits it to
    /// their branch; its worker stages are offered as a pull request instead. Named per-app files such
    /// as <c>api.Dockerfile</c> are accepted here although <see cref="IsAllowedPath"/> does not know
    /// them: the user chose that name, DeployAt is only appending to the file they already build from.
    /// </remarks>
    internal static bool IsAllowedPullRequestDockerfileWrite(string path, string branch, string baseBranch)
    {
        var normalized = Normalize(path);
        if (string.IsNullOrEmpty(normalized) ||
            string.IsNullOrWhiteSpace(branch) ||
            string.Equals(branch, baseBranch, StringComparison.Ordinal) ||
            !(branch.StartsWith(WorkerStagesBranchPrefix, StringComparison.Ordinal) ||
              branch.StartsWith(GeneratedDockerfileBranchPrefix, StringComparison.Ordinal)))
        {
            return false;
        }

        var fileName = Path.GetFileName(normalized);
        return IsDockerfileName(fileName) ||
               fileName.EndsWith(".Dockerfile", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Normalize(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (normalized.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        return normalized;
    }

    /// <summary>
    /// Railway's config-as-code files. Railway no longer offers them to new services and stops
    /// reading them on 2027-01-01; the settings DeployAI used to commit in one (Dockerfile build,
    /// restart policy) now go through Railway's API. The setup agent had been told for months to
    /// "use railway.toml for Railway", so the refusal lives here rather than in a prompt. A file
    /// already in a user's repository is never deleted by this — DeployAI only stops writing one.
    /// </summary>
    private static bool IsRailwayConfigAsCode(string fileName) =>
        string.Equals(fileName, "railway.toml", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileName, "railway.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsDockerfileName(string fileName) =>
        string.Equals(fileName, "Dockerfile", StringComparison.OrdinalIgnoreCase) ||
        fileName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase);
}
