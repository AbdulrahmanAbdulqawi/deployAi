using Hangfire.PostgreSql;

namespace DeployAI.Api.Services;

/// <summary>How DeployAI's Hangfire jobs are stored in PostgreSQL.</summary>
internal static class HangfireStorageOptionsFactory
{
    /// <remarks>
    /// Hangfire.PostgreSql hands a fetched job to another worker once it has been invisible for
    /// <c>InvisibilityTimeout</c> (30 minutes by default), whether or not the first worker is still
    /// running it. A deploy job blocks its worker for up to <see cref="DeployRunGateOptions.MaxWait"/>
    /// waiting for another deploy of its app and then builds, so it routinely outlived that: a second
    /// worker ran the same deploy beside the first, and the two pinned, deployed and released one
    /// Coolify app at once -- the race the run gate exists to close. A sliding timeout keeps the
    /// claim alive while the worker is, and still frees the job when the worker really dies.
    /// </remarks>
    public static PostgreSqlStorageOptions Create() => new()
    {
        UseSlidingInvisibilityTimeout = true
    };
}
