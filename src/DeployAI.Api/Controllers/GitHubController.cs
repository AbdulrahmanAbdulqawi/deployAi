using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Infrastructure.GitHub;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Browses the current user's GitHub repos on their behalf (using their stored GitHub OAuth
/// token) and inspects a repo's contents to classify how it should be deployed - build commands,
/// frameworks, database requirements, and the overall multi-part deployment plan.
/// </summary>
[ApiController]
[Authorize]
[Route("api/github")]
public sealed class GitHubController : ControllerBase
{
    private readonly DeployAIDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IGitHubService _gitHubService;
    private readonly IDetectionPlanService _detectionPlan;
    private readonly IDetectionService _detection;
    private readonly IEnvVarDetector _envVarDetector;
    private readonly IRepositoryReader _repositoryReader;
    private readonly IObjectStorageProviderFactory _storageFactory;
    private readonly IEncryptionService _encryption;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly ILogger<GitHubController> _logger;

    public GitHubController(
        DeployAIDbContext db,
        ICurrentUserService currentUser,
        IGitHubService gitHubService,
        IDetectionPlanService detectionPlan,
        IDetectionService detection,
        IEnvVarDetector envVarDetector,
        IRepositoryReader repositoryReader,
        IObjectStorageProviderFactory storageFactory,
        IEncryptionService encryption,
        IProviderCredentialTokenService tokens,
        ILogger<GitHubController> logger)
    {
        _tokens = tokens;
        _db = db;
        _currentUser = currentUser;
        _gitHubService = gitHubService;
        _detectionPlan = detectionPlan;
        _detection = detection;
        _envVarDetector = envVarDetector;
        _repositoryReader = repositoryReader;
        _storageFactory = storageFactory;
        _encryption = encryption;
        _logger = logger;
    }

