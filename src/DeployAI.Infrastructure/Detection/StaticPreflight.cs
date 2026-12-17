using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Explicit;

namespace DeployAI.Infrastructure.Detection;

/// <summary>What a preflight check found: a path the build needs that is missing, or one it could not check.</summary>
public enum PreflightOutcome
{
    /// <summary>The snapshot's listing was complete there, and the path is not in it.</summary>
    Missing,

    /// <summary>The listing could not see the region the path is in, or the file could not be read.</summary>
    CouldNotCheck,
}

/// <summary>One thing the build needs that the snapshot does not show.</summary>
/// <param name="Outcome">Missing, or could not be checked — never the same answer (the absence rule).</param>
/// <param name="Path">The repository path the build needs.</param>
/// <param name="Message">What is wrong, in words a user can read, without the "Preflight" prefix.</param>
/// <param name="Severity">
/// Whether the deploy is certain to fail on it (owner decision D-I). Only a <see cref="PreflightOutcome.Missing"/>
/// finding can be, and only where the check names something the build or start cannot get past; a
/// could-not-check is never certain of anything.
/// </param>
public sealed record PreflightFinding(
    PreflightOutcome Outcome, string Path, string Message, PreflightSeverity Severity = PreflightSeverity.Warning);

/// <summary>
/// The cheap preflight of doc 14 §5 Phase 1 item 7 (plan item 1.26): before the provider builds, check
/// in the snapshot at the pinned commit that the build context, the entry project, the Dockerfile and
/// every file a user's Dockerfile COPYs exist where the build will look for them. Pure: reads only the
/// snapshot. A full Docker-build preflight waits for Phase 7.
/// </summary>
/// <remarks>
/// D12: <c>apps/api/Dockerfile</c> with <c>COPY apps/api/package.json ./</c>, built from <c>apps/api</c>,
/// failed on a path that is not there, and the first the user heard of it was the provider's build log
/// minutes later. Every one of those failures was visible in the repository before the build started.
/// Every finding here is a <see cref="PreflightSeverity.Warning"/> under owner decision D-I (plan item
/// 4.33), deliberately, even "the Dockerfile does not exist". Each is only as certain as the path it
/// checks, and the context and Dockerfile are resolved here the way DeployAt believes Coolify resolves
/// <c>base_directory</c> + <c>dockerfile_location</c> — unverified against a live Coolify. When 4.33
/// first made these certain, nine existing deploy tests stopped deploying, because their repositories
/// did not hold the Dockerfile at the resolved path: test fixtures, but exactly what a mis-resolved path
/// would look like. As a warning that costs a misleading line; as a block it refuses a deploy that works.
/// Promote them once the resolution is verified live. A COPY source read
/// without ARG values, globs or a <c>.dockerignore</c>, and a missing entry project the build may not
/// read, stay warnings regardless.
/// </remarks>
public static class StaticPreflight
{
    /// <summary>
    /// What <paramref name="unit"/>'s build needs that the snapshot does not show. Empty when everything
    /// it checks is present.
    /// </summary>
    /// <param name="snapshot">The repository at the commit being built.</param>
    /// <param name="unit">The unit the target deploys.</param>
    /// <param name="effectiveContext">The directory the provider builds from, as a repository path.</param>
    /// <param name="effectiveDockerfilePath">
    /// The Dockerfile the provider builds, as a repository path; <c>null</c> when the build is not a
    /// Dockerfile build.
    /// </param>
    public static IReadOnlyList<PreflightFinding> Check(
        RepositorySnapshot snapshot, DeployableUnit unit, string effectiveContext, string? effectiveDockerfilePath)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(unit);

        var findings = new List<PreflightFinding>();
        var context = RepositoryPath.Normalize(effectiveContext);
        if (context is null)
        {
            findings.Add(new(PreflightOutcome.Missing, effectiveContext,
                $"the build context {effectiveContext} leaves the repository; the build cannot start."));
            CheckManifest(snapshot, unit, findings);
            return findings;
        }

