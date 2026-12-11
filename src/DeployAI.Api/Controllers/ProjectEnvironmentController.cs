using System.Text;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Reports and triggers cross-provider environment sync (CORS/API-URL wiring between a project's
/// website and server deploy targets) for a single project.
/// </summary>
[ApiController]
[Authorize]
[Route("api/projects/{projectId:guid}/environment")]
public sealed class ProjectEnvironmentController : ControllerBase
{
    private readonly DeployAIDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IFrontendEnvironmentWiringService _frontendEnvironmentWiring;
    private readonly IProviderManagementFactory _managementFactory;
    private readonly IEncryptionService _encryption;
    private readonly IProviderRuntimeLogsFactory _runtimeLogsFactory;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly IMissingConfigurationDetector _missingConfiguration;
    private readonly ILogger<ProjectEnvironmentController> _logger;

    public ProjectEnvironmentController(
        DeployAIDbContext db,
        ICurrentUserService currentUser,
        IFrontendEnvironmentWiringService frontendEnvironmentWiring,
        IProviderManagementFactory managementFactory,
        IEncryptionService encryption,
        IProviderRuntimeLogsFactory runtimeLogsFactory,
        IProviderCredentialTokenService tokens,
        IMissingConfigurationDetector missingConfiguration,
        ILogger<ProjectEnvironmentController> logger)
    {
        _db = db;
        _currentUser = currentUser;
        _frontendEnvironmentWiring = frontendEnvironmentWiring;
        _managementFactory = managementFactory;
        _encryption = encryption;
        _runtimeLogsFactory = runtimeLogsFactory;
        _tokens = tokens;
        _missingConfiguration = missingConfiguration;
        _logger = logger;
    }

    /// <summary>
    /// Persists the project's env vars (encrypted) and pushes them onto its Coolify app,
    /// before the first deploy — the sequence that lets the app boot configured instead of
    /// crash-looping on missing secrets. Returns key names only, never values.
    /// </summary>
    [HttpPost("compose")]
    public async Task<IActionResult> SetComposeEnvironment(
        Guid projectId,
        [FromBody] SetComposeEnvironmentRequest request,
        CancellationToken cancellationToken,
        [FromQuery] Guid? targetId = null)
    {
        if (request.Variables.Count == 0)
        {
            return Ok(new { applied = Array.Empty<string>() });
        }

        var userId = RequireUserId();
        var project = await LoadOwnedProjectWithTargetsAsync(projectId, userId, cancellationToken);
        var (target, management, providerCredentials) = await ResolveEnvironmentTargetAsync(project, userId, targetId, cancellationToken);

        var valid = request.Variables
            .Where(v => !string.IsNullOrWhiteSpace(v.Key) && !string.IsNullOrEmpty(v.Value))
            .ToList();
        // A key sent twice keeps its last value, as the old per-key loop did by overwriting:
        // Coolify's bulk write refuses a key repeated in one batch.
        var requests = valid
            .GroupBy(v => v.Key.Trim(), StringComparer.Ordinal)
            .Select(group => group.Last())
            .Select(v => new UpsertProviderEnvVarRequest(
                v.Key.Trim(),
                v.Value,
                v.IsSecret ? ProviderEnvVarTypes.Secret : ProviderEnvVarTypes.Plain,
                []))
            .ToList();

        // One write for the whole set (plan item 3.48). The per-key loop meant a failure on the
        // fourth of six keys left three written on the provider and none recorded here: the stored
        // copy below is only reached on success. One batch is all-or-nothing on Coolify (Railway and
        // Vercel keep the interface's per-key default), and if it throws nothing is recorded.
        if (requests.Count > 0)
        {
            await management.UpsertEnvVarsAsync(
                providerCredentials,
                target.ProviderProjectId!,
                requests,
                cancellationToken);
        }

        var applied = valid.Select(v => v.Key.Trim()).ToList();

        // Persisted after the push succeeds, so the stored copy never claims more than the
        // provider actually has. Merged over what's already stored — pushing one corrected
        // var must not erase the record of the others.
        var stored = LoadStoredEnvVars(project);
        foreach (var variable in valid)
        {
            // Against the app it was actually written to. Keyed by name alone, a website and a
            // server that both carry API_URL shared one record and the second save erased the first.
            stored.Set(target.Id.ToString(), variable.Key.Trim(),
                new StoredEnvVar(variable.Value, variable.IsSecret));
        }

        await SaveStoredEnvVarsAsync(project, stored, cancellationToken);
        return Ok(new { applied });
    }

    /// <summary>
    /// Lists the environment variables DeployAI manages for this app (from its own encrypted
    /// store), so they can be reviewed and edited after the first deploy. Secret values are
    /// returned to the authenticated owner — the client masks them behind a reveal toggle.
    /// </summary>
    /// <summary>
    /// Reads a target's container output for configuration it says is missing, and offers a value
    /// for each so the user can review and apply them.
    /// </summary>
    /// <remarks>
    /// The second source of truth for what an app needs. Repository scanning reads a fixed set of
    /// files at a repo's root, so an app whose configuration lives deeper produces nothing to ask
    /// for and is deployed with nothing set — after which it says exactly what it wanted in its own
    /// startup output. Keys already set are filtered out: they are not what is missing, and
    /// offering to overwrite a working secret is how you break a running app.
    /// </remarks>
    /// <param name="targetId">Which deploy target to read. Required — logs are per application.</param>
    /// <param name="lines">How much of the tail to read.</param>
    [HttpGet("missing")]
    public async Task<IActionResult> GetMissingConfiguration(
        Guid projectId,
        [FromQuery] Guid targetId,
        CancellationToken cancellationToken,
        [FromQuery] int lines = 200)
    {
        var userId = RequireUserId();
        var project = await LoadOwnedProjectWithTargetsAsync(projectId, userId, cancellationToken);
        var target = project.DeployTargets.FirstOrDefault(t => t.Id == targetId)
            ?? throw new DeployAIException("target_not_found", "That service is not part of this project.");

        var runtimeLogs = _runtimeLogsFactory.GetRuntimeLogs(target.ProviderName);
        if (runtimeLogs is null)
        {
            return Ok(new { missing = Array.Empty<object>(), readable = false, reason = "unsupported_provider" });
        }

        string[] logLines;
        try
        {
            var token = await _tokens.GetTokenAsync(target.Credential, cancellationToken);
            var raw = await runtimeLogs.GetRuntimeLogsAsync(
                new ProviderCredentials(token),
                target.ProviderProjectId,
                lines,
                cancellationToken);
            logLines = (raw ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (DeployAIException ex)
        {
            // A stopped container has no logs to read, which is precisely the state this feature is
            // for. Say so plainly instead of reporting "nothing missing" — the caller can offer to
            // start it, and an empty list here would read as "your configuration is fine".
            return Ok(new { missing = Array.Empty<object>(), readable = false, reason = ex.ErrorCode, message = ex.Message });
        }

        var alreadySet = LoadStoredEnvVars(project).AllKeys();

        var missing = _missingConfiguration.Detect(logLines)
            .Where(m => !alreadySet.Contains(m.Name))
            .Select(m => new
            {
                name = m.Name,
                kind = m.Kind == MissingConfigurationKind.ConfigurationSection ? "section" : "variable",
                evidence = m.Evidence,
                // A section names a prefix, not a key, so the value is offered against the prefix
                // and the caller completes the name. Suggesting "Jwt" as a whole key would be wrong.
                suggestedValue = GeneratedSecrets.For(m.Name)
            })
            .ToArray();

        return Ok(new { missing, readable = true });
    }

    /// <summary>
    /// Every environment variable each of the project's apps actually has, read from the provider,
    /// annotated with which app it is on.
    /// </summary>
    /// <remarks>
    /// This used to list DeployAI's own encrypted store and nothing else — only the handful of keys
    /// a user had typed here. Everything else the app runs on (the database URL DeployAI linked, the
    /// API URL it derived, the CORS origins it wired, anything set on the provider directly) was
    /// invisible, so the screen claiming to show "the settings DeployAI manages for this app" showed
    /// four of fifteen. Reading the provider makes the list the truth, and carrying the target on
    /// each row answers the question the single project-wide store cannot: which container has it.
    /// <para>
    /// A target that cannot be read is reported rather than skipped. Dropping it would render a
    /// shorter list that looks complete, which is how a missing variable gets mistaken for a set one.
    /// </para>
    /// </remarks>
    [HttpGet("")]
    public async Task<IActionResult> ListEnvironment(Guid projectId, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var project = await LoadOwnedProjectWithTargetsAsync(projectId, userId, cancellationToken);
        var (variables, unreadable) = await ReadEnvironmentAsync(project, cancellationToken);

        return Ok(new
        {
            variables = variables
                .OrderBy(v => v.TargetRole ?? "￿", StringComparer.OrdinalIgnoreCase)
                .ThenBy(v => v.Key, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            unreadable
        });
    }

    /// <summary>
    /// Downloads the project's settings as a .env file, so the values DeployAI generated are not
    /// held only by DeployAI.
    /// </summary>
    /// <remarks>
    /// A generated signing key is written to the provider as a secret, which Coolify will not read
    /// back, and stored encrypted in DeployAI's own database. If that database is lost — which has
    /// happened — the value is unrecoverable, every token and ticket signature it signed breaks, and
    /// there is no way to reconstruct it. Generating a secret on someone's behalf implies keeping it
    /// recoverable, and until this endpoint existed nothing did.
    /// <para>
    /// No new exposure: the environment screen already returns these values to the authenticated
    /// owner one at a time behind a reveal toggle. This is the same data in a form that survives.
    /// </para>
    /// </remarks>
    [HttpGet("export")]
    public async Task<IActionResult> ExportEnvironment(Guid projectId, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var project = await LoadOwnedProjectWithTargetsAsync(projectId, userId, cancellationToken);
        var (variables, unreadable) = await ReadEnvironmentAsync(project, cancellationToken);

        var file = new StringBuilder();
        file.AppendLine($"# {project.Name} — settings exported from DeployAt");
        file.AppendLine($"# {DateTimeOffset.UtcNow:u}");
        file.AppendLine("#");
        file.AppendLine("# Keep this somewhere safe. Values marked below exist only in DeployAt:");
        file.AppendLine("# the provider stores them write-only and will not return them, so if");
        file.AppendLine("# DeployAt's database is lost this file is the only copy.");

        if (unreadable.Count > 0)
        {
            // An export that quietly omits an app's settings is worse than no export: it looks like
            // a complete backup and restores an incomplete one.
            file.AppendLine("#");
            file.AppendLine($"# INCOMPLETE: {unreadable.Count} app(s) could not be read, so their");
            file.AppendLine("# settings are missing from this file. Do not treat it as a full backup.");
        }

        foreach (var group in variables.GroupBy(v => v.TargetRole ?? "not on any app"))
        {
            file.AppendLine();
            file.AppendLine($"# --- {group.Key} ---");

            // Deduplicated by key. A provider can hold several records for one name -- one app was
            // seen with 32 records for 16 keys -- and a .env file with the same key twice restores
            // whichever line is read last. Collapsing is reported rather than done quietly, because
            // duplicates on the provider are a real problem worth noticing.
            var byKey = group
                .GroupBy(v => v.Key, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var collapsed = byKey.Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (collapsed.Count > 0)
            {
                file.AppendLine(
                    $"# NOTE: {string.Join(", ", collapsed)} had duplicate records on this app; "
                    + "one copy of each is written below.");
            }

            foreach (var variable in byKey.Select(g => g.First()))
            {
                if (string.IsNullOrEmpty(variable.Value))
                {
                    // Held write-only by the provider, with no copy in this project's store: it
                    // cannot be exported, and saying so beats writing an empty value someone later
                    // restores over a working one. It may still be recoverable elsewhere — storage
                    // keys, for instance, live on the connection in Settings — so this does not
                    // claim the value is lost, only that it is not in this file.
                    file.AppendLine($"# {variable.Key}=(not in this export — the provider stores it write-only)");
                    continue;
                }

                if (variable is { IsSecret: true, Managed: true })
                {
                    file.AppendLine("# only in DeployAt:");
                }

                file.AppendLine($"{variable.Key}={Quote(variable.Value)}");
            }
        }

        var name = new string(project.Name.Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());

        // charset matters: without it the em-dashes and quotes in the header render as mojibake in
        // an editor that guesses the encoding, which makes a recovery file look corrupted.
        return File(Encoding.UTF8.GetBytes(file.ToString()), "text/plain; charset=utf-8", $"{name}.env");
    }

    /// <summary>Quotes a value that would otherwise not survive a round trip through a .env file.</summary>
    private static string Quote(string value) =>
        value.Any(c => c is ' ' or '"' or '\'' or '\n' or '#' or '$')
            ? "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\""
            : value;

    private async Task<(List<EnvVariableView> Variables, List<object> Unreadable)> ReadEnvironmentAsync(
        Data.Entities.Project project,
        CancellationToken cancellationToken)
    {
        var stored = LoadStoredEnvVars(project);

        var variables = new List<EnvVariableView>();
        var unreadable = new List<object>();
        var seenLive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (target, config) in DeployableTargets(project))
        {
            var role = config.Role ?? "app";
            try
            {
                var management = _managementFactory.GetManagement(target.ProviderName);
                var token = await _tokens.GetTokenAsync(target.Credential, cancellationToken);
                var live = await management.ListEnvVarsAsync(
                    new ProviderCredentials(token), target.ProviderProjectId!, cancellationToken);

                foreach (var item in live)
                {
                    seenLive.Add(item.Key);
                    var known = stored.Find(target.Id.ToString(), item.Key);
                    variables.Add(new EnvVariableView(
                        item.Key,
                        // The provider withholds write-only values; DeployAI's own copy fills the gap
                        // where it has one, so a value it set stays editable rather than blanking.
                        item.ValueHidden ? known?.Value ?? string.Empty : item.Value ?? known?.Value ?? string.Empty,
                        known?.IsSecret ?? (ProviderEnvVarTypes.IsSecret(item.Type) || LooksSecret(item.Key)),
                        target.Id,
                        role,
                        Managed: known is not null));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not read environment variables for target {TargetId}.", target.Id);
                unreadable.Add(new { targetId = target.Id, targetRole = role, reason = ex.Message });
            }
        }

        // Anything DeployAI stored but no app reports. Usually a target that failed to read above;
        // it can also mean the value never reached the provider, which is worth seeing.
        foreach (var (_, key, value) in stored.All().Where(entry => !seenLive.Contains(entry.Key)))
        {
            variables.Add(new EnvVariableView(key, value.Value, value.IsSecret, null, null, Managed: true));
        }

        return (variables, unreadable);
    }

    /// <summary>
    /// One variable as the screen shows it. <see cref="TargetId"/> is null for a variable DeployAI
    /// stores that no app reported — which is either a target it could not read, or a value that
    /// never reached the provider.
    /// </summary>
    private sealed record EnvVariableView(
        string Key,
        string Value,
        bool IsSecret,
        Guid? TargetId,
        string? TargetRole,
        bool Managed);

    private IEnumerable<(DeployTarget Target, DeployTargetConfig Config)> DeployableTargets(Data.Entities.Project project) =>
        project.DeployTargets
            .Select(t => (Target: t, Config: DeployTargetConfig.Parse(t.ConfigJson)))
            .Where(t => t.Config.IsDeployableTarget && !string.IsNullOrWhiteSpace(t.Target.ProviderProjectId));

    /// <summary>
    /// Whether a key should be masked when the provider does not say. Reading a value back from a
    /// provider loses whether it was ever meant to be secret, and a connection string shown in clear
    /// on a shared screen is the failure that matters here — so the guess errs toward masking.
    /// </summary>
    private static bool LooksSecret(string key) =>
        SecretKeyMarkers.Any(marker => key.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] SecretKeyMarkers =
        ["secret", "password", "passwd", "token", "apikey", "api_key", "signingkey", "privatekey", "connectionstring", "database_url"];

    /// <summary>
    /// A value DeployAI invents for a key, so a secret never has to be thought up, typed, or pasted.
    /// </summary>
    /// <remarks>
    /// The same generator the wizard and the missing-configuration flow use, exposed so the plain
    /// "add a variable" row can reach it too. Without this, the one path where a user adds a secret
    /// by hand is the one path that asks them to invent it — and a hand-picked admin password is
    /// exactly the credential that ends up reused or pasted into a chat.
    /// </remarks>
    /// <param name="key">The variable name; a name containing PASSWORD gets a full character set.</param>
    [HttpGet("generated-value")]
    public IActionResult GetGeneratedValue([FromQuery] string key)
    {
        RequireUserId();
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new DeployAIException("invalid_key", "An environment variable name is required.");
        }

        return Ok(new { value = GeneratedSecrets.For(key.Trim()) });
    }

    /// <summary>
    /// Removes a single environment variable from the live app and from DeployAI's store.
    /// </summary>
    [HttpDelete("{key}")]
    public async Task<IActionResult> DeleteEnvironmentVariable(
        Guid projectId,
        string key,
        CancellationToken cancellationToken,
        [FromQuery] Guid? targetId = null)
    {
        var trimmedKey = key.Trim();
        if (string.IsNullOrWhiteSpace(trimmedKey))
        {
            throw new DeployAIException("invalid_key", "An environment variable name is required.");
        }

        var userId = RequireUserId();
        var project = await LoadOwnedProjectWithTargetsAsync(projectId, userId, cancellationToken);
        var (target, management, providerCredentials) = await ResolveEnvironmentTargetAsync(project, userId, targetId, cancellationToken);

        var existing = await management.ListEnvVarsAsync(
            providerCredentials,
            target.ProviderProjectId!,
            cancellationToken);
        var match = existing.FirstOrDefault(e => string.Equals(e.Key, trimmedKey, StringComparison.OrdinalIgnoreCase));
        if (match is not null && !string.IsNullOrWhiteSpace(match.Id))
        {
            await management.DeleteEnvVarAsync(
                providerCredentials,
                target.ProviderProjectId!,
                match.Id,
                cancellationToken);
        }

        var stored = LoadStoredEnvVars(project);
        stored.Remove(target.Id.ToString(), trimmedKey);
        await SaveStoredEnvVarsAsync(project, stored, cancellationToken);

        return Ok(new { deleted = trimmedKey });
    }

    public sealed record SetComposeEnvironmentRequest(IReadOnlyList<IncomingEnvVar> Variables);

    public sealed record IncomingEnvVar(string Key, string Value, bool IsSecret);

    private async Task<Data.Entities.Project> LoadOwnedProjectWithTargetsAsync(
        Guid projectId, Guid userId, CancellationToken cancellationToken) =>
        await _db.Projects
            .Include(p => p.DeployTargets)
            // The credential travels with the target: reading a target's runtime logs needs a token
            // for it, and without this the navigation is null on a freshly-loaded project.
            .ThenInclude(t => t.Credential)
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken)
        ?? throw new DeployAIException("not_found", "We couldn't find that app.");

    private async Task<(DeployTarget Target, IProviderManagement Management, ProviderCredentials Credentials)>
        ResolveEnvironmentTargetAsync(Data.Entities.Project project, Guid userId, Guid? targetId, CancellationToken cancellationToken)
    {
        var deployable = project.DeployTargets
            .Select(t => (Target: t, Config: DeployTargetConfig.Parse(t.ConfigJson)))
            .Where(t => t.Config.IsDeployableTarget && !string.IsNullOrWhiteSpace(t.Target.ProviderProjectId))
            .ToList();

        // A split deploy has two deployable apps (website + server); server-side config belongs on
        // the server, not the website. When the caller names a target, honour it; otherwise fall
        // back to the single-origin default of the website (which, for a compose plan, is the one app).
        DeployTarget? target;
        if (targetId is { } requestedId)
        {
            target = deployable.FirstOrDefault(t => t.Target.Id == requestedId).Target
                ?? throw new DeployAIException("no_target", "The requested deploy target was not found on this app.");
        }
        else
        {
            // Role-keyed, not provider-keyed: under a compose plan every target shares "coolify".
            target = deployable
                .OrderByDescending(t => DeploymentPartRoles.Is(t.Config.Role, DeploymentPartRoles.Website))
                .Select(t => t.Target)
                .FirstOrDefault()
                ?? throw new DeployAIException("no_target", "This app has no deploy target to receive environment variables.");
        }

        var management = _managementFactory.GetManagement(target.ProviderName);
        // The target's own connection. Taking the first of the user's connections for the provider was
        // a guess with two Coolify connections, and with DeployAt's servers (plan item 6.1) every user
        // who also brings a Coolify has two.
        var credential = target.Credential
            ?? await _db.ProviderCredentials.FirstOrDefaultAsync(
                c => c.Id == target.CredentialId && c.UserId == userId && c.Kind == CredentialKind.Deployment,
                cancellationToken)
            ?? throw new DeployAIException("credential_missing", $"Connect {target.ProviderName} first.");

        return (target, management, new ProviderCredentials(await _tokens.GetTokenAsync(credential, cancellationToken)));
    }

    private ProjectEnvironmentStore LoadStoredEnvVars(Data.Entities.Project project) =>
        project.EnvironmentVariablesEncrypted is { Length: > 0 }
            ? ProjectEnvironmentStore.Parse(_encryption.Decrypt(project.EnvironmentVariablesEncrypted))
            : new ProjectEnvironmentStore();

    private async Task SaveStoredEnvVarsAsync(
        Data.Entities.Project project,
        ProjectEnvironmentStore stored,
        CancellationToken cancellationToken)
    {
        project.EnvironmentVariablesEncrypted = _encryption.Encrypt(stored.Serialize());
        project.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private Guid RequireUserId() =>
        _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");

    /// <summary>Gets the result of the most recent environment sync run for this project, if any.</summary>
    /// <param name="projectId">The project to check.</param>
    [HttpGet("sync")]
    public async Task<IActionResult> GetSyncStatus(Guid projectId, CancellationToken cancellationToken)
    {
        var project = await GetOwnedProjectAsync(projectId, cancellationToken);
        var state = ProjectEnvironmentSyncState.Parse(project.EnvironmentSyncJson);
        return Ok(MapSyncState(state));
    }

    /// <summary>
    /// Runs cross-provider environment sync now: resolves the live website/API URLs, applies
    /// CORS/API-URL env vars on both sides, and verifies the result. May trigger a server redeploy
    /// as a side effect when <paramref name="redeployRailway"/> is true and drift is detected.
    /// </summary>
    /// <param name="projectId">The project to sync.</param>
    /// <param name="redeployRailway">Whether to redeploy the server target if drift requires it.</param>
    [HttpPost("sync")]
    public async Task<IActionResult> Sync(
        Guid projectId,
        [FromQuery] bool redeployRailway = true,
        CancellationToken cancellationToken = default)
    {
        _ = await GetOwnedProjectAsync(projectId, cancellationToken);

        var result = await _frontendEnvironmentWiring.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                RedeployRailwayAfterUpdate: redeployRailway,
                RedeployVercelAfterUpdate: false,
                EnsureWebsiteWiring: true,
                ApplyVercelEnv: true,
                ApplyRailwayEnv: true,
                RunVerification: true,
                Source: "manual"),
            cancellationToken);

        return Ok(MapResult(result));
    }

    private async Task<Data.Entities.Project> GetOwnedProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var userId = _currentUser.UserId
            ?? throw new DeployAIException("unauthorized", "Sign in to continue.");

        return await _db.Projects
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken)
            ?? throw new DeployAIException("not_found", "We couldn't find that app.");
    }

    private static object MapSyncState(ProjectEnvironmentSyncState? state) =>
        state is null
            ? new { synced = false }
            : new
            {
                synced = true,
                lastSyncedAt = state.LastSyncedAt,
                source = state.Source,
                success = state.Success,
                driftDetected = state.DriftDetected,
                resolvedWebsiteUrl = state.ResolvedWebsiteUrl,
                resolvedApiUrl = state.ResolvedApiUrl,
                verificationMessages = state.VerificationMessages,
                driftDetails = state.DriftDetails
            };

    private static object MapResult(EnvironmentSyncResult result) => new
    {
        success = result.Success,
        skipped = result.Skipped,
        skipReason = result.SkipReason,
        driftDetected = result.DriftDetected,
        resolvedWebsiteUrl = result.ResolvedWebsiteUrl,
        resolvedApiUrl = result.ResolvedApiUrl,
        railwayKeysApplied = result.RailwayKeysApplied,
        vercelKeysApplied = result.VercelKeysApplied,
        verificationMessages = result.VerificationMessages,
        driftDetails = result.DriftDetails,
        source = result.Source,
        completedAt = result.CompletedAt
    };
}