    /// <summary>
    /// The nearest of several candidate filenames along the layout's search path. Tries each name in
    /// turn so a preferred variant (docker-compose.coolify.yml) wins over a fallback, at whatever
    /// depth it is found.
    /// </summary>
    private async Task<RepositoryFile?> FindNearestAsync(
        string token, string owner, string repo, string? gitRef,
        RepositoryLayout layout, string[] fileNames, CancellationToken cancellationToken)
    {
        foreach (var name in fileNames)
        {
            var found = await _repositoryReader.FindAsync(
                token, owner, repo, gitRef ?? string.Empty, layout, name, cancellationToken);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// What a scan endpoint answers from: the repository's detection and the unit at the requested
    /// folder, or — when there is none — why, for the response's <c>detection</c> block.
    /// </summary>
    private sealed record ScanDetection(
        DetectionResult? Result, RepositorySnapshot? Snapshot, DeployableUnit? Unit, string? Reason)
    {
        /// <summary>
        /// The block every scan endpoint adds beside its value keys (plan item 1.35): which answer it
        /// gave, the unit it read, and — when there is no unit — why.
        /// </summary>
        public object Block => new
        {
            source = PlanDetectionSourceValues.ToApiValue(Unit is null ? PlanDetectionSource.Unread : PlanDetectionSource.Detection),
            unitPath = UnitPath,
            reason = Unit is null ? Reason : null,
        };

        /// <summary>The unit's app root — the key a target stores as <c>detectionUnitPath</c>.</summary>
        public string? UnitPath => Unit is null ? null : RepositoryPath.Normalize(Unit.AppRoot) ?? Unit.AppRoot;

        /// <summary>
        /// The files each value was read from, as the plan reports them (plan item 1.38), so the
        /// settings panel can say why it chose a folder. Null when there is no unit: nothing was read,
        /// and inventing evidence would be worse than showing none.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>>? Evidence =>
            Unit is null ? null : DetectionPlanProjector.EvidenceFor(Unit);
    }

    /// <summary>
    /// The unit detection finds at or below <paramref name="path"/> (plan item 1.35). These endpoints
    /// used to answer "where is the app" each its own way — first project file, folder-name guesses, a
    /// one-level descent, the root compose file only — and disagreed with the plan and with the deploy
    /// (<c>docs/research/deployat-current-detection.md</c> §1.2). Never throws: a detection that fails
    /// or finds no single unit is an answer with no unit and the reason, never a 500. Until plan item
    /// 1.43 the older readers answered then, a second reading that disagreed with the plan's.
    /// </summary>
    private async Task<ScanDetection> DetectUnitAsync(
        string token, string owner, string repo, string? gitRef, string? path, UnitRole role, CancellationToken cancellationToken)
    {
        var requested = string.IsNullOrWhiteSpace(gitRef) ? "HEAD" : gitRef;
        try
        {
            var detection = await _detection.DetectRepositoryAsync(token, owner, repo, requested, cancellationToken);
            if (detection.Result is not { } result)
            {
                return new ScanDetection(null, null, null,
                    detection.FailureReason ?? $"Detection could not read the repository at {requested}.");
            }

            var (unit, reason) = UnitAtPath.Find(result, path, role);
            if (unit is null)
            {
                _logger.LogInformation(
                    "Scan of {Owner}/{Repo} at '{Path}' found no unit: {Reason}", owner, repo, path, reason);
            }

            return new ScanDetection(result, detection.Snapshot, unit, reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Detection failed for {Owner}/{Repo} at {Ref}; '{Path}' is unread", owner, repo, requested, path);
            // The exception's text (HTTP client, GitHub API) stays in the log above; the browser gets words.
            return new ScanDetection(null, null, null, "Detection failed for this repository. Try again in a moment.");
        }
    }

    /// <summary>Lists the current user's GitHub repos, optionally filtered by name.</summary>
    /// <param name="page">1-based page number.</param>
    /// <param name="perPage">Page size.</param>
    /// <param name="search">Optional substring filter on repo name.</param>
    [HttpGet("repos")]
    public async Task<IActionResult> ListRepos([FromQuery] int page = 1, [FromQuery] int perPage = 30, [FromQuery] string? search = null, CancellationToken cancellationToken = default)
    {
        var token = await GetGitHubTokenAsync(cancellationToken);
        var repos = await _gitHubService.ListReposAsync(token, page, perPage, search, cancellationToken);
        return Ok(new
        {
            repos = repos.Select(r => new
            {
                fullName = r.FullName,
                defaultBranch = r.DefaultBranch,
                @private = r.Private
            }),
            page,
            hasMore = repos.Count == perPage
        });
    }

    /// <summary>Lists the branches of a repo.</summary>
    /// <param name="owner">Repo owner/org.</param>
    /// <param name="repo">Repo name.</param>
    [HttpGet("repos/{owner}/{repo}/branches")]
    public async Task<IActionResult> ListBranches(string owner, string repo, CancellationToken cancellationToken)
    {
        var token = await GetGitHubTokenAsync(cancellationToken);
        var branches = await _gitHubService.ListBranchesAsync(token, owner, repo, cancellationToken);
        return Ok(new { branches = branches.Select(b => new { name = b.Name }) });
    }

    /// <summary>Lists the directories at a given path/ref in a repo, for the "pick a root folder" UI.</summary>
    /// <param name="owner">Repo owner/org.</param>
    /// <param name="repo">Repo name.</param>
    /// <param name="path">Path to list; empty/null lists the repo root.</param>
    /// <param name="ref">Branch, tag, or commit SHA; null uses the repo's default branch.</param>
    [HttpGet("repos/{owner}/{repo}/contents")]
    public async Task<IActionResult> ListContents(
        string owner,
        string repo,
        [FromQuery] string? path,
        [FromQuery] string? @ref,
        CancellationToken cancellationToken)
    {
        try
        {
            var token = await GetGitHubTokenAsync(cancellationToken);
            var directories = await _gitHubService.ListContentsAsync(token, owner, repo, path, @ref, cancellationToken);
            return Ok(new
            {
                path = string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().Trim('/'),
                directories = directories.Select(d => new { name = d.Name, path = d.Path })
            });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("GitHub is busy", StringComparison.OrdinalIgnoreCase))
        {
            throw new DeployAIException("github_rate_limit", ex.Message);
        }
        catch (HttpRequestException)
        {
            throw new DeployAIException("github_unavailable", "We couldn't read folders from GitHub right now. Try again in a moment.");
        }
    }

    /// <summary>
    /// Plans a repo's deployment (one part per website/server/database piece, each with a suggested
    /// provider, framework, and build config) from its detection result (plan item 1.31). May return a
    /// clarifying question instead of a confident plan when the repo's structure is ambiguous, and no
    /// parts with <c>detection.source = "unread"</c> and the reason when detection could not read it
    /// (plan item 1.43).
    /// </summary>
    /// <param name="owner">Repo owner/org.</param>
    /// <param name="repo">Repo name.</param>
    /// <param name="ref">Branch, tag, or commit SHA; null uses the repo's default branch.</param>
    [HttpGet("repos/{owner}/{repo}/deployment-plan")]
    public async Task<IActionResult> GetDeploymentPlan(
        string owner,
        string repo,
        [FromQuery] string? @ref,
        CancellationToken cancellationToken)
    {
        var token = await GetGitHubTokenAsync(cancellationToken);
        _ = _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");

        // Coolify is the default target regardless of which credentials exist yet — the wizard
        // prompts for the connection afterwards. Previously this silently fell back to
        // Vercel/Railway whenever no Coolify credential was connected.
        const bool preferCoolify = true;

        // Detection is the one answer to "where is the app", shared with deploy time. The classifier
        // used to answer whenever detection could not, which made a second plan that disagreed with
        // what the deploy then did (plan item 1.43); an unreadable repository now says so instead.
        var projection = await _detectionPlan.PlanAsync(token, owner, repo, @ref, preferCoolify, cancellationToken);
        if (projection.Detection.Source == PlanDetectionSource.Unread)
        {
            _logger.LogInformation(
                "Deployment plan for {Owner}/{Repo} is unread: {Reasons}", owner, repo, string.Join(" ", projection.Detection.Reasons));
        }

        return Ok(DeploymentPlanResponse(projection));
    }

    /// <summary>
    /// The deployment-plan response: every key the classifier's plan had, unchanged in name and
    /// meaning, plus <c>unitPath</c> and <c>evidence</c> on each part and the <c>detection</c> block
    /// (plan item 1.31). The client's model names those three; plan items 1.33 and 1.36 read them. An
    /// unread plan has the same keys, with no parts.
    /// </summary>
    private static object DeploymentPlanResponse(DeploymentPlanProjection projection)
    {
        var plan = projection.Plan;
        object Part(DeploymentPlanPart part)
        {
            var detected = projection.DetectionFor(part);
            return new
            {
                role = part.Role,
                providerName = part.ProviderName,
                rootDirectory = part.RootDirectory,
                serviceDirectory = part.ServiceDirectory,
                buildCommand = part.BuildCommand,
                installCommand = part.InstallCommand,
                startCommand = part.StartCommand,
                outputDirectory = part.OutputDirectory,
                framework = part.Framework,
                dockerfilePath = part.DockerfilePath,
                databaseEngine = part.DatabaseEngine,
                unitPath = detected?.UnitPath,
                evidence = detected?.Evidence,
            };
        }

        var detection = projection.Detection;
        return new
        {
            planKind = DeploymentPlanKindValues.ToApiValue(plan.PlanKind),
            parts = plan.Parts.Select(Part),
            confidence = plan.Confidence,
            plainSummary = plan.PlainSummary,
            clarifyingQuestion = plan.ClarifyingQuestion is null
                ? null
                : new
                {
                    prompt = plan.ClarifyingQuestion.Prompt,
                    options = plan.ClarifyingQuestion.Options.Select(option => new
                    {
                        id = option.Id,
                        label = option.Label,
                        description = option.Description,
                        resolvesToParts = option.ResolvesToParts.Select(Part),
                    }),
                },
            detection = new
            {
                source = PlanDetectionSourceValues.ToApiValue(detection.Source),
                commitSha = detection.CommitSha,
                inconclusive = detection.Inconclusive,
                reasons = detection.Reasons,
                ambiguities = detection.Ambiguities.Select(a => new
                {
                    field = a.Field,
                    unitPath = a.UnitPath,
                    candidates = a.Candidates,
                    reason = a.Reason,
                }),
                unsupported = detection.Unsupported.Select(u => new { unitPath = u.UnitPath, role = u.Role }),
                declaredProcesses = detection.DeclaredProcesses.Select(p => new
                {
                    unitPath = p.UnitPath,
                    name = p.Name,
                    kind = p.Kind,
                    command = p.Command,
                    schedule = p.Schedule,
                    declaredIn = p.DeclaredIn,
                    schedulable = p.Schedulable,
                }),
                declaredDatastores = detection.DeclaredDatastores.Select(d => new
                {
                    name = d.Name,
                    engine = d.Engine,
                    version = d.Version,
                    sourcePath = d.SourcePath,
                }),
                declaredVolumes = detection.DeclaredVolumes.Select(v => new
                {
                    name = v.Name,
                    mountPath = v.MountPath,
                    serviceName = v.ServiceName,
                    unitPath = v.UnitPath,
                    declaredIn = v.DeclaredIn,
                    warning = v.Warning,
                    note = v.Note,
                }),
            },
        };
    }

    /// <summary>
    /// Detects the env vars this repo needs (from compose, .env.example, appsettings, README)
    /// and pairs each with a suggestion where the server knows a good value: generated secrets,
    /// the account email, and the connected storage account's details. Values for detected
    /// secrets are suggestions to *set*, never echoes of anything stored.
    /// </summary>
    [HttpGet("repos/{owner}/{repo}/env-schema")]
    public async Task<IActionResult> GetEnvSchema(
        string owner,
        string repo,
        [FromQuery] string? @ref,
        [FromQuery] string? composePath,
        [FromQuery] string? serverPath,
        CancellationToken cancellationToken)
    {
        var token = await GetGitHubTokenAsync(cancellationToken);
        var userId = _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");

        var normalizedServerPath = string.IsNullOrWhiteSpace(serverPath) ? null : serverPath.Trim().Trim('/');

        // The server unit detection found at or below serverPath, read through its own layout (plan
        // item 1.35) — the layout the deploy-time required-configuration check reads (plan item 1.25).
        // The resolver looks one level below the configured folder; an API at backend/src/Api
        // configured as backend is two, and the wizard's env step and the deploy's check disagreed.
        var detected = await DetectUnitAsync(token, owner, repo, @ref, normalizedServerPath, UnitRole.Server, cancellationToken);

        // No server: a website that renders on one is the app's server (DatastoreOwner's rule). The Next.js
        // test app (2026-12-15) runs its own API routes, and this scan answered "could not look" for it.
        if (detected.Unit is null && detected.Result is { } detectedResult &&
            UnitAtPath.Find(detectedResult, normalizedServerPath, UnitRole.Website).Unit is { } site &&
            Services.Detection.DetectionPlanProjector.RendersOnServer(site))
        {
            detected = detected with { Unit = site };
        }

        if (detected.Unit is not { } unit)
        {
            // No server to read: the inconclusive shape, saying why. The layout resolver and the project
            // locator used to guess a folder here, a second answer that disagreed with the plan's.
            _logger.LogWarning(
                "Env scan for {Owner}/{Repo} read nothing (serverPath: {ServerPath}): {Reason}",
                owner, repo, normalizedServerPath ?? "(none)", detected.Reason);
            return Ok(new
            {
                vars = Array.Empty<object>(),
                scanned = Array.Empty<string>(),
                notFound = Array.Empty<string>(),
                inconclusive = true,
                projectDirectory = (string?)null,
                searchedIn = Array.Empty<string>(),
                detection = detected.Block
            });
        }

        var readRef = detected.Result!.CommitSha;

        // Resolving the layout is what makes a nested app visible. Reading only the root and one
        // supplied path is why this scan returned nothing for a repository whose API lives at
        // backend/src/YemenHub.Api: appsettings.json was never at backend/src, so the wizard showed
        // no environment step and the API reached production crash-looping on missing Jwt settings.
        // A detected unit's layout starts at the startup project, where a multi-project solution keeps
        // appsettings.json (TicketHub's scan once read the root and found no configuration at all).
        var layout = UnitAtPath.LayoutFor(unit, normalizedServerPath);

        // An explicit compose path is a caller's instruction, so it wins over the search.
        var compose = string.IsNullOrWhiteSpace(composePath)
            ? null
            : await _gitHubService.GetFileContentAsync(
                token, owner, repo, composePath.Trim().TrimStart('/'), readRef, cancellationToken);

        compose ??= (await FindNearestAsync(token, owner, repo, readRef, layout,
            ["docker-compose.coolify.yml", "docker-compose.yml"], cancellationToken))?.Content;
        var dotEnv = (await FindNearestAsync(token, owner, repo, readRef, layout,
            [".env.example", ".env.sample"], cancellationToken))?.Content;
        var appsettings = (await FindNearestAsync(token, owner, repo, readRef, layout,
            ["appsettings.json"], cancellationToken))?.Content;
        var readme = (await FindNearestAsync(token, owner, repo, readRef, layout,
            ["README.md"], cancellationToken))?.Content;

        // The app's own code, for the settings it reads: a Go app's ADMIN_EMAIL and ADMIN_PASSWORD were
        // declared nowhere else (2026-12-15), and the wizard deployed it without asking for either.
        var sourcePaths = detected.Snapshot is { } snapshot ? AppSourceFiles.Select(snapshot.Tree, unit.AppRoot) : [];
        var sources = (await Task.WhenAll(sourcePaths.Select(path =>
                detected.Snapshot!.Files.TryGetValue(path, out var read)
                    ? Task.FromResult<string?>(read.Text)
                    : _gitHubService.GetFileContentAsync(token, owner, repo, path, readRef, cancellationToken))))
            .OfType<string>()
            .ToArray();

        var scan = _envVarDetector.Detect(new EnvScanInputs(
            ComposeContent: compose,
            DotEnvExampleContent: dotEnv,
            AppsettingsContent: appsettings,
            ReadmeContent: readme,
            SourceContents: sources));

        var suggestions = await BuildEnvSuggestionsAsync(userId, scan.Variables, cancellationToken);

        // Two ways to be untrustworthy, and they are not the same. The layout being inconclusive
        // means the repository could not be listed at all; the scan being inconclusive means it was
        // listed but none of the files existed. Either makes an empty result unsafe to deploy on.
        var inconclusive = scan.IsInconclusive || layout.IsInconclusive;

        if (inconclusive)
        {
            _logger.LogWarning(
                "Env scan for {Owner}/{Repo} read no sources (serverPath: {ServerPath}, resolved to "
                + "{ProjectDirectory}, listed {DirectoryCount} directories); an empty result here means "
                + "the files were not found, not that the app needs no configuration.",
                owner,
                repo,
                normalizedServerPath ?? "(none)",
                layout.ProjectDirectory,
                layout.DirectoriesRead.Count);
        }

        return Ok(new
        {
            vars = scan.Variables.Select(env => new
            {
                name = env.Name,
                isSecret = env.IsSecret,
                hasDefault = env.HasDefault,
                defaultValue = env.DefaultValue,
                category = env.Category.ToString().ToLowerInvariant(),
                sources = env.SeenIn,
                suggestedValue = suggestions.Values.GetValueOrDefault(env.Name),
                // Only set when the value came from something the user linked, so the form can say
                // "from your Coolify connection" instead of showing an unexplained prefilled box —
                // and can say what accepting it grants, where it grants anything.
                suggestedFrom = suggestions.Sources.GetValueOrDefault(env.Name)?.Source,
                suggestionExposure = suggestions.Sources.GetValueOrDefault(env.Name)?.Exposure
            }),
            // An empty vars list is ambiguous on its own, so the coverage travels with it: callers
            // can tell "this repo declares nothing" from "none of the files I read exist here", and
            // only the first is safe to deploy on without asking.
            scanned = scan.SourcesRead,
            notFound = scan.SourcesMissing,
            inconclusive,
            // Where the scan actually looked. Without this, a wrong answer and a right one are the
            // same shape, and the only way to tell them apart is to guess at the repository layout.
            projectDirectory = layout.ProjectDirectory,
            searchedIn = layout.SearchPath,
            detection = detected.Block
        });
    }

    /// <summary>
    /// What to prefill, and — for anything that came from a linked connection rather than a random
    /// generator — where it came from, so a prefilled box is never an unexplained value.
    /// </summary>
    private sealed record EnvSuggestions(
        Dictionary<string, string> Values,
        Dictionary<string, EnvSuggestion> Sources);

    private async Task<EnvSuggestions> BuildEnvSuggestionsAsync(
        Guid userId,
        IReadOnlyList<Core.Deployments.Graph.DetectedEnvVar> detected,
        CancellationToken cancellationToken)
    {
        var suggestions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sources = new Dictionary<string, EnvSuggestion>(StringComparer.OrdinalIgnoreCase);

        foreach (var env in detected.Where(e => e.IsSecret && !e.HasDefault && !IsUnguessableCredential(e.Name)))
        {
            // Long enough for JWT signing keys; users shouldn't have to invent secrets.
            // Passwords get every character class — ASP.NET Identity's default policy
            // rejects alphanumeric-only values ("at least one non alphanumeric character"),
            // and a generated password that can't boot the app is worse than none.
            var isPassword = env.Name.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase);
            suggestions[env.Name] = isPassword ? GeneratePassword(20) : GenerateSecret(48);
        }

        if (detected.Any(e => e.Category == Core.Deployments.Graph.EnvVarCategory.AdminEmail))
        {
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
            if (!string.IsNullOrWhiteSpace(user?.Email))
            {
                foreach (var env in detected.Where(e => e.Category == Core.Deployments.Graph.EnvVarCategory.AdminEmail))
                {
                    suggestions[env.Name] = user.Email;
                }
            }
        }

        var storageVars = detected.Where(e => e.Category == Core.Deployments.Graph.EnvVarCategory.Storage).ToList();
        if (storageVars.Count > 0)
        {
            await FillStorageSuggestionsAsync(userId, storageVars, suggestions, cancellationToken);
        }

        // Settings the user already answered by linking a connection. These run last so a real value
        // wins over a generated one: without that ordering, a *_COOLIFY_TOKEN is "secret with no
        // default", so the generator above invents a random string for it, and a random Coolify
        // token produces a container that starts, passes /health, and fails every real call.
        foreach (var (name, suggestion) in await BuildConnectionSuggestionsAsync(userId, detected, cancellationToken))
        {
            suggestions[name] = suggestion.Value;
            sources[name] = suggestion;
        }

        return new EnvSuggestions(suggestions, sources);
    }

    /// <summary>
    /// Values DeployAI is already holding, from connections this user has linked.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, EnvSuggestion>> BuildConnectionSuggestionsAsync(
        Guid userId,
        IReadOnlyList<Core.Deployments.Graph.DetectedEnvVar> detected,
        CancellationToken cancellationToken)
    {
        var names = detected.Select(env => env.Name).ToList();
        var resolved = new Dictionary<string, EnvSuggestion>(StringComparer.OrdinalIgnoreCase);

        // Saved on the account, because DeployAI can never obtain them: GitHub shows an App's
        // private key once and will not reissue it. Without this, every app that needs one asks the
        // user to paste it again — which the standing rule calls a gap, not a workflow.
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user?.SavedSecretsEncrypted is { Length: > 0 })
        {
            var saved = AccountSecretsStore.Parse(_encryption.Decrypt(user.SavedSecretsEncrypted));
            foreach (var (name, suggestion) in saved.SuggestFor(names))
            {
                resolved[name] = suggestion;
            }
        }

        var coolify = await _db.ProviderCredentials
            .Where(c => c.UserId == userId &&
                        c.ProviderName == Core.Providers.ProviderNameValues.Coolify &&
                        c.Kind == Data.Entities.CredentialKind.Deployment &&
                        // Never DeployAt's own servers: this suggests the connection's URL and token as
                        // the app's own settings, and the operator token reaches every tenant (6.1).
                        !c.IsPlatform)
            .ToListAsync(cancellationToken);

        // Only when unambiguous, for the same reason the storage suggestions are: picking between
        // two Coolify servers is how an app is handed a token for the wrong one.
        if (coolify.Count != 1)
        {
            return resolved;
        }

        var payload = Core.Providers.CoolifyCredentialStorage.TryParse(await _tokens.GetTokenAsync(coolify[0], cancellationToken));
        if (payload is not null)
        {
            foreach (var (name, suggestion) in ConnectionEnvSuggestions.ForCoolify(
                         payload.InstanceUrl, payload.ApiToken, names))
            {
                resolved[name] = suggestion;
            }
        }

        return resolved;
    }

