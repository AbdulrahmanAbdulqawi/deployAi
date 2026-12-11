using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Platform;

/// <summary>
/// Builds the dedicated servers the operator switched on (plan item 6.5, owner decision D-Q) and waits
/// for Coolify to validate them. Enqueued when one is switched on, and every few minutes after, so a run
/// that stopped anywhere — Coolify down, the process restarted mid-create — is picked up by the next.
/// </summary>
/// <remarks>
/// <para>
/// The create is billable, so every path that could buy a second server is closed: the server's name is
/// fixed per user and looked up before any create; a lookup that could not look creates nothing; a create
/// with no verdict stops for the operator (Failed), since the VM may exist at Hetzner where the lookup cannot
/// see it, and is retried only when the operator switches it on again; the uuid is saved the moment Coolify
/// names it; and runs never overlap (<see cref="DisableConcurrentExecutionAttribute"/> on the one method
/// both the schedule and the switch-on enqueue).
/// </para>
/// <para>
/// A server that is ready is not re-checked here. Whether it is still usable later is the hourly sweep's
/// question, and is not asked yet (recorded in docs/plan-progress.md, 6.5).
/// </para>
/// </remarks>
public sealed class DedicatedServerProvisioningJob
{
    /// <summary>How long Coolify gets to validate a new server before the operator is told it failed.</summary>
    public static readonly TimeSpan ProvisioningDeadline = TimeSpan.FromMinutes(30);

    private const int NoteMaxLength = 1000;

    private readonly DeployAIDbContext _db;
    private readonly IDedicatedServerProvisioning _servers;
    private readonly PlatformOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<DedicatedServerProvisioningJob> _logger;

