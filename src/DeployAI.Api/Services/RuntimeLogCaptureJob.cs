using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services;

/// <summary>How the first minutes of a release's runtime output are kept (plan item 4.37).</summary>
public sealed class RuntimeLogCaptureOptions
{
    public const string SectionName = "Deployments:RuntimeLogCapture";

    /// <summary>How long after the deploy the last read happens; zero reads at once, without waiting.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How many reads are spread across <see cref="Window"/>; the first is immediate.</summary>
    public int Reads { get; set; } = 3;

    /// <summary>How many lines each read asks the provider for.</summary>
    public int LinesPerRead { get; set; } = 500;

    /// <summary>How many lines are kept in all, per release.</summary>
    public int MaxLines { get; set; } = 500;
}

/// <summary>
/// Copies the first minutes of a release's runtime (container) output into that release's deploy log,
/// each line prefixed <see cref="Prefix"/> (plan item 4.37).
/// </summary>
/// <remarks>
/// The container's own output is the only place a crash explains itself, and it is the first thing
/// to disappear: Coolify stops and removes a container that fails its deploy health check, and the
/// next deploy replaces one that crash-looped. After either, <c>/logs</c> reads some other container
/// or answers "Application is not running", and the release that failed has nothing left to say why.
/// The deploy log belongs to the release and outlives both, so the output is kept there.
/// <para>
/// A follow-up Hangfire job rather than a step of the deploy: the window is minutes long, and the
/// deploy is marked live without waiting for it. Every read is advisory, and a read that fails
/// writes one <see cref="CouldNotReadPrefix"/> line rather than silence -- "the app logged nothing"
/// and "DeployAt could not look" are different answers.
/// </para>
/// <para>
/// Reads overlap (each asks for the container's last lines), so each keeps only what follows the
/// lines already captured. A retried job resumes from what the log already holds. A compose app's
/// output is only its first container's -- the provider reads one (docs/gaps/runtime-diagnostics.md).
/// </para>
/// </remarks>
public sealed class RuntimeLogCaptureJob
{
    public const string Prefix = "[runtime] ";
    public const string CouldNotReadPrefix = Prefix + "could not read the app's logs: ";

    private readonly DeployAIDbContext _db;
    private readonly IProviderRuntimeLogsFactory _runtimeLogsFactory;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly RuntimeLogCaptureOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<RuntimeLogCaptureJob> _logger;

    public RuntimeLogCaptureJob(
        DeployAIDbContext db,
        IProviderRuntimeLogsFactory runtimeLogsFactory,
        IProviderCredentialTokenService tokens,
        IOptions<RuntimeLogCaptureOptions> options,
        TimeProvider time,
        ILogger<RuntimeLogCaptureJob> logger)
    {
        _db = db;
        _runtimeLogsFactory = runtimeLogsFactory;
        _tokens = tokens;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>Entry point invoked by Hangfire, once per release that started a container.</summary>
    public async Task RunAsync(Guid deploymentTargetId, CancellationToken cancellationToken)
    {
        var target = await _db.DeploymentTargets
            .AsNoTracking()
            .Include(t => t.DeployTarget)
            .ThenInclude(dt => dt.Credential)
            .FirstOrDefaultAsync(t => t.Id == deploymentTargetId, cancellationToken);
        var deployTarget = target?.DeployTarget;
        if (target is null || deployTarget is null)
        {
            return;
        }

        var runtimeLogs = _runtimeLogsFactory.GetRuntimeLogs(deployTarget.ProviderName);
        if (runtimeLogs is null)
        {
            return;
        }

        var existing = await _db.DeploymentLogs
            .AsNoTracking()
            .Where(l => l.DeploymentTargetId == deploymentTargetId)
            .OrderBy(l => l.Sequence)
            .Select(l => new { l.Line, l.Sequence })
            .ToListAsync(cancellationToken);
        var sequence = existing.Count == 0 ? 0 : existing.Max(l => l.Sequence);
        var captured = existing
            .Where(l => l.Line.StartsWith(Prefix, StringComparison.Ordinal) &&
                        !l.Line.StartsWith(CouldNotReadPrefix, StringComparison.Ordinal))
            .Select(l => l.Line[Prefix.Length..])
            .ToList();
        var maxLines = Math.Max(1, _options.MaxLines);
        if (captured.Count >= maxLines)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId) || deployTarget.Credential is null)
        {
            await WriteAsync(target.Id, ++sequence, CouldNotReadPrefix + "this app has no container yet.", cancellationToken);
            return;
        }