    /// <summary>
    /// Maps a connected storage account onto STORAGE_*/S3_* vars by suffix. Secret values are
    /// only ever suggested server→client over this authenticated response so the user can
    /// submit them back; nothing is written anywhere until they confirm the form.
    /// </summary>
    private async Task FillStorageSuggestionsAsync(
        Guid userId,
        IReadOnlyList<Core.Deployments.Graph.DetectedEnvVar> storageVars,
        Dictionary<string, string> suggestions,
        CancellationToken cancellationToken)
    {
        var credentials = await _db.ProviderCredentials
            .Where(c => c.UserId == userId && c.Kind == Data.Entities.CredentialKind.ObjectStorage)
            .ToListAsync(cancellationToken);

        // Only when unambiguous: guessing between two storage accounts is how keys for the
        // wrong bucket end up on an app.
        if (credentials.Count != 1)
        {
            return;
        }

        var storageToken = await _tokens.GetTokenAsync(credentials[0], cancellationToken);
        var payload = Core.Providers.StorageCredentialStorage.TryParse(storageToken);
        if (payload is null)
        {
            return;
        }

        string? bucket = null;
        var provider = _storageFactory.GetObjectStorage(credentials[0].ProviderName);
        if (provider is not null)
        {
            try
            {
                var buckets = await provider.ListBucketsAsync(
                    new Core.Providers.ProviderCredentials(storageToken),
                    cancellationToken);
                bucket = buckets.Count == 1 ? buckets[0].Name : null;
            }
            catch
            {
                // Suggestion only — a flaky storage endpoint must not break schema detection.
            }
        }

        foreach (var env in storageVars)
        {
            var value = env.Name.ToUpperInvariant() switch
            {
                var n when n.EndsWith("ENDPOINT") => payload.Endpoint,
                var n when n.EndsWith("REGION") => payload.Region,
                var n when n.EndsWith("BUCKET") => bucket,
                var n when n.EndsWith("ACCESS_KEY") || n.EndsWith("ACCESSKEY") => payload.AccessKey,
                var n when n.EndsWith("SECRET_KEY") || n.EndsWith("SECRETKEY") => payload.SecretKey,
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(value))
            {
                suggestions[env.Name] = value;
            }
        }
    }