        switch (ExplicitConfig.Presence(snapshot, context))
        {
            case PathPresence.Missing:
                findings.Add(new(PreflightOutcome.Missing, context,
                    $"the build context {context} does not exist at this commit; the build cannot start."));
                CheckManifest(snapshot, unit, findings);
                return findings;
            case PathPresence.CouldNotLook:
                // Everything below would be checked inside a region the listing could not see; one line
                // saying so beats a could-not-check per file.
                findings.Add(new(PreflightOutcome.CouldNotCheck, context, Unseen(snapshot, context)));
                CheckManifest(snapshot, unit, findings);
                return findings;
        }

        CheckManifest(snapshot, unit, findings);

        if (effectiveDockerfilePath is null)
            return findings;

        var dockerfile = RepositoryPath.Normalize(effectiveDockerfilePath);
        if (dockerfile is null || dockerfile.Length == 0)
        {
            findings.Add(new(PreflightOutcome.Missing, effectiveDockerfilePath,
                $"the Dockerfile {effectiveDockerfilePath} is not a file in the repository; the build cannot start."));
            return findings;
        }

        switch (ExplicitConfig.Presence(snapshot, dockerfile))
        {
            case PathPresence.Missing:
                findings.Add(new(PreflightOutcome.Missing, dockerfile,
                    $"{dockerfile} does not exist at this commit, so there is no Dockerfile to build; the build will fail."));
                return findings;
            case PathPresence.CouldNotLook:
                findings.Add(new(PreflightOutcome.CouldNotCheck, dockerfile, Unseen(snapshot, dockerfile)));
                return findings;
        }

        // DeployAt wrote its own Dockerfile against this context; only a user's is COPY-checked.
        if (unit.Build.Builder.Value == Builder.OwnedDockerfile)
            return findings;

        if (!snapshot.TryReadText(dockerfile, out var text))
        {
            findings.Add(new(PreflightOutcome.CouldNotCheck, dockerfile,
                $"{ExplicitConfig.NotReadReason(snapshot, dockerfile)}, so the files it copies were not checked"));
            return findings;
        }

        if (GeneratedDockerfile.Classify(text) != DockerfileOwnership.User)
            return findings;

        CheckCopies(snapshot, dockerfile, context, text, findings);
        return findings;
    }

    private static void CheckManifest(RepositorySnapshot snapshot, DeployableUnit unit, List<PreflightFinding> findings)
    {
        if (RepositoryPath.Normalize(unit.ManifestPath) is not { Length: > 0 } manifest)
            return;

        switch (ExplicitConfig.Presence(snapshot, manifest))
        {
            case PathPresence.Missing:
                findings.Add(new(PreflightOutcome.Missing, manifest,
                    $"{manifest}, the project this target builds, does not exist at this commit; the build will fail."));
                break;
            case PathPresence.CouldNotLook:
                findings.Add(new(PreflightOutcome.CouldNotCheck, manifest, Unseen(snapshot, manifest)));
                break;
        }
    }

    private static void CheckCopies(
        RepositorySnapshot snapshot, string dockerfile, string context, string text, List<PreflightFinding> findings)
    {
        var label = ContextLabel(context);
        foreach (var source in DockerfileEvidenceReader.ReadCopies(text).Sources)
        {
            var resolved = ExplicitConfig.Resolve(context, source, context);
            if (resolved is null)
            {
                findings.Add(new(PreflightOutcome.Missing, source,
                    $"{dockerfile} copies {source}, which is outside its build context {label}; the build will fail on that COPY."));
                continue;
            }

            switch (DockerfileEvidenceReader.SourcePresence(snapshot, resolved, context))
            {
                case PathPresence.Missing:
                    findings.Add(new(PreflightOutcome.Missing, resolved,
                        $"{dockerfile} copies {source}, which is not in its build context {label}; the build will fail on that COPY."));
                    break;
                case PathPresence.CouldNotLook:
                    findings.Add(new(PreflightOutcome.CouldNotCheck, resolved,
                        $"{dockerfile} copies {source}, and {Unseen(snapshot, resolved)}"));
                    break;
            }
        }
    }

    private static string Unseen(RepositorySnapshot snapshot, string path) =>
        $"the repository listing could not see inside {ExplicitConfig.UnseenRegion(snapshot, path)}";

    private static string ContextLabel(string context) =>
        context.Length == 0 ? "(the repository root)" : context;
}
