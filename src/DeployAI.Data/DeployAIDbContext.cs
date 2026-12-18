using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace DeployAI.Data;

public class DeployAIDbContext : DbContext
{
    public DeployAIDbContext(DbContextOptions<DeployAIDbContext> options) : base(options)
    {
    }

    // A deploy target owns its service releases and points back at one of them (DD-8), so deleting a
    // target together with its releases is a cycle EF cannot order: it threw "circular dependency" on
    // every project teardown and target removal once a pointer was set. Every save that deletes a target
    // whose pointer is set therefore nulls those pointers in the database first, in the same transaction,
    // and tells the tracker they are already null so the delete order has no cycle left in it.
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        var pointing = DeletedTargetsPointingAtARelease();
        if (pointing.Count == 0)
            return base.SaveChanges(acceptAllChangesOnSuccess);
        if (!Database.IsRelational())
        {
            ForgetPointers(pointing);
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }

        using var transaction = Database.CurrentTransaction is null ? Database.BeginTransaction() : null;
        var ids = pointing.Select(e => e.Entity.Id).ToList();
        DeployTargets.IgnoreQueryFilters().Where(t => ids.Contains(t.Id))
            .ExecuteUpdate(s => s.SetProperty(t => t.CurrentReleaseId, (Guid?)null));
        ForgetPointers(pointing);
        var written = base.SaveChanges(acceptAllChangesOnSuccess);
        transaction?.Commit();
        return written;
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var pointing = DeletedTargetsPointingAtARelease();
        if (pointing.Count == 0)
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (!Database.IsRelational())
        {
            ForgetPointers(pointing);
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        await using var transaction = Database.CurrentTransaction is null
            ? await Database.BeginTransactionAsync(cancellationToken)
            : null;
        var ids = pointing.Select(e => e.Entity.Id).ToList();
        await DeployTargets.IgnoreQueryFilters().Where(t => ids.Contains(t.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CurrentReleaseId, (Guid?)null), cancellationToken);
        ForgetPointers(pointing);
        var written = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return written;
    }

    private List<EntityEntry<DeployTarget>> DeletedTargetsPointingAtARelease()
    {
        ChangeTracker.DetectChanges();
        return ChangeTracker.Entries<DeployTarget>()
            .Where(e => e.State == EntityState.Deleted
                && e.Property(t => t.CurrentReleaseId).OriginalValue is not null)
            .ToList();
    }

    private static void ForgetPointers(IEnumerable<EntityEntry<DeployTarget>> entries)
    {
        foreach (var entry in entries)
        {
            var pointer = entry.Property(t => t.CurrentReleaseId);
            pointer.CurrentValue = null;
            pointer.OriginalValue = null;
        }
    }