    /// <summary>
    /// A credential that has to match something outside this app, so inventing one is never right.
    /// </summary>
    /// <remarks>
    /// Generating is correct for a value the app only ever signs with — a JWT key, a ticket
    /// signature — because nothing else has to agree with it. It is actively harmful for a
    /// credential that authenticates somewhere else: a private key has a public half held by whoever
    /// issued it, and a random 48 characters cannot be that half. Observed on Mirqab, whose
    /// MIRQAB_GITHUB_PRIVATE_KEY arrived at the form prefilled with a generated string. That deploys
    /// a container that starts, answers /health, and fails every GitHub call it makes — the failure
    /// shape this codebase has spent a long time removing. An empty box is the honest answer.
    /// </remarks>
    private static bool IsUnguessableCredential(string name)
    {
        var upper = name.ToUpperInvariant();
        return upper.EndsWith("PRIVATE_KEY", StringComparison.Ordinal) ||
               upper.EndsWith("PRIVATEKEY", StringComparison.Ordinal);
    }

    private static string GenerateSecret(int length) => GeneratedSecrets.Secret(length);

    /// <summary>
    /// Delegates to <see cref="GeneratedSecrets.Password"/>. Kept here, and public, because tests
    /// hold the password policy in place through this name.
    /// </summary>
    public static string GeneratePassword(int length) => GeneratedSecrets.Password(length);

