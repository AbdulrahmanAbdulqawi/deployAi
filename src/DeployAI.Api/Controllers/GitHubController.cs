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
    private readonly IFrontendBuildDetector _buildDetector;
    private readonly IDatabaseRequirementDetector _databaseRequirementDetector;
    private readonly DotnetProjectLocator _projectLocator;
    private readonly IServerBuildProfileDiscovery _serverBuildProfileDiscovery;
    private readonly IRepositoryClassifier _repositoryClassifier;
    private readonly IDetectionPlanService _detectionPlan;
    private readonly IDetectionService _detection;
    private readonly IEnvVarDetector _envVarDetector;
    private readonly IRepositoryLayoutResolver _layoutResolver;
    private readonly IRepositoryReader _repositoryReader;
    private readonly IObjectStorageProviderFactory _storageFactory;
    private readonly IEncryptionService _encryption;
    private readonly ILogger<GitHubController> _logger;

    public GitHubController(
        DeployAIDbContext db,
        ICurrentUserService currentUser,
        IGitHubService gitHubService,
        IFrontendBuildDetector buildDetector,
        IDatabaseRequirementDetector databaseRequirementDetector,
        DotnetProjectLocator projectLocator,
        IServerBuildProfileDiscovery serverBuildProfileDiscovery,
        IRepositoryClassifier repositoryClassifier,
        IDetectionPlanService detectionPlan,
        IDetectionService detection,
        IEnvVarDetector envVarDetector,
        IRepositoryLayoutResolver layoutResolver,
        IRepositoryReader repositoryReader,
        IObjectStorageProviderFactory storageFactory,
        IEncryptionService encryption,
        ILogger<GitHubController> logger)
    {
        _db = db;
        _currentUser = currentUser;
        _gitHubService = gitHubService;
        _buildDetector = buildDetector;
        _databaseRequirementDetector = databaseRequirementDetector;
        _projectLocator = projectLocator;
        _serverBuildProfileDiscovery = serverBuildProfileDiscovery;
        _repositoryClassifier = repositoryClassifier;
        _detectionPlan = detectionPlan;
        _detection = detection;
        _envVarDetector = envVarDetector;
        _layoutResolver = layoutResolver;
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
        /// The block every scan endpoint adds beside its legacy keys (plan item 1.35): which answer it
        /// gave, the unit it read, and why it fell back when it did.
        /// </summary>
        public object Block => new
        {
            source = PlanDetectionSourceValues.ToApiValue(Unit is null ? PlanDetectionSource.Legacy : PlanDetectionSource.Detection),
            unitPath = UnitPath,
            reason = Unit is null ? Reason : null,
        };

        /// <summary>The unit's app root — the key a target stores as <c>detectionUnitPath</c>.</summary>
        public string? UnitPath => Unit is null ? null : RepositoryPath.Normalize(Unit.AppRoot) ?? Unit.AppRoot;

        /// <summary>
        /// The files each value was read from, as the plan reports them (plan item 1.38), so the
        /// settings panel can say why it chose a folder. Null when the legacy readers answered: they
        /// read no evidence, and inventing some would be worse than showing none.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>>? Evidence =>
            Unit is null ? null : DetectionPlanProjector.EvidenceFor(Unit);
    }

    /// <summary>
    /// The unit detection finds at or below <paramref name="path"/> (plan item 1.35). These endpoints
    /// used to answer "where is the app" each its own way — first project file, folder-name guesses, a
    /// one-level descent, the root compose file only — and disagreed with the plan and with the deploy
    /// (<c>docs/research/deployat-current-detection.md</c> §1.2). Never throws: a detection that fails
    /// or finds no single unit leaves the caller on its older reading, never a 500.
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
                    "Scan of {Owner}/{Repo} at '{Path}' falls back to the older reading: {Reason}", owner, repo, path, reason);
            }

            return new ScanDetection(result, detection.Snapshot, unit, reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Detection failed for {Owner}/{Repo} at {Ref}; scanning '{Path}' the older way", owner, repo, requested, path);
            // The exception's text (HTTP client, GitHub API) stays in the log above; the browser gets words.
            return new ScanDetection(null, null, null,
                "Detection failed for this repository, so this answer comes from the older repository scan.");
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
    /// provider, framework, and build config) from its detection result, falling back to the legacy
    /// classifier when detection cannot answer (plan item 1.31). May return a clarifying question
    /// instead of a confident plan when the repo's structure is ambiguous.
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
        var options = new RepositoryClassificationOptions();
        var preferCoolify = options.PreferVercelRailway != true;

        // Detection first (plan item 1.31): one answer to "where is the app" shared with deploy time.
        // The classifier stays as the fallback for a repository detection could not read, so a scan
        // that used to work never becomes an error page.
        var outcome = await _detectionPlan.PlanAsync(token, owner, repo, @ref, preferCoolify, cancellationToken);
        var projection = outcome.Projection;
        if (projection is null)
        {
            _logger.LogInformation(
                "Deployment plan for {Owner}/{Repo} falls back to the classifier: {Reason}", owner, repo, outcome.FallbackReason);
            var legacy = await _repositoryClassifier.ClassifyAsync(token, owner, repo, @ref, options, cancellationToken);
            projection = DeploymentPlanProjection.Legacy(
                legacy, outcome.FallbackReason ?? "Detection gave no plan for this repository.");
        }

        return Ok(DeploymentPlanResponse(projection));
    }

    /// <summary>
    /// The deployment-plan response: every key the classifier's plan had, unchanged in name and
    /// meaning, plus <c>unitPath</c> and <c>evidence</c> on each part and the <c>detection</c> block
    /// (plan item 1.31). The client's model names those three; plan items 1.33 and 1.36 read them.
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
                fallbackReason = detection.FallbackReason,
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
        var readRef = detected.Unit is null ? @ref : detected.Result!.CommitSha;

        // Resolving the layout is what makes a nested app visible. Reading only the root and one
        // supplied path is why this scan returned nothing for a repository whose API lives at
        // backend/src/YemenHub.Api: appsettings.json was never at backend/src, so the wizard showed
        // no environment step and the API reached production crash-looping on missing Jwt settings.
        var layout = detected.Unit is { } unit
            ? UnitAtPath.LayoutFor(unit, normalizedServerPath)
            : await _layoutResolver.ResolveAsync(
                token, owner, repo, @ref ?? string.Empty, normalizedServerPath, cancellationToken);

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

        // A multi-project solution keeps appsettings.json inside the startup project, and the
        // deployment is rooted at the directory above it — which is also the directory the wizard
        // sends, because that is where the build runs. TicketHub's scan read the repository root,
        // found nothing, and reported that an app needing a connection string, a JWT signing key
        // and two storage credentials needs no configuration at all. A detected unit's layout
        // already starts at the startup project, so the locator's guess belongs to the legacy path.
        if (detected.Unit is null)
        {
            appsettings ??= await _projectLocator.ReadProjectFileAsync(
                token, owner, repo, @ref, normalizedServerPath ?? string.Empty, "appsettings.json", cancellationToken);
        }

        var readme = (await FindNearestAsync(token, owner, repo, readRef, layout,
            ["README.md"], cancellationToken))?.Content;

        var scan = _envVarDetector.Detect(new EnvScanInputs(
            ComposeContent: compose,
            DotEnvExampleContent: dotEnv,
            AppsettingsContent: appsettings,
            ReadmeContent: readme));

        var suggestions = await BuildEnvSuggestionsAsync(userId, scan.Variables, cancellationToken);

        // Two ways to be untrustworthy, and they are not the same. The layout being inconclusive
        // means the repository could not be listed at all; the scan being inconclusive means it was
        // listed but none of the files existed. Either makes an empty result unsafe to deploy on.
        // A third: detection could not see the whole repository and found no server here, so the
        // older reading may simply be looking in the wrong place.
        var inconclusive = scan.IsInconclusive || layout.IsInconclusive
            || (detected.Unit is null && detected.Result?.IsInconclusive == true);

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
                        c.Kind == Data.Entities.CredentialKind.Deployment)
            .ToListAsync(cancellationToken);

        // Only when unambiguous, for the same reason the storage suggestions are: picking between
        // two Coolify servers is how an app is handed a token for the wrong one.
        if (coolify.Count != 1)
        {
            return resolved;
        }

        var payload = Core.Providers.CoolifyCredentialStorage.TryParse(_encryption.Decrypt(coolify[0].TokenEncrypted));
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

        var payload = Core.Providers.StorageCredentialStorage.TryParse(_encryption.Decrypt(credentials[0].TokenEncrypted));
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
                    new Core.Providers.ProviderCredentials(_encryption.Decrypt(credentials[0].TokenEncrypted)),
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
    /// Detects the frontend build profile for a given folder (Angular vs. plain package.json),
    /// reading <c>angular.json</c>/<c>package.json</c> to infer build/install commands and output dir.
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
        if (detected.Unit is { } unit)
        {
            var part = DetectionPlanProjector.WebsitePart(unit, preferCoolify: true);
            return Ok(new
            {
                rootDirectory = part.RootDirectory,
                buildCommand = part.BuildCommand,
                installCommand = part.InstallCommand,
                outputDirectory = part.OutputDirectory,
                framework = part.Framework,
                detection = detected.Block,
                evidence = detected.Evidence,
                unitPath = detected.UnitPath
            });
        }

        var angularPath = string.IsNullOrEmpty(normalizedPath) ? "angular.json" : $"{normalizedPath}/angular.json";
        var packagePath = string.IsNullOrEmpty(normalizedPath) ? "package.json" : $"{normalizedPath}/package.json";

        var angularJson = await _gitHubService.GetFileContentAsync(token, owner, repo, angularPath, @ref, cancellationToken);
        var packageJson = await _gitHubService.GetFileContentAsync(token, owner, repo, packagePath, @ref, cancellationToken);
        var profile = _buildDetector.Detect(normalizedPath, angularJson, packageJson);

        return Ok(new
        {
            rootDirectory = profile.RootDirectory,
            buildCommand = profile.BuildCommand,
            installCommand = profile.InstallCommand,
            outputDirectory = profile.OutputDirectory,
            framework = profile.Framework,
            detection = detected.Block,
            evidence = detected.Evidence,
            unitPath = detected.UnitPath
        });
    }

    /// <summary>
    /// Detects the backend build profile for a given folder (.NET/Node/Dockerfile-based), used to
    /// pre-fill the server deploy target's build/start commands and framework.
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
        if (detected.Unit is { } unit)
        {
            var part = DetectionPlanProjector.ServerPart(detected.Result!, unit, preferCoolify: true);
            return Ok(new
            {
                rootDirectory = part.RootDirectory,
                buildCommand = part.BuildCommand,
                installCommand = part.InstallCommand,
                startCommand = part.StartCommand,
                framework = part.Framework,
                dockerfilePath = part.DockerfilePath,
                serviceDirectory = part.ServiceDirectory,
                detection = detected.Block,
                evidence = detected.Evidence,
                unitPath = detected.UnitPath
            });
        }

        var profile = await _serverBuildProfileDiscovery.DiscoverAsync(
            token, owner, repo, normalizedPath, @ref, cancellationToken);

        return Ok(new
        {
            rootDirectory = profile.RootDirectory,
            buildCommand = profile.BuildCommand,
            installCommand = profile.InstallCommand,
            startCommand = profile.StartCommand,
            framework = profile.Framework,
            dockerfilePath = profile.DockerfilePath,
            serviceDirectory = profile.ServiceDirectory,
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
        if (detected.Unit is { } unit)
        {
            var requirement = await _detectionPlan.DatabaseRequirementForAsync(
                token, owner, repo, detected.Result!, detected.Snapshot, UnitAtPath.LayoutFor(unit, normalizedPath), cancellationToken);
            return Ok(DatabaseRequirementResponse(requirement, detected));
        }

        var dockerCompose = await ReadFirstExistingFileAsync(
            token,
            owner,
            repo,
            ["docker-compose.yml", "docker-compose.yaml"],
            @ref,
            cancellationToken);
        // A multi-project solution roots everything at the directory holding all the projects, and
        // that directory has a .sln and no appsettings.json. Reading the app's config where the
        // build runs rather than where the project is answered "needs no database" about TicketHub,
        // whose startup runs migrations — so the plan provisioned none.
        var project = await _projectLocator.LocateAsync(token, owner, repo, @ref, normalizedPath, cancellationToken);
        var configDirectory = project is null
            ? normalizedPath
            : Combine(normalizedPath, project.Directory);

        var appsettings = await _gitHubService.GetFileContentAsync(
            token,
            owner,
            repo,
            Combine(configDirectory, "appsettings.json"),
            @ref,
            cancellationToken);
        var prismaPaths = new List<string> { "prisma/schema.prisma" };
        if (!string.IsNullOrEmpty(normalizedPath))
        {
            prismaPaths.Add($"{normalizedPath}/prisma/schema.prisma");
        }

        var prismaSchema = await ReadFirstExistingFileAsync(
            token,
            owner,
            repo,
            prismaPaths,
            @ref,
            cancellationToken);

        // The driver package is where a .NET app names its database when its committed connection
        // string is empty, which is the only connection string worth committing.
        var projectFiles = project is null ? null : new[] { project.Content };
        var profile = _databaseRequirementDetector.Detect(dockerCompose, appsettings, prismaSchema, projectFiles);
        return Ok(DatabaseRequirementResponse(profile, detected));
    }

    private static object DatabaseRequirementResponse(DatabaseRequirementProfile profile, ScanDetection detected) => new
    {
        requiresPostgres = profile.RequiresPostgres,
        requiresRedis = profile.RequiresRedis,
        connectionStringKeys = profile.ConnectionStringKeys,
        postgresDatabaseName = profile.PostgresDatabaseName,
        detection = detected.Block
    };

    /// <summary>Joins two repo-relative path segments, either of which may be the repository root.</summary>
    private static string Combine(string left, string right)
    {
        var start = left.Trim().Trim('/');
        var end = right.Trim().Trim('/');

        if (string.IsNullOrEmpty(start))
        {
            return end;
        }

        return string.IsNullOrEmpty(end) ? start : $"{start}/{end}";
    }

    private async Task<string?> ReadFirstExistingFileAsync(
        string token,
        string owner,
        string repo,
        IReadOnlyList<string> paths,
        string? gitRef,
        CancellationToken cancellationToken)
    {
        foreach (var path in paths)
        {
            var content = await _gitHubService.GetFileContentAsync(token, owner, repo, path, gitRef, cancellationToken);
            if (!string.IsNullOrWhiteSpace(content))
            {
                return content;
            }
        }

        return null;
    }

    private async Task<string> GetGitHubTokenAsync(CancellationToken cancellationToken)
    {
        var userId = _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
        var user = await _db.Users.FirstAsync(u => u.Id == userId, cancellationToken);
        return _encryption.Decrypt(user.GitHubTokenEncrypted);
    }
}