        var reads = Math.Max(1, _options.Reads);
        var gap = reads > 1 && _options.Window > TimeSpan.Zero
            ? _options.Window / (reads - 1)
            : TimeSpan.Zero;

        string? lastFailure = null;
        var readAnything = false;
        var capped = false;

        for (var read = 0; read < reads && !capped; read++)
        {
            if (read > 0 && gap > TimeSpan.Zero)
            {
                await Task.Delay(gap, _time, cancellationToken);
            }

            string output;
            try
            {
                var token = await _tokens.GetTokenAsync(deployTarget.Credential, cancellationToken);
                output = await runtimeLogs.GetRuntimeLogsAsync(
                    new ProviderCredentials(token), deployTarget.ProviderProjectId!, _options.LinesPerRead, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation(ex, "Could not read runtime output for release {DeploymentTargetId}.", deploymentTargetId);
                lastFailure = ex.Message;
                continue;
            }

            lastFailure = null;
            readAnything = true;
            foreach (var line in NewLines(captured, SplitLines(output)))
            {
                if (captured.Count >= maxLines)
                {
                    capped = true;
                    break;
                }

                captured.Add(line);
                Add(target.Id, ++sequence, Prefix + line);
            }

            // Saved per read, so a reader watching the release sees the output arrive.
            await _db.SaveChangesAsync(cancellationToken);
        }

        if (capped)
        {
            await WriteAsync(target.Id, ++sequence,
                $"{Prefix}stopped keeping this app's output after {maxLines} lines; the rest is only in its live log.",
                cancellationToken);
        }
        else if (lastFailure is not null)
        {
            // The last read failed (or every read did): the container stopped answering, which is
            // itself worth knowing. One line, not one per attempt.
            await WriteAsync(target.Id, ++sequence, CouldNotReadPrefix + lastFailure, cancellationToken);
        }
        else if (readAnything && captured.Count == 0)
        {
            await WriteAsync(target.Id, ++sequence, $"{Prefix}the app wrote nothing to its log after starting.", cancellationToken);
        }
    }

    /// <summary>
    /// The lines of <paramref name="read"/> that follow what was already captured. Each read is the
    /// container's last lines, so its start overlaps the end of the previous one; the longest prefix of
    /// the read that matches the end of what was captured is skipped. Matching by position, not by
    /// content alone, keeps a line the app genuinely repeated -- the same exception twice is two
    /// failures, and the exception check counts them.
    /// </summary>
    internal static IEnumerable<string> NewLines(IReadOnlyList<string> captured, IReadOnlyList<string> read)
    {
        var max = Math.Min(captured.Count, read.Count);
        for (var overlap = max; overlap > 0; overlap--)
        {
            var matches = true;
            for (var i = 0; i < overlap && matches; i++)
            {
                matches = string.Equals(captured[captured.Count - overlap + i], read[i], StringComparison.Ordinal);
            }

            if (matches)
            {
                return read.Skip(overlap);
            }
        }

        return read;
    }

    private static List<string> SplitLines(string output) =>
        string.IsNullOrEmpty(output)
            ? []
            : output.Replace("\r\n", "\n").Split('\n')
                .Select(l => l.TrimEnd('\r'))
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .ToList();

    private async Task WriteAsync(Guid deploymentTargetId, int sequence, string line, CancellationToken cancellationToken)
    {
        Add(deploymentTargetId, sequence, line);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private void Add(Guid deploymentTargetId, int sequence, string line) =>
        _db.DeploymentLogs.Add(new DeploymentLog
        {
            DeploymentTargetId = deploymentTargetId,
            Sequence = sequence,
            Line = line,
            LoggedAt = _time.GetUtcNow()
        });
}
