using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services;

/// <summary>Whether a shape change did anything.</summary>
public enum ShapeChangeOutcome
{
    /// <summary>The project now has the asked-for shape.</summary>
    Changed,

    /// <summary>The project already had it; nothing was touched.</summary>
    Unchanged
}

/// <summary>
/// What a shape change did, in plain words for Settings.
/// </summary>
/// <param name="Outcome">Whether anything changed.</param>
/// <param name="PlanKind">The project's shape now, as a <c>DeploymentPlanKindValues</c> string.</param>
/// <param name="Changes">What DeployAt changed.</param>
/// <param name="StillNeedsYou">What is left for the user, and where they do it.</param>
public sealed record ShapeChangeResult(
    ShapeChangeOutcome Outcome,
    string PlanKind,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> StillNeedsYou);

/// <summary>
/// Turns a Coolify compose app into a site and an API on two applications, and back (plan item 4.17,
/// D-M): the only way to change the shape detection picked, behind Settings' "Change how this deploys".
/// </summary>
public interface IProjectShapeService
{
    /// <summary>
    /// Changes the project to <paramref name="planKind"/> (<c>coolify-fullstack</c> or <c>coolify-compose</c>).
    /// Throws a <c>DeployAIException</c> with a plain reason when the project cannot take that shape.
    /// </summary>
    Task<ShapeChangeResult> ChangeAsync(Guid projectId, Guid userId, string planKind, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the Coolify applications a shape change left unused whose removal the user approved, and
    /// returns one line per removal for the deploy log. Runs on every deploy; deletes nothing unapproved.
    /// </summary>
    Task<IReadOnlyList<string>> ApplyApprovedRemovalsAsync(Project project, CancellationToken cancellationToken);
}

/// <inheritdoc />
/// <remarks>
/// <para>
/// The shape is stored once, as the compose marker on the targets (plan item 4.18): one target with
/// <c>composeFileLocation</c> is one compose app, a website and a server target without it are two apps.
/// Readiness, setup, the generator selector and file ownership all read that, so this writes nothing else.
/// </para>
/// <para>
/// No Coolify application is ever deleted here. Going to two apps keeps the compose application as the
/// site's (it keeps its domain); going back to one leaves the API's application in place and proposes its
/// removal, which a deploy carries out only after the user approves it in Settings, Removals (DD-7).
/// </para>
/// </remarks>
public sealed class ProjectShapeService(
    DeployAIDbContext db,
    IProviderFactory providers,
    IProviderCredentialTokenService tokens,
    IRemovalConsentService consent,
    TimeProvider clock) : IProjectShapeService
{
    /// <summary>What the API's application is named after, beside the site's (<c>{site}-api</c>).</summary>
    private const string ApiServiceName = "api";

    /// <inheritdoc />
    public async Task<ShapeChangeResult> ChangeAsync(Guid projectId, Guid userId, string planKind, CancellationToken cancellationToken)
    {
        if (!DeploymentPlanKindValues.TryParse(planKind, out var kind)
            || kind is not (DeploymentPlanKind.CoolifyFullStack or DeploymentPlanKind.CoolifyCompose))
        {
            throw new DeployAIException(
                "invalid_shape",
                "A site and its API run either as one compose app or as two apps; DeployAt cannot switch to anything else.");
        }

        var project = await db.Projects
            .Include(p => p.DeployTargets)
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken)
            ?? throw new DeployAIException("not_found", "We couldn't find that app.");

        return kind == DeploymentPlanKind.CoolifyFullStack
            ? await ToTwoAppsAsync(project, userId, cancellationToken)
            : await ToComposeAsync(project, cancellationToken);
    }