    /// <summary>
    /// The website build profile for a given folder: the website unit detection found at or below it,
    /// translated as the deployment plan translates it. Every value is null, with the reason, when
    /// detection found none.
    /// </summary>
    /// <param name="owner">Repo owner/org.</param>
    /// <param name="repo">Repo name.</param>
    /// <param name="path">Folder to inspect; empty/null inspects the repo root.</param>
    /// <param name="ref">Branch, tag, or commit SHA; null uses the repo's default branch.</param>
    [HttpGet("repos/{owner}/{repo}/build-profile")]
    public async Task<IActionResult> GetBuildProfile(
        string owner,
        string repo,
        [FromQuery] string? path,
        [FromQuery] string? @ref,
        CancellationToken cancellationToken)
    {
        var token = await GetGitHubTokenAsync(cancellationToken);
        var normalizedPath = string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().Trim('/');

        // The website unit detection found here, translated exactly as the deployment plan translates
        // it (plan item 1.35). The older reader guessed the output from the folder name: a Vite app at
        // web/ came back as dist/web, which Coolify then published as an empty directory (D17).
        // Output stays relative to rootDirectory, as every reader of a target's output takes it.
        var detected = await DetectUnitAsync(token, owner, repo, @ref, normalizedPath, UnitRole.Website, cancellationToken);
        // No unit, no values: every key null with the reason. The older reader guessed one from the
        // folder's own files, a second answer that disagreed with the plan's (plan item 1.43).
        var part = detected.Unit is { } unit ? DetectionPlanProjector.WebsitePart(unit, preferCoolify: true) : null;
        return Ok(new
        {
            rootDirectory = part?.RootDirectory,
            buildCommand = part?.BuildCommand,
            installCommand = part?.InstallCommand,
            outputDirectory = part?.OutputDirectory,
            framework = part?.Framework,
            detection = detected.Block,
            evidence = detected.Evidence,
            unitPath = detected.UnitPath
        });
    }

