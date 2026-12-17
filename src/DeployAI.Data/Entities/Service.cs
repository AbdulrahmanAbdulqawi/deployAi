namespace DeployAI.Data.Entities;

/// <summary>
/// One thing a project runs — a web app, a private API, a worker, a cron job (doc 14 §3.7). Its
/// instance in an environment is a <see cref="DeployTarget"/>.
/// </summary>
/// <remarks>
/// <para>
/// This phase adds the service as an identity and a place for what detection and the repository
/// declare (process, start command, schedule, env bindings). Build and run settings stay in
/// <see cref="DeployTarget.ConfigJson"/> for now: splitting them into <c>Service.Build</c> /
/// <c>Service.Run</c> is deferred, so there is still exactly one place a deploy reads them from.
/// </para>
/// <para>
/// <see cref="Kind"/> is a plain string holding a <c>ServiceKind</c> value so Data does not depend on
/// Core's enum. Existing projects get their services on deploy, idempotently, not from a one-shot
/// migration script — a backfill that runs once never reaches a project created after it.
/// </para>
/// </remarks>
public class Service
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>The name references use; unique within the project and stable once stored.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>A <c>ServiceKind</c> value, stored as its string.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Detection's app root relative to the repository root; <c>""</c> is the root itself, null is not known.</summary>
    public string? UnitPath { get; set; }

    /// <summary>
    /// Where the service came from: <see cref="Origins.Target"/> for one made from an existing deploy
    /// target, <see cref="Origins.Declared"/> for one adopted from a repository declaration.
    /// </summary>
    public string Origin { get; set; } = Origins.Target;

    /// <summary>The declared process this service runs (e.g. a Procfile entry), when there is one.</summary>
    public string? ProcessName { get; set; }

    public string? StartCommand { get; set; }

    /// <summary>Cron expression, for a cron service only.</summary>
    public string? CronSchedule { get; set; }

    /// <summary>The service's env bindings as JSON; <c>[]</c> when it has none.</summary>
    public string EnvBindingsJson { get; set; } = "[]";

    /// <summary>
    /// When the user (or, for a service made from a deploy target, DeployAt) agreed this service runs.
    /// Null for a declared worker or cron job nobody has confirmed: DeployAt records it but does not run
    /// it, because a Procfile line is not consent to start a process on someone's server (plan 3.12).
    /// </summary>
    public DateTimeOffset? ConfirmedAt { get; set; }

    /// <summary>
    /// A <c>ServiceKind</c> value the user chose; when set it wins over what detection says, and no sync
    /// overwrites it. Null when <see cref="Kind"/> is detection's answer.
    /// </summary>
    public string? UserKind { get; set; }

    /// <summary>
    /// Why DeployAt changed a kind the user set, in words Settings shows (owner decision D-F, written by
    /// plan 4.17). Null when nothing overrode the user's choice.
    /// </summary>
    public string? KindNotice { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Project Project { get; set; } = null!;
    public ICollection<DeployTarget> DeployTargets { get; set; } = [];

    /// <summary>The values <see cref="Origin"/> takes.</summary>
    public static class Origins
    {
        public const string Target = "target";
        public const string Declared = "declared";
    }
}