    private async Task<ShapeChangeResult> ToTwoAppsAsync(Project project, Guid userId, CancellationToken cancellationToken)
    {
        var live = LiveSiteAndApiTargets(project);
        var composes = live.Where(t => t.Config.IsComposeTarget).ToList();
        if (composes.Count == 0)
        {
            if (HasPlainPair(live))
            {
                return Unchanged(DeploymentPlanKindValues.CoolifyFullStack, "Your site and API already run as two apps.");
            }

            throw NotSwitchable();
        }

        if (composes.Count > 1 || live.Count > 1)
        {
            throw NotSwitchable();
        }

        var (site, siteConfig) = composes[0];
        var apiSource = siteConfig.ComposeServerDirectory ?? siteConfig.ComposeServerRootDirectory;
        if (apiSource is null)
        {
            // Recorded when the compose app was made (or repaired); without it the API's application
            // would be built from a guess, which is what plan item 1.45 removed.
            throw new DeployAIException(
                "shape_api_unknown",
                "DeployAt has not recorded where the API lives in this repository, so it cannot give the API an app of its own. Nothing was changed.");
        }

        var apiRoot = siteConfig.ComposeServerRootDirectory ?? siteConfig.ComposeServerDirectory;
        var credential = await db.ProviderCredentials
            .FirstOrDefaultAsync(c => c.Id == site.CredentialId && c.UserId == userId, cancellationToken)
            ?? throw new DeployAIException(
                "shape_connection_missing",
                "This app's Coolify connection is missing, so DeployAt cannot create the API's application. Nothing was changed.");
        if (providers.GetProvider(ProviderNameValues.Coolify) is not IProviderApplicationBeside beside)
        {
            throw new DeployAIException("shape_not_supported", "This Coolify connection cannot create an application beside another one.");
        }

        var created = await beside.CreateBesideAsync(
            new ProviderCredentials(await tokens.GetTokenAsync(credential, cancellationToken)),
            site.ProviderProjectId,
            new BesideApplicationRequest(ApiServiceName, siteConfig.ComposeServerFramework, apiRoot),
            cancellationToken);
        if (string.Equals(created.ApplicationId, site.ProviderProjectId, StringComparison.Ordinal))
        {
            throw new DeployAIException(
                "shape_same_application",
                "Coolify gave the API the site's own application, so DeployAt did not record two apps. Nothing was changed.");
        }

        var now = clock.GetUtcNow();
        var apiConfig = new DeployTargetConfig
        {
            Role = DeploymentPartRoles.Server,
            RootDirectory = apiRoot,
            ServiceDirectory = siteConfig.ComposeServerDirectory ?? apiRoot,
            Framework = siteConfig.ComposeServerFramework
        };

        // The application may be one an earlier switch made and a later one left behind; its old target
        // comes back rather than a second one beside it, so its deploy history reads as one app's.
        // (Soft-removed targets are hidden by the query filter, so they are asked for apart.)
        var api = (await db.DeployTargets.IgnoreQueryFilters()
                .Where(t => t.ProjectId == project.Id && t.RemovedAt != null && t.ProviderProjectId == created.ApplicationId)
                .ToListAsync(cancellationToken))
            .FirstOrDefault(t => string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase));
        if (api is null)
        {
            api = new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                ProviderName = ProviderNameValues.Coolify,
                CredentialId = site.CredentialId,
                ProviderProjectId = created.ApplicationId,
                EnvironmentId = site.EnvironmentId,
                CreatedAt = now
            };
            db.DeployTargets.Add(api);
        }

        // On DeployAt's servers the API app is this user's from here on (plan item 6.1).
        await Platform.PlatformOwnership.RecordIfPlatformAsync(db, site.CredentialId, created.ApplicationId, cancellationToken);
        api.RemovedAt = null;
        api.ConfigJson = apiConfig.ToJson();
        api.CoolifyProjectUuid = created.ProjectUuid ?? site.CoolifyProjectUuid;
        api.CoolifyEnvironmentUuid = created.EnvironmentUuid ?? site.CoolifyEnvironmentUuid;
        api.CoolifyServerUuid = created.ServerUuid ?? site.CoolifyServerUuid;
        api.CoolifyDestinationUuid = created.DestinationUuid ?? site.CoolifyDestinationUuid;

        siteConfig.ComposeFileLocation = null;
        siteConfig.DomainServiceName = null;
        siteConfig.ComposeServerDirectory = null;
        siteConfig.ComposeServerRootDirectory = null;
        siteConfig.ComposeServerFramework = null;
        // The wizard's build pack from creation. Left as dockercompose, it is the only thing on the site
        // that still says compose, and the shape repair reads it (plan item 4.19).
        siteConfig.AdditionalProperties?.Remove("coolifyBuildPack");
        site.ConfigJson = siteConfig.ToJson();
        project.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        await WithdrawRemovalsOfAsync(project.Id, created.ApplicationId, cancellationToken);

        var changes = new List<string>
        {
            created.Reused
                ? $"Your site and API now run as two apps on Coolify. The site stays on its application ({site.ProviderProjectId}) and the API is back on the application it had before ({created.ApplicationId}), in the same Coolify project and server."
                : $"Your site and API now run as two apps on Coolify. The site stays on its application ({site.ProviderProjectId}) and the API has a new application of its own ({created.ApplicationId}), in the same Coolify project and server.",
            "The site keeps its domain. The API gets an address Coolify generates, and DeployAt tells the site that address when it deploys.",
            $"Your {ComposeGenerator.ComposeFileName} stays in your repository; nothing deploys from it now."
        };
        var stillNeedsYou = new List<string>
        {
            "Two apps need different files in your repository than one compose app: a Dockerfile for each and the API address the site calls. Publish lists them and asks once before adding them.",
            "Nothing changes on Coolify until you publish: the compose app keeps serving your site and API until then."
        };
        return new ShapeChangeResult(ShapeChangeOutcome.Changed, DeploymentPlanKindValues.CoolifyFullStack, changes, stillNeedsYou);
    }

    private async Task<ShapeChangeResult> ToComposeAsync(Project project, CancellationToken cancellationToken)
    {
        var live = LiveSiteAndApiTargets(project);
        if (live.Count == 1 && live[0].Config.IsComposeTarget)
        {
            return Unchanged(DeploymentPlanKindValues.CoolifyCompose, "Your site and API already run as one app.");
        }

        if (live.Count != 2 || !HasPlainPair(live))
        {
            throw NotSwitchable();
        }

        var site = live.Single(t => ProjectShapeRepair.IsRole(t.Config, DeploymentPartRoles.Website));
        var api = live.Single(t => ProjectShapeRepair.IsRole(t.Config, DeploymentPartRoles.Server));
        var now = clock.GetUtcNow();

        ProjectShapeRepair.FoldIntoCompose(site.Target, site.Config, api.Target, api.Config, now);
        project.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        var separateApplication = !string.Equals(api.Target.ProviderProjectId, site.Target.ProviderProjectId, StringComparison.Ordinal);
        if (separateApplication)
        {
            await consent.SyncAsync(project.Id, RemovalKind.Application, api.Target.Id,
                [Candidate(api.Target, RemovalReason(api.Target.ProviderProjectId))], cancellationToken);
        }

        var changes = new List<string>
        {
            $"Your site and API now run as one app on Coolify, built from {ComposeGenerator.ComposeFileName} on the site's application ({site.Target.ProviderProjectId}). The API is no longer deployed on its own; its past deploys stay in Activity."
        };
        var stillNeedsYou = new List<string>
        {
            $"One compose app needs {ComposeGenerator.ComposeFileName} in your repository. Publish lists it and asks once before adding it."
        };
        if (separateApplication)
        {
            stillNeedsYou.Add(
                $"The API's own Coolify application ({api.Target.ProviderProjectId}) is still there and still running. DeployAt proposes removing it in Settings, Removals; nothing is deleted until you approve it there.");
        }

        return new ShapeChangeResult(ShapeChangeOutcome.Changed, DeploymentPlanKindValues.CoolifyCompose, changes, stillNeedsYou);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ApplyApprovedRemovalsAsync(Project project, CancellationToken cancellationToken)
    {
        // Soft-removed targets are hidden by the query filter, and they are exactly the ones asked about here.
        var targets = await db.DeployTargets.IgnoreQueryFilters().Where(t => t.ProjectId == project.Id).ToListAsync(cancellationToken);
        var removed = targets.Where(t => t.RemovedAt is not null).ToDictionary(t => t.Id);
        if (removed.Count == 0)
        {
            return [];
        }

        var removedIds = removed.Keys.ToList();
        var open = await db.RemovalProposals
            .Where(r => r.ProjectId == project.Id
                        && r.Kind == RemovalKindValues.Application
                        && r.DeployTargetId != null
                        && removedIds.Contains(r.DeployTargetId.Value)
                        && (r.Status == RemovalStatusValues.Proposed || r.Status == RemovalStatusValues.Approved))
            .ToListAsync(cancellationToken);
        if (open.Count == 0)
        {
            return [];
        }

        var inUse = targets
            .Where(t => t.RemovedAt is null)
            .Select(t => t.ProviderProjectId)
            .ToHashSet(StringComparer.Ordinal);
        var lines = new List<string>();
        foreach (var scope in open.GroupBy(r => r.DeployTargetId!.Value))
        {
            var target = removed[scope.Key];
            // Synced against what is true now, immediately before the approvals are read: an application a
            // live target uses again is no longer an unused one, and its approval must not reach it.
            var stillUnused = !inUse.Contains(target.ProviderProjectId);
            await consent.SyncAsync(project.Id, RemovalKind.Application, target.Id,
                stillUnused ? [Candidate(target, scope.First().Reason)] : [],
                cancellationToken);
            if (!stillUnused)
            {
                continue;
            }

            foreach (var approved in await consent.ApprovedAsync(project.Id, RemovalKind.Application, target.Id, cancellationToken))
            {
                lines.Add(await RemoveAsync(target, approved, cancellationToken));
            }
        }

        return lines;
    }

    private async Task<string> RemoveAsync(DeployTarget target, RemovalProposal approved, CancellationToken cancellationToken)
    {
        string? failure;
        try
        {
            var credential = await db.ProviderCredentials.FirstOrDefaultAsync(c => c.Id == target.CredentialId, cancellationToken);
            if (credential is null)
            {
                failure = "its Coolify connection is missing";
            }
            else if (providers.GetProvider(ProviderNameValues.Coolify) is not IProviderReconcileApply applier)
            {
                failure = "this Coolify connection cannot remove applications";
            }
            else
            {
                var result = await applier.ApplyAsync(
                    new ProviderCredentials(await tokens.GetTokenAsync(credential, cancellationToken)),
                    new ReconcilePlan([new ReconcileAction.DeleteApplication(ApiServiceName, approved.Subject, approved.Reason, RequiresConsent: false)]),
                    cancellationToken);
                var outcome = result.Outcomes.FirstOrDefault();
                failure = outcome?.Status is ReconcileActionStatus.Applied or ReconcileActionStatus.Unchanged
                    ? null
                    : outcome?.Reason ?? "Coolify did not say what happened";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            failure = ex.Message;
        }

        if (failure is null)
        {
            const string done = "Removed the API's old Coolify application, as you approved; its volumes were kept.";
            await consent.RecordOutcomeAsync(approved.Id, applied: true, done, cancellationToken);
            return $"DeployAt removed the API's old Coolify application ({approved.Subject}), as you approved in Settings, Removals. Its volumes were kept.";
        }

        await consent.RecordOutcomeAsync(approved.Id, applied: false, failure, cancellationToken);
        return $"DeployAt could not remove the API's old Coolify application ({approved.Subject}): {failure.TrimEnd('.')}. It stays in Settings, Removals and is proposed again.";
    }

    /// <summary>Withdraws any open removal of <paramref name="applicationId"/> a shape change proposed: a live target uses it again.</summary>
    private async Task WithdrawRemovalsOfAsync(Guid projectId, string applicationId, CancellationToken cancellationToken)
    {
        var scopes = await db.RemovalProposals
            .Where(r => r.ProjectId == projectId
                        && r.Kind == RemovalKindValues.Application
                        && r.DeployTargetId != null
                        && r.Subject == applicationId
                        && (r.Status == RemovalStatusValues.Proposed || r.Status == RemovalStatusValues.Approved))
            .Select(r => r.DeployTargetId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);
        foreach (var scope in scopes)
        {
            await consent.SyncAsync(projectId, RemovalKind.Application, scope, [], cancellationToken);
        }
    }

    // Target-scoped, to the soft-removed API target: the project-wide application scope belongs to the
    // app-model reconcile, whose every sync withdraws what its own plan does not show. A soft-removed
    // target is never deleted (D-G), so its rows are not cascaded away either.
    private static RemovalCandidate Candidate(DeployTarget apiTarget, string reason) =>
        new(RemovalKind.Application, apiTarget.Id, apiTarget.ServiceId, apiTarget.ProviderProjectId, reason);

    private static string RemovalReason(string applicationId) =>
        $"Your site and API now run as one compose app, so the API's own Coolify application ({applicationId}) is no longer used. Removing it deletes that application and its container (its volumes are kept).";

    /// <summary>The live Coolify targets that are a site or an API, with their parsed config.</summary>
    private static List<(DeployTarget Target, DeployTargetConfig Config)> LiveSiteAndApiTargets(Project project) =>
        project.DeployTargets
            .Where(t => t.RemovedAt is null
                        && string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase))
            .Select(t => (Target: t, Config: DeployTargetConfig.Parse(t.ConfigJson)))
            .Where(t => ProjectShapeRepair.IsRole(t.Config, DeploymentPartRoles.Website)
                        || ProjectShapeRepair.IsRole(t.Config, DeploymentPartRoles.Server))
            .ToList();

    private static bool HasPlainPair(IReadOnlyList<(DeployTarget Target, DeployTargetConfig Config)> live) =>
        live.Count(t => !t.Config.IsComposeTarget && ProjectShapeRepair.IsRole(t.Config, DeploymentPartRoles.Website)) == 1
        && live.Count(t => !t.Config.IsComposeTarget && ProjectShapeRepair.IsRole(t.Config, DeploymentPartRoles.Server)) == 1;

    private static ShapeChangeResult Unchanged(string planKind, string line) =>
        new(ShapeChangeOutcome.Unchanged, planKind, [line], []);

    private static DeployAIException NotSwitchable() =>
        new("shape_not_switchable",
            "Only an app with one site and one API, both on Coolify, can switch between one compose app and two apps. Nothing was changed.");
}