    /// <summary>
    /// The server build profile for a given folder, used to pre-fill the server deploy target's
    /// build/start commands and framework: the server unit detection found at or below it. Every value
    /// is null, with the reason, when detection found none.
    /// </summary>
    /// <param name="owner">Repo owner/org.</param>
    /// <param name="repo">Repo name.</param>
    /// <param name="path">Folder to inspect; empty/null inspects the repo root.</param>
    /// <param name="ref">Branch, tag, or commit SHA; null uses the repo's default branch.</param>
    [HttpGet("repos/{owner}/{repo}/server-build-profile")]
    public async Task<IActionResult> GetServerBuildProfile(
        string owner,
        string repo,
        [FromQuery] string? path,
        [FromQuery] string? @ref,
        CancellationToken cancellationToken)
    {
        var token = await GetGitHubTokenAsync(cancellationToken);
        var normalizedPath = string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().Trim('/');

        // The server unit detection found here (plan item 1.35): rootDirectory is where it builds,
        // serviceDirectory where it lives, both repository paths. Discovery took the first project file
        // in the folder — a tests project sorted ahead of the API beside it (D6) — guessed the publish
        // command from the folder name (D7), and stored a Dockerfile's context-relative project
        // directory as if it were a repository path (D8).
        var detected = await DetectUnitAsync(token, owner, repo, @ref, normalizedPath, UnitRole.Server, cancellationToken);
        // No unit, no values: every key null with the reason (plan item 1.43).
        var part = detected.Unit is { } unit ? DetectionPlanProjector.ServerPart(detected.Result!, unit, preferCoolify: true) : null;
        return Ok(new
        {
            rootDirectory = part?.RootDirectory,
            buildCommand = part?.BuildCommand,
            installCommand = part?.InstallCommand,
            startCommand = part?.StartCommand,
            framework = part?.Framework,
            dockerfilePath = part?.DockerfilePath,
            serviceDirectory = part?.ServiceDirectory,
            detection = detected.Block,
            evidence = detected.Evidence,
            unitPath = detected.UnitPath
        });
    }