    /// <summary>
    /// Marks a tracked target removed (owner decision D-G) and takes it out of its project's in-memory
    /// collection, so a caller still holding the project (the orchestrator building this run's targets)
    /// no longer sees it. The row and its runs stay; the query filter hides it from then on.
    /// </summary>
    /// <remarks>
    /// The target's domains go with it, as they did when the delete cascaded them away. Kept, they stayed
    /// listed on the project and the hourly sweep kept probing their certificate and DNS, so an app the
    /// user had removed went on producing warnings once those probes failed: nothing reading
    /// <see cref="ProjectDomains"/> joins through the target, so the filter never hid them. As before,
    /// a DNS record DeployAt wrote for such a domain is not released.
    /// </remarks>
    public async Task SoftRemoveTargetAsync(
        Project project, DeployTarget target, DateTimeOffset removedAt, CancellationToken cancellationToken = default)
    {
        var domains = await ProjectDomains
            .Where(d => d.DeployTargetId == target.Id)
            .ToListAsync(cancellationToken);
        ProjectDomains.RemoveRange(domains);

        target.RemovedAt = removedAt;
        project.DeployTargets.Remove(target);

        // Out of a required relationship's collection the target is an orphan, and EF deletes orphans:
        // left alone, the save would delete the row and the database cascade would take the history this
        // method exists to keep. Let EF see the removal now, without cascading to any tracked runs, then
        // put the row back to an update.
        var cascade = ChangeTracker.CascadeDeleteTiming;
        ChangeTracker.CascadeDeleteTiming = CascadeTiming.Never;
        try
        {
            ChangeTracker.DetectChanges();
        }
        finally
        {
            ChangeTracker.CascadeDeleteTiming = cascade;
        }

        Entry(target).State = EntityState.Modified;
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<ProviderCredential> ProviderCredentials => Set<ProviderCredential>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<DeployTarget> DeployTargets => Set<DeployTarget>();
    public DbSet<Deployment> Deployments => Set<Deployment>();
    public DbSet<DeploymentTarget> DeploymentTargets => Set<DeploymentTarget>();
    public DbSet<DeploymentLog> DeploymentLogs => Set<DeploymentLog>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<AgentMemoryFile> AgentMemoryFiles => Set<AgentMemoryFile>();
    public DbSet<NotificationPreference> NotificationPreferences => Set<NotificationPreference>();
    public DbSet<ProjectDomain> ProjectDomains => Set<ProjectDomain>();
    public DbSet<DomainPurchase> DomainPurchases => Set<DomainPurchase>();
    public DbSet<ProjectVerificationRun> ProjectVerificationRuns => Set<ProjectVerificationRun>();
    public DbSet<ProjectVerificationCheckResult> ProjectVerificationCheckResults => Set<ProjectVerificationCheckResult>();
    public DbSet<ProjectCheckState> ProjectCheckStates => Set<ProjectCheckState>();
    public DbSet<TargetConfigManifest> TargetConfigManifests => Set<TargetConfigManifest>();
    public DbSet<RepositorySnapshotRecord> RepositorySnapshots => Set<RepositorySnapshotRecord>();
    public DbSet<ProjectSpecOverride> SpecOverrides => Set<ProjectSpecOverride>();
    public DbSet<Service> Services => Set<Service>();
    public DbSet<DeployEnvironment> Environments => Set<DeployEnvironment>();
    public DbSet<RemovalProposal> RemovalProposals => Set<RemovalProposal>();
    public DbSet<Datastore> Datastores => Set<Datastore>();
    public DbSet<Volume> Volumes => Set<Volume>();
    public DbSet<PlatformApplication> PlatformApplications => Set<PlatformApplication>();
    public DbSet<DedicatedServer> DedicatedServers => Set<DedicatedServer>();
    public DbSet<PlatformDnsRecord> PlatformDnsRecords => Set<PlatformDnsRecord>();
    public DbSet<SourceUpload> SourceUploads => Set<SourceUpload>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("users");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.GitHubId).IsUnique();
            entity.Property(e => e.GitHubLogin).IsRequired();
        });

        modelBuilder.Entity<ProviderCredential>(entity =>
        {
            entity.ToTable("provider_credentials");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.ProviderName, e.Label }).IsUnique();
            // Stored as a string so the column stays readable and new kinds can be added
            // without renumbering; existing rows default to Deployment.
            entity.Property(e => e.Kind)
                .HasConversion<string>()
                .HasMaxLength(32)
                .HasDefaultValue(CredentialKind.Deployment);
            entity.Property(e => e.RememberedServerUuid).HasMaxLength(128);
            entity.Property(e => e.PlatformDestinationUuid).HasMaxLength(64);
            entity.Property(e => e.RememberedGithubAppUuid).HasMaxLength(128);
            entity.HasOne(e => e.User).WithMany(u => u.ProviderCredentials).HasForeignKey(e => e.UserId);
        });

        modelBuilder.Entity<PlatformApplication>(entity =>
        {
            entity.ToTable("platform_applications");
            entity.HasKey(e => e.Id);
            // One owner per application: a uuid recorded against two users would authorise both.
            entity.HasIndex(e => e.ApplicationUuid).IsUnique();
            entity.HasIndex(e => e.UserId);
            entity.Property(e => e.ApplicationUuid).HasMaxLength(128).IsRequired();
            entity.HasOne(e => e.User).WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DedicatedServer>(entity =>
        {
            entity.ToTable("dedicated_servers");
            entity.HasKey(e => e.Id);
            // One per user (plan item 6.5): a second row would let two runs each buy a server.
            entity.HasIndex(e => e.UserId).IsUnique();
            entity.Property(e => e.State).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.ServerName).HasMaxLength(63).IsRequired();
            entity.Property(e => e.ServerUuid).HasMaxLength(128);
            entity.Property(e => e.FailureReason).HasMaxLength(1000);
            entity.Property(e => e.LastNote).HasMaxLength(1000);
            entity.HasOne(e => e.User).WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlatformDnsRecord>(entity =>
        {
            entity.ToTable("platform_dns_records");
            entity.HasKey(e => e.Id);
            // Unique across every user (plan item 6.6): one address can never be given to two apps, whatever
            // the allocator gets wrong or however two first deploys race. No foreign keys on purpose: the row
            // must outlive its target and project until the record it names has been deleted.
            entity.HasIndex(e => e.Label).IsUnique();
            entity.HasIndex(e => e.Hostname).IsUnique();
            entity.HasIndex(e => e.DeployTargetId).IsUnique();
            entity.Property(e => e.Label).HasMaxLength(63).IsRequired();
            entity.Property(e => e.Hostname).HasMaxLength(253).IsRequired();
            entity.Property(e => e.ZoneId).HasMaxLength(128);
            entity.Property(e => e.RecordId).HasMaxLength(128);
            entity.Property(e => e.Address).HasMaxLength(64);
        });

        modelBuilder.Entity<SourceUpload>(entity =>
        {
            entity.ToTable("source_uploads");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.UserId);
            entity.Property(e => e.Name).HasMaxLength(100).IsRequired();
            entity.Property(e => e.DefaultBranch).HasMaxLength(100).IsRequired();
            // Two deploys of one app can each commit a generated file; without this the second would move
            // the branch back over the first one's commit.
            entity.Property(e => e.Revision).IsConcurrencyToken();
            entity.HasOne(e => e.User).WithMany().HasForeignKey(e => e.UserId);
        });

        modelBuilder.Entity<Project>(entity =>
        {
            entity.ToTable("projects");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => new { e.GitHubRepoFullName, e.AutoDeployEnabled });
            entity.HasOne(e => e.User).WithMany(u => u.Projects).HasForeignKey(e => e.UserId);
        });

        modelBuilder.Entity<DeployTarget>(entity =>
        {
            entity.ToTable("deploy_targets");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.ProjectId);
            // A removed app is soft-removed (owner decision D-G): hidden from every query, so nothing
            // deploys, reconciles or lists it again, while its row keeps its runs and their logs. Before,
            // removal deleted the target and the cascade took that history with it. The filter also
            // empties a required navigation to it (an Include drops the dependent row), so:
            // - Ignore the filter, because they show or settle history: DeploymentsController's list,
            //   detail and logs; DeploymentRestoreService's lookups (to say "this app was removed");
            //   GitHubReleaseStatusReporter's release load (a commit status for a run already recorded);
            //   DeploymentOrchestrator.SkipRunOfRemovedTargetAsync (a run queued before the removal is
            //   skipped, not left pending); SaveChanges' release-pointer nulling (teardown must see removed
            //   rows); and ProjectTeardownService, which deletes removed rows with the project.
            // - Keep the filter, because acting on a removed app is wrong: ReleaseRollbackService (lists
            //   live targets only, and a rollback or release of a removed app finds nothing),
            //   DeploymentFixService (a fix for a removed app's run reports the target not found),
            //   GitHubReleaseStatusReporter.FindPreviousLiveUrlAsync (never points at a removed app), the
            //   orchestrator, reconcile and every check.
            // - Rows keyed to a target but read without joining it are not hidden by the filter:
            //   SoftRemoveTargetAsync deletes its ProjectDomains (listed and probed hourly otherwise);
            //   TargetConfigManifests stay, read only through a live target.
            // A pull request's preview (plan item 5.4) is a copy of each production app in an environment
            // of its own, recorded as targets of that environment. Hidden here for the same reason as a
            // removed app: every production reader -- the orchestrator, coalescer, run gate, rollback,
            // reconcile, the hourly checks, the dashboard -- would otherwise deploy, wire or report a
            // preview as if it were the app. Only PreviewDeployJob and the teardown read them, past the filter.
            entity.HasQueryFilter(e => e.RemovedAt == null
                                       && (e.EnvironmentId == null || e.Environment!.Kind != DeployEnvironment.PreviewKind));
            entity.HasOne(e => e.Project).WithMany(p => p.DeployTargets).HasForeignKey(e => e.ProjectId);
            entity.HasOne(e => e.Credential).WithMany(c => c.DeployTargets).HasForeignKey(e => e.CredentialId);
            // A target outlives its service and environment rows: deleting either unlinks the target
            // rather than deleting it (and losing track of the app it points at on the provider) or
            // refusing the delete. Nullable because every target that predates the app model has
            // neither until a deploy links it.
            entity.HasOne(e => e.Service).WithMany(s => s.DeployTargets).HasForeignKey(e => e.ServiceId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.Environment).WithMany(v => v.DeployTargets).HasForeignKey(e => e.EnvironmentId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(e => e.ServiceId);
            entity.HasIndex(e => e.EnvironmentId);
            entity.Property(e => e.CoolifyProjectUuid).HasMaxLength(64);
            entity.Property(e => e.CoolifyEnvironmentUuid).HasMaxLength(64);
            entity.Property(e => e.CoolifyServerUuid).HasMaxLength(64);
            entity.Property(e => e.CoolifyDestinationUuid).HasMaxLength(64);
            // Production's release pointer (DD-8). One-directional: a release does not list the targets
            // pointing at it. Deleting the release unlinks the target rather than deleting it.
            entity.HasOne(e => e.CurrentRelease).WithMany().HasForeignKey(e => e.CurrentReleaseId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<DeployEnvironment>(entity =>
        {
            entity.ToTable("environments");
            entity.HasKey(e => e.Id);
            // Two environments called "production" in one project would make "deploy to production"
            // ambiguous.
            entity.HasIndex(e => new { e.ProjectId, e.Name }).IsUnique();
            entity.Property(e => e.Name).IsRequired().HasMaxLength(63);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(32);
            entity.Property(e => e.State).IsRequired().HasMaxLength(32);
            entity.Property(e => e.CoolifyEnvironmentName).HasMaxLength(255);
            entity.Property(e => e.CoolifyEnvironmentUuid).HasMaxLength(64);
            entity.Property(e => e.HeadBranch).HasMaxLength(255);
            entity.Property(e => e.HeadSha).HasMaxLength(64);
            entity.Property(e => e.TeardownNote).HasMaxLength(2000);
            entity.Property(e => e.PreviewUrl).HasMaxLength(2048);
            entity.Property(e => e.StateReason).HasMaxLength(1024);
            entity.HasOne(e => e.Project).WithMany(p => p.Environments).HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Service>(entity =>
        {
            entity.ToTable("services");
            entity.HasKey(e => e.Id);
            // The name is what references resolve against; two services sharing one would make every
            // reference to it ambiguous.
            entity.HasIndex(e => new { e.ProjectId, e.Name }).IsUnique();
            // How a deploy finds the service for a detected unit and process.
            entity.HasIndex(e => new { e.ProjectId, e.UnitPath, e.ProcessName });
            entity.Property(e => e.Name).IsRequired().HasMaxLength(63);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(32);
            entity.Property(e => e.UnitPath).HasMaxLength(512);
            entity.Property(e => e.Origin).IsRequired().HasMaxLength(32);
            entity.Property(e => e.ProcessName).HasMaxLength(128);
            entity.Property(e => e.CronSchedule).HasMaxLength(128);
            entity.Property(e => e.UserKind).HasMaxLength(32);
            entity.Property(e => e.KindNotice).HasMaxLength(512);
            entity.Property(e => e.EnvBindingsJson).IsRequired().HasDefaultValue("[]");
            entity.HasOne(e => e.Project).WithMany(p => p.Services).HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Datastore>(entity =>
        {
            entity.ToTable("datastores");
            entity.HasKey(e => e.Id);
            // The name is what references resolve against; two datastores sharing one would make every
            // reference to it ambiguous.
            entity.HasIndex(e => new { e.ProjectId, e.Name }).IsUnique();
            // How a deploy finds the row for a database target.
            entity.HasIndex(e => new { e.ProjectId, e.DeployTargetId });
            // A pull request's preview gets its own empty database (plan item 5.5), recorded as a row of the
            // preview environment. Hidden for the reason preview targets are: the app-model sync, the
            // datastore ensure and Settings would otherwise bind, provision or list a preview's database as
            // production's. PreviewDeployJob and the teardown read past the filter.
            entity.HasQueryFilter(e => e.EnvironmentId == null || e.Environment!.Kind != DeployEnvironment.PreviewKind);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Engine).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Version).HasMaxLength(64);
            entity.Property(e => e.Origin).IsRequired().HasMaxLength(32);
            entity.Property(e => e.DeclaredIn).HasMaxLength(512);
            entity.HasOne(e => e.Project).WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Environment).WithMany().HasForeignKey(e => e.EnvironmentId)
                .OnDelete(DeleteBehavior.SetNull);
            // Deleting a database target keeps its row, and with it the name: the next database of that
            // engine must not inherit "postgres" and silently take over every reference to it.
            entity.HasOne(e => e.DeployTarget).WithMany().HasForeignKey(e => e.DeployTargetId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Volume>(entity =>
        {
            entity.ToTable("volumes");
            entity.HasKey(e => e.Id);
            // Two volumes mounted at one path in one service would shadow each other: the second would
            // silently hide the first one's data.
            entity.HasIndex(e => new { e.ProjectId, e.ServiceId, e.MountPath }).IsUnique();
            entity.HasIndex(e => e.ProjectId);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
            entity.Property(e => e.MountPath).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Origin).IsRequired().HasMaxLength(32);
            entity.Property(e => e.DeclaredIn).HasMaxLength(512);
            entity.Property(e => e.ProviderStorageId).HasMaxLength(256);
            entity.HasOne(e => e.Project).WithMany(p => p.Volumes).HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
            // Deleting a service or a target keeps the row: it may still hold the provider storage id,
            // the only proof that the data on the provider is DeployAt's to propose removing.
            entity.HasOne(e => e.Service).WithMany().HasForeignKey(e => e.ServiceId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.DeployTarget).WithMany().HasForeignKey(e => e.DeployTargetId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<RemovalProposal>(entity =>
        {
            entity.ToTable("removal_proposals");
            entity.HasKey(e => e.Id);
            // One row per removal in its scope. DeployTargetId is nullable and PostgreSQL treats NULLs
            // as distinct in a unique index (the Npgsql default), so the database enforces uniqueness for
            // target-scoped rows only, and RemovalConsentService keeps project-wide rows unique by
            // matching on (project, kind, null target, subject) before inserting. Deleting a target
            // cascades to its proposals: SetNull would move them into the project-wide scope, where an
            // approval given for one target's removal would read as approved for the whole project.
            entity.HasIndex(e => new { e.ProjectId, e.Kind, e.DeployTargetId, e.Subject }).IsUnique();
            entity.HasIndex(e => new { e.ProjectId, e.Status });
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Subject).IsRequired().HasMaxLength(512);
            entity.Property(e => e.Reason).IsRequired().HasMaxLength(2000);
            entity.Property(e => e.Outcome).HasMaxLength(2000);
            entity.HasOne(e => e.Project).WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.DeployTarget).WithMany().HasForeignKey(e => e.DeployTargetId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Service).WithMany().HasForeignKey(e => e.ServiceId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.DecidedByUser).WithMany().HasForeignKey(e => e.DecidedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Deployment>(entity =>
        {
            entity.ToTable("deployments");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.ProjectId, e.CreatedAt });
            entity.HasOne(e => e.Project).WithMany(p => p.Deployments).HasForeignKey(e => e.ProjectId);
            // Plan item 5.1. One-directional, and removing an environment keeps its deployments' history:
            // a null environment reads as production, which is what every deployment before 5.1 was.
            entity.HasOne(e => e.Environment).WithMany().HasForeignKey(e => e.EnvironmentId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(e => e.EnvironmentId);
            // A preview's deployments are not the app's releases: "latest deployment", the push coalescer
            // and the release history would each take a pull request's build for production's. Read past
            // the filter where a preview's own run is wanted (PreviewDeployJob, the release status reporter).
            entity.HasQueryFilter(e => e.EnvironmentId == null || e.Environment!.Kind != DeployEnvironment.PreviewKind);
        });

        modelBuilder.Entity<DeploymentTarget>(entity =>
        {
            entity.ToTable("deployment_targets");
            entity.HasKey(e => e.Id);
            entity.HasQueryFilter(e => e.Deployment.EnvironmentId == null
                                       || e.Deployment.Environment!.Kind != DeployEnvironment.PreviewKind);
            entity.HasOne(e => e.Deployment).WithMany(d => d.Targets).HasForeignKey(e => e.DeploymentId);
            entity.HasOne(e => e.DeployTarget).WithMany(t => t.DeploymentTargets).HasForeignKey(e => e.DeployTargetId);
            // "The last service release of this target that reached stage X" is the release model's
            // common question (rollback candidates, skip-if-unchanged).
            entity.HasIndex(e => new { e.DeployTargetId, e.Stage });
            entity.Property(e => e.ActionUrl).HasMaxLength(2048);
        });

        modelBuilder.Entity<DeploymentLog>(entity =>
        {
            entity.ToTable("deployment_logs");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.DeploymentTargetId, e.Sequence });
            entity.HasOne(e => e.DeploymentTarget).WithMany(t => t.Logs).HasForeignKey(e => e.DeploymentTargetId);
        });

        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.ToTable("refresh_tokens");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TokenHash);
            entity.HasOne(e => e.User).WithMany().HasForeignKey(e => e.UserId);
        });

        modelBuilder.Entity<AgentMemoryFile>(entity =>
        {
            entity.ToTable("agent_memory_files");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.ProjectId, e.Path }).IsUnique();
            entity.HasOne(e => e.Project).WithMany().HasForeignKey(e => e.ProjectId);
        });

        modelBuilder.Entity<NotificationPreference>(entity =>
        {
            entity.ToTable("notification_preferences");
            entity.HasKey(e => e.UserId);
            entity.HasOne(e => e.User).WithOne().HasForeignKey<NotificationPreference>(e => e.UserId);
        });

        modelBuilder.Entity<DomainPurchase>(entity =>
        {
            entity.ToTable("domain_purchases");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.CreatedAt });
            // Strings for the same reason as every other enum here: the column stays readable and
            // a new state can be added without renumbering rows already written.
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.Hostname).IsRequired().HasMaxLength(253);
            entity.Property(e => e.ProviderName).IsRequired().HasMaxLength(64);
            entity.HasOne(e => e.User).WithMany().HasForeignKey(e => e.UserId);
        });

        modelBuilder.Entity<ProjectDomain>(entity =>
        {
            entity.ToTable("project_domains");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.ProjectId);
            // One hostname can front one application. Two rows for the same name on the same target
            // would race each other through the state machine and fight over the provider's domain
            // field.
            entity.HasIndex(e => new { e.DeployTargetId, e.Hostname }).IsUnique();
            // Stored as strings for the same reason as CredentialKind: the column stays readable,
            // and a new state can be added without renumbering the ones already in the database.
            entity.Property(e => e.Source).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.LastConclusiveStatus).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.Hostname).IsRequired().HasMaxLength(253);
            entity.Property(e => e.DisplayHostname).IsRequired().HasMaxLength(253);
            entity.HasOne(e => e.Project).WithMany().HasForeignKey(e => e.ProjectId);
            entity.HasOne(e => e.DeployTarget).WithMany().HasForeignKey(e => e.DeployTargetId);
        });

        modelBuilder.Entity<ProjectVerificationRun>(entity =>
        {
            entity.ToTable("project_verification_runs");
            entity.HasKey(e => e.Id);
            // The history query is always "this project, most recent first".
            entity.HasIndex(e => new { e.ProjectId, e.StartedAt });
            entity.Property(e => e.Trigger).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Outcome).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.Summary).IsRequired().HasMaxLength(1024);
            entity.HasOne(e => e.Project).WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProjectVerificationCheckResult>(entity =>
        {
            entity.ToTable("project_verification_check_results");
            entity.HasKey(e => e.Id);
            // "Did this check pass yesterday and fail now" — the question the table exists for, and
            // the reason ProjectId is denormalised onto the row rather than reached through the run.
            entity.HasIndex(e => new { e.ProjectId, e.CheckId, e.ObservedAt });
            entity.HasIndex(e => e.RunId);
            entity.Property(e => e.CheckId).IsRequired().HasMaxLength(128);
            entity.Property(e => e.Target).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Label).IsRequired().HasMaxLength(128);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(16);
            entity.Property(e => e.Message).IsRequired().HasMaxLength(2048);
            entity.Property(e => e.Url).HasMaxLength(2048);
            entity.Property(e => e.SuggestedAction).HasMaxLength(64);
            entity.HasOne(e => e.Run).WithMany(r => r.Results).HasForeignKey(e => e.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProjectCheckState>(entity =>
        {
            entity.ToTable("project_check_states");
            // One row per check per project: the current picture, upserted every sweep.
            entity.HasKey(e => new { e.ProjectId, e.CheckId });
            entity.HasIndex(e => e.ProjectId);
            entity.Property(e => e.CheckId).HasMaxLength(128);
            entity.Property(e => e.Target).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Label).IsRequired().HasMaxLength(128);
            entity.Property(e => e.Message).IsRequired().HasMaxLength(2048);
            entity.Property(e => e.Url).HasMaxLength(2048);
            entity.Property(e => e.SuggestedAction).HasMaxLength(64);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(16);
            entity.Property(e => e.LastConclusiveStatus).HasConversion<string>().HasMaxLength(16);
            entity.Property(e => e.LastNotifiedStatus).HasConversion<string>().HasMaxLength(16);
            entity.HasOne(e => e.Project).WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TargetConfigManifest>(entity =>
        {
            entity.ToTable("target_config_manifests");
            // One per target, replaced on every deploy — the manifest is the latest answer, not a log.
            entity.HasKey(e => e.DeployTargetId);
            entity.HasIndex(e => e.ProjectId);
            entity.Property(e => e.Branch).IsRequired().HasMaxLength(255);
            entity.Property(e => e.RequiredKeysJson).IsRequired();
            entity.Property(e => e.ValueFingerprintsJson).IsRequired();
            entity.Property(e => e.InconclusiveReason).HasMaxLength(512);
            entity.HasOne(e => e.DeployTarget).WithOne().HasForeignKey<TargetConfigManifest>(e => e.DeployTargetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RepositorySnapshotRecord>(entity =>
        {
            entity.ToTable("repository_snapshots");
            entity.HasKey(e => e.Id);
            // A commit's tree never changes: one row per (repo, sha), or the cache holds two answers
            // to one question and serves whichever it finds first.
            entity.HasIndex(e => new { e.RepoFullName, e.CommitSha }).IsUnique();
            // For the retention sweep, which ages rows out by last use rather than by creation.
            entity.HasIndex(e => e.LastUsedAt);
            // Lowercased on the way in, here rather than by every caller: GitHub resolves
            // Owner/Repo and owner/repo to one repository, and a cache keyed on the name as typed
            // would read the same commit twice. The converter also lowercases query parameters, so
            // a lookup by the name as typed still finds the row.
            entity.Property(e => e.RepoFullName).IsRequired().HasMaxLength(255)
                .HasConversion(v => v.ToLowerInvariant(), v => v);
            entity.Property(e => e.CommitSha).IsRequired().HasMaxLength(40);
            entity.Property(e => e.RequestedRef).IsRequired().HasMaxLength(255);
            entity.Property(e => e.SnapshotJson).IsRequired();
            entity.Property(e => e.DetectionPipelineVersion).HasMaxLength(32);
        });

        modelBuilder.Entity<ProjectSpecOverride>(entity =>
        {
            entity.ToTable("spec_overrides");
            entity.HasKey(e => e.Id);
            // DD-5: one override per (app, unit path, field), written field by field — never a
            // wholesale replace of the target's config, which is what used to drop compose, domain
            // and port fields alongside the one the user changed.
            entity.HasIndex(e => new { e.ProjectId, e.UnitPath, e.Field }).IsUnique();
            entity.Property(e => e.UnitPath).IsRequired().HasMaxLength(512);
            entity.Property(e => e.Field).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Value).IsRequired();
            entity.Property(e => e.EvidenceFingerprint).IsRequired().HasMaxLength(64);
            entity.Property(e => e.SetBy).IsRequired().HasMaxLength(64);
            entity.HasOne(e => e.Project).WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
