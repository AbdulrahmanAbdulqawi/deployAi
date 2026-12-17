using DeployAI.Api.Services;

namespace DeployAI.Tests.Services;

/// <summary>
/// A deploy job can legitimately run for longer than Hangfire.PostgreSql's fixed 30-minute
/// invisibility timeout: it waits up to <see cref="DeployRunGateOptions.MaxWait"/> for another deploy
/// of its app, then builds. With a fixed timeout, Hangfire handed such a job to a second worker while
/// the first was still running it, and both deployed the same app at once.
/// </summary>
public class HangfireStorageOptionsFactoryTests
{
    [Fact]
    public void ARunningJobKeepsItsClaimForAsLongAsItsWorkerIsAlive()
    {
        var options = HangfireStorageOptionsFactory.Create();

        Assert.True(options.UseSlidingInvisibilityTimeout);
    }
}