    /// <summary>
    /// Detects whether a repo needs a Postgres and/or Redis database, by inspecting
    /// docker-compose files, appsettings.json connection strings, and a Prisma schema if present.
    /// </summary>
    /// <param name="owner">Repo owner/org.</param>
    /// <param name="repo">Repo name.</param>
    /// <param name="path">Server folder to inspect for appsettings.json; empty/null uses the repo root.</param>
    /// <param name="ref">Branch, tag, or commit SHA; null uses the repo's default branch.</param>
    [HttpGet("repos/{owner}/{repo}/database-requirements")]
    public async Task<IActionResult> GetDatabaseRequirements(
        string owner,
        string repo,
        [FromQuery] string? path,
        [FromQuery] string? @ref,
        CancellationToken cancellationToken)
    {
        var token = await GetGitHubTokenAsync(cancellationToken);
        var normalizedPath = string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().Trim('/');

        // The server unit detection found here, read exactly as the deployment plan reads it (plan
        // item 1.35): through the unit's own layout at the detected commit, with the driver package
        // taken from the unit's csproj. This endpoint read the root compose file only, so a compose
        // file under backend/ declaring Postgres was seen by the plan and missed here (D16).
        var detected = await DetectUnitAsync(token, owner, repo, @ref, normalizedPath, UnitRole.Server, cancellationToken);
        if (detected.Unit is not { } unit)
        {
            // No server read, so no answer: all false, and inconclusive so "found nothing" and "could not
            // look" stay apart (plan item 1.43). The root compose file and the project locator used to
            // answer here, and said "no database" about apps that needed one (D16).
            return Ok(DatabaseRequirementResponse(new DatabaseRequirementProfile(false, false, [], IsInconclusive: true), detected));
        }

        var requirement = await _detectionPlan.DatabaseRequirementForAsync(
            token, owner, repo, detected.Result!, detected.Snapshot, UnitAtPath.LayoutFor(unit, normalizedPath), cancellationToken);
        return Ok(DatabaseRequirementResponse(requirement, detected));
    }

    private static object DatabaseRequirementResponse(DatabaseRequirementProfile profile, ScanDetection detected) => new
    {
        requiresPostgres = profile.RequiresPostgres,
        requiresRedis = profile.RequiresRedis,
        connectionStringKeys = profile.ConnectionStringKeys,
        postgresDatabaseName = profile.PostgresDatabaseName,
        isInconclusive = profile.IsInconclusive,
        detection = detected.Block
    };

    private async Task<string> GetGitHubTokenAsync(CancellationToken cancellationToken)
    {
        var userId = _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
        var user = await _db.Users.FirstAsync(u => u.Id == userId, cancellationToken);
        return _encryption.Decrypt(user.GitHubTokenEncrypted);
    }
}