    public DedicatedServerProvisioningJob(
        DeployAIDbContext db,
        IDedicatedServerProvisioning servers,
        IOptions<PlatformOptions> options,
        TimeProvider clock,
        ILogger<DedicatedServerProvisioningJob> logger)
    {
        _db = db;
        _servers = servers;
        _options = options.Value;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Moves every wanted or building server one step on. One user's failure never stops another's.</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var pending = await _db.DedicatedServers
            .Where(s => s.State == DedicatedServerState.Requested || s.State == DedicatedServerState.Provisioning)
            .ToListAsync(cancellationToken);
        if (pending.Count == 0)
        {
            return;
        }

        if (!_options.Enabled)
        {
            _logger.LogWarning("{Count} dedicated server(s) are switched on, but DeployAt's own servers are not configured.", pending.Count);
            return;
        }

        var credentials = new ProviderCredentials(_options.SerializedCoolifyCredentials());
        foreach (var server in pending)
        {
            try
            {
                await AdvanceAsync(server, credentials, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The run's own fault, not the server's: it stays where it was and the next run tries again.
                _logger.LogError(ex, "Dedicated server {Name} for user {UserId} could not be advanced.", server.ServerName, server.UserId);
                Note(server, $"The last run stopped on an error of DeployAt's own ({ex.GetType().Name}); the next run tries again.");
            }

            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task AdvanceAsync(DedicatedServer server, ProviderCredentials credentials, CancellationToken cancellationToken)
    {
        server.LastCheckedAt = _clock.GetUtcNow();
        if (server.State == DedicatedServerState.Requested && !await CreateOrAdoptAsync(server, credentials, cancellationToken))
        {
            return;
        }

        if (server.State != DedicatedServerState.Provisioning || string.IsNullOrWhiteSpace(server.ServerUuid))
        {
            return;
        }

        var check = await _servers.CheckServerAsync(credentials, server.ServerUuid, cancellationToken);
        switch (check.Readiness)
        {
            case DedicatedServerReadiness.Usable:
                server.State = DedicatedServerState.Ready;
                server.ReadyAt = _clock.GetUtcNow();
                Note(server, check.Detail);
                _logger.LogInformation("Dedicated server {Uuid} for user {UserId} is ready.", server.ServerUuid, server.UserId);
                return;

            case DedicatedServerReadiness.Missing:
                // Forgotten, so switching on again buys a new one rather than waiting on a server that is gone.
                var gone = server.ServerUuid;
                server.ServerUuid = null;
                Fail(server, $"Coolify no longer has server {gone}; it was removed before it became usable. Switch it on again to create a new one.");
                return;

            case DedicatedServerReadiness.Unreachable:
                // Says nothing about the server; not a reason to fail it.
                Note(server, check.Detail);
                return;

            default:
                var started = server.ProvisioningStartedAt ?? server.LastCheckedAt!.Value;
                if (_clock.GetUtcNow() - started >= ProvisioningDeadline)
                {
                    // The server is kept: switching on again waits on it, never buys a second.
                    Fail(server,
                        $"Coolify has not validated server {server.ServerUuid} within {ProvisioningDeadline.TotalMinutes:0} minutes ({check.Detail}). " +
                        "Look at the server in Coolify, then switch it on again to keep waiting.");
                    return;
                }

                Note(server, check.Detail);
                return;
        }
    }

    /// <summary>True when the server now has a uuid and is waiting on Coolify's validation.</summary>
    private async Task<bool> CreateOrAdoptAsync(DedicatedServer server, ProviderCredentials credentials, CancellationToken cancellationToken)
    {
        if (!_options.DedicatedEnabled)
        {
            Note(server, "Dedicated servers are not configured: set " + string.Join(", ", _options.DedicatedKeyNames()) + ".");
            return false;
        }

        // A run that created the server and then lost the answer finds it here, by name.
        var lookup = await _servers.FindServerByNameAsync(credentials, server.ServerName, cancellationToken);
        if (!lookup.Looked)
        {
            Note(server, $"{lookup.Detail} Nothing was created; the next run looks again.");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(lookup.ServerUuid))
        {
            await StartProvisioningAsync(server, lookup.ServerUuid, lookup.Detail, cancellationToken);
            return true;
        }

        var created = await _servers.CreateHetznerServerAsync(credentials, new DedicatedServerRequest(
            server.ServerName,
            _options.HetznerCloudTokenUuid!.Trim(),
            _options.DedicatedLocation!.Trim(),
            _options.DedicatedServerType!.Trim(),
            _options.ImageId(),
            _options.PrivateKeyUuid!.Trim(),
            DedicatedServerCloudInit.Script,
            _options.FirewallIds()), cancellationToken);

        switch (created.Outcome)
        {
            case DedicatedServerCreateOutcome.Created:
                await StartProvisioningAsync(server, created.ServerUuid!, created.Detail, cancellationToken);
                return true;
            case DedicatedServerCreateOutcome.Refused:
                Fail(server, created.Detail);
                return false;
            default:
                // No verdict: a 5xx or a lost answer can come after Hetzner made the VM and before Coolify
                // recorded it. The name lookup asks only Coolify, so it cannot find that VM, and the next run
                // would buy a second one (review of 6.5). Stopped for the operator instead; switching it on
                // again is the explicit retry, after Hetzner has been checked.
                Fail(server,
                    $"{created.Detail} A server named {server.ServerName} may now exist at Hetzner without Coolify knowing it. " +
                    "Check Hetzner's console for it (delete it, or add it to Coolify), then switch it on again to retry.");
                return false;
        }
    }

    private async Task StartProvisioningAsync(DedicatedServer server, string uuid, string detail, CancellationToken cancellationToken)
    {
        server.ServerUuid = uuid;
        server.State = DedicatedServerState.Provisioning;
        server.ProvisioningStartedAt = _clock.GetUtcNow();
        Note(server, detail);
        // Saved before anything else is asked: a billable server whose id was lost is the one thing a
        // crash here must not cost.
        await _db.SaveChangesAsync(cancellationToken);
    }

    private void Fail(DedicatedServer server, string reason)
    {
        server.State = DedicatedServerState.Failed;
        server.FailureReason = Trim(reason);
        Note(server, reason);
        _logger.LogWarning("Dedicated server {Name} for user {UserId} failed: {Reason}", server.ServerName, server.UserId, reason);
    }

    private static void Note(DedicatedServer server, string note) => server.LastNote = Trim(note);

    private static string Trim(string value) => value.Length > NoteMaxLength ? value[..NoteMaxLength] : value;
}

/// <summary>
/// What a dedicated server runs on its first boot (plan item 6.5, docs/14 Phase 6 "with cloud-init").
/// </summary>
/// <remarks>
/// <para>
/// Hardening that does not get in Coolify's way. Coolify reaches the server as root with its own key
/// (docs/research/coolify-api.md §6) and installs Docker itself, so root login stays possible by key
/// (<c>prohibit-password</c>, never <c>no</c>) and nothing here installs or configures Docker.
/// </para>
/// <para>
/// No host firewall (ufw): Docker writes its own iptables rules ahead of it, so ufw would look closed
/// and not be. Ports are closed by the Hetzner firewalls in <c>Platform__DedicatedFirewallIds</c>, which
/// sit outside the host. Holds no secret: the script is visible in Hetzner's console.
/// </para>
/// </remarks>
public static class DedicatedServerCloudInit
{
    public const string Script = """
        #cloud-config
        package_update: true
        package_upgrade: true
        packages:
          - unattended-upgrades
          - fail2ban
        write_files:
          - path: /etc/ssh/sshd_config.d/10-deployat.conf
            permissions: '0644'
            content: |
              PasswordAuthentication no
              KbdInteractiveAuthentication no
              PermitRootLogin prohibit-password
              X11Forwarding no
              MaxAuthTries 3
          - path: /etc/apt/apt.conf.d/20auto-upgrades
            permissions: '0644'
            content: |
              APT::Periodic::Update-Package-Lists "1";
              APT::Periodic::Unattended-Upgrade "1";
          - path: /etc/fail2ban/jail.d/sshd.local
            permissions: '0644'
            content: |
              [sshd]
              enabled = true
              maxretry = 5
              bantime = 1h
          - path: /etc/sysctl.d/90-deployat.conf
            permissions: '0644'
            content: |
              net.ipv4.conf.all.accept_redirects = 0
              net.ipv6.conf.all.accept_redirects = 0
              net.ipv4.conf.all.send_redirects = 0
              net.ipv4.tcp_syncookies = 1
        runcmd:
          - sysctl --system
          - systemctl enable --now fail2ban
          - systemctl restart ssh || systemctl restart sshd

        """;
}
