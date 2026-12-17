using DeployAI.Api.Services;
using DeployAI.Api.Services.Checks;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Email;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Where an isolation finding goes (plan item 6.8): to DeployAt's operator, once per change, with the
/// detail; never to the user whose app happened to run the probe, and never to the other tenant.
/// </summary>
/// <remarks>
/// The edge-not-state ledger is reused unchanged — the recorder decides what changed, as it does for every
/// check — so these assert the routing and that the operator-only detail survives to the email without
/// ever being written to the history the user reads.
/// </remarks>
public class PlatformIsolationAlertingTests
{
    private const string OperatorAddress = "ops@deployat.example";
    private const string Detail = "app-mine reached db-theirs:5432 (user bbbb)";

    [Fact]
    public async Task TheRecorder_CarriesTheOperatorDetailToTheTransition_ButNeverStoresIt()
    {
        await using var db = NewDb();
        var projectId = await SeedProjectAsync(db, userEmail: "me@example.com");
        var recorder = new ProjectVerificationRecorder(db, Options.Create(new FleetVerificationOptions()));

        var run = await RecordAsync(recorder, projectId, VerificationCheckStatus.Failed);

        var transition = Assert.Single(run.Transitions);
        Assert.Equal(PlatformIsolationCheck.CheckId, transition.CheckId);
        Assert.Equal(Detail, transition.OperatorDetail);

        var stored = await db.ProjectVerificationCheckResults.AsNoTracking().SingleAsync();
        Assert.DoesNotContain("db-theirs", stored.Message, StringComparison.Ordinal);
        var state = await db.ProjectCheckStates.AsNoTracking().SingleAsync();
        Assert.DoesNotContain("db-theirs", state.Message, StringComparison.Ordinal);
    }

    /// <summary>Still failing on the next probe is not news: the same ledger as every other check.</summary>
    [Fact]
    public async Task AStillFailingProbe_RaisesNoSecondTransition()
    {
        await using var db = NewDb();
        var projectId = await SeedProjectAsync(db, userEmail: "me@example.com");
        var recorder = new ProjectVerificationRecorder(db, Options.Create(new FleetVerificationOptions()));

        await RecordAsync(recorder, projectId, VerificationCheckStatus.Failed);
        var second = await RecordAsync(recorder, projectId, VerificationCheckStatus.Failed);

        Assert.Empty(second.Transitions);
    }

    [Fact]
    public async Task AnIsolationTransition_EmailsTheOperator_WithTheDetail_AndNotTheUser()
    {
        await using var db = NewDb();
        var projectId = await SeedProjectAsync(db, userEmail: "me@example.com");
        var email = new Mock<IEmailSender>();

        await Notifications(db, email.Object, OperatorAddress).NotifyAsync(
            projectId, [IsolationTransition()], CancellationToken.None);

        email.Verify(e => e.SendAsync(OperatorAddress, It.IsAny<string>(),
            It.Is<string>(body => body.Contains(Detail)), It.IsAny<CancellationToken>()), Times.Once);
        email.Verify(e => e.SendAsync("me@example.com", It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheUsersOtherTransitions_StillReachTheUser_WithoutTheIsolationOne()
    {
        await using var db = NewDb();
        var projectId = await SeedProjectAsync(db, userEmail: "me@example.com");
        var email = new Mock<IEmailSender>();
        var other = new CheckTransition(
            "runtime.exceptions:x", "What the API is logging", VerificationCheckStatus.Failed,
            "The app logged failures.", CheckNotification.StartedFailing);

        await Notifications(db, email.Object, OperatorAddress).NotifyAsync(
            projectId, [IsolationTransition(), other], CancellationToken.None);

        email.Verify(e => e.SendAsync("me@example.com", It.IsAny<string>(),
            It.Is<string>(body => body.Contains("What the API is logging") &&
                                  !body.Contains("apart from other users") &&
                                  !body.Contains("db-theirs")),
            It.IsAny<CancellationToken>()), Times.Once);
        email.Verify(e => e.SendAsync(OperatorAddress, It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>No operator address: nobody is emailed in its place, and nothing throws.</summary>
    [Fact]
    public async Task NoOperatorAddress_SendsNothing_AndDoesNotThrow()
    {
        await using var db = NewDb();
        var projectId = await SeedProjectAsync(db, userEmail: "me@example.com");
        var email = new Mock<IEmailSender>();

        await Notifications(db, email.Object, operatorAddress: null).NotifyAsync(
            projectId, [IsolationTransition()], CancellationToken.None);

        email.VerifyNoOtherCalls();
    }

    /// <summary>
    /// When the isolation contributor throws, the sweep records <c>contributor.isolation</c> in its place.
    /// That row is about DeployAt's shared server too, so it goes where the isolation check goes, never
    /// to the user whose app happened to be sampled.
    /// </summary>
    [Fact]
    public async Task TheIsolationContributorsFallbackRow_IsOperatorOnlyToo()
    {
        await using var db = NewDb();
        var projectId = await SeedProjectAsync(db, userEmail: "me@example.com");
        var email = new Mock<IEmailSender>();
        var fallback = new CheckTransition(
            ProjectVerificationService.ContributorCheckId(PlatformIsolationCheck.ContributorName),
            "isolation", VerificationCheckStatus.Inconclusive,
            "DeployAt could not run the isolation checks this time (InvalidOperationException).",
            CheckNotification.WentBlind);

        await Notifications(db, email.Object, OperatorAddress).NotifyAsync(
            projectId, [fallback], CancellationToken.None);

        email.Verify(e => e.SendAsync("me@example.com", It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static CheckTransition IsolationTransition() => new(
        PlatformIsolationCheck.CheckId,
        "Kept apart from other users' apps",
        VerificationCheckStatus.Failed,
        "This app is not kept apart from other users' apps on DeployAt's shared server.",
        CheckNotification.StartedFailing,
        Detail);

    private static FleetHealthNotificationService Notifications(
        DeployAIDbContext db, IEmailSender email, string? operatorAddress)
    {
        var platform = Options.Create(new PlatformOptions { OperatorEmail = operatorAddress });
        var alerts = new PlatformOperatorAlerts(db, email, platform, NullLogger<PlatformOperatorAlerts>.Instance);
        return new FleetHealthNotificationService(
            db, email, alerts, Options.Create(new AppOptions()), NullLogger<FleetHealthNotificationService>.Instance);
    }

    private static Task<RecordedVerificationRun> RecordAsync(
        ProjectVerificationRecorder recorder, Guid projectId, VerificationCheckStatus status) =>
        recorder.RecordAsync(
            projectId,
            deploymentId: null,
            VerificationRunTriggers.Scheduled,
            [
                new ProjectVerificationCheck(
                    PlatformIsolationCheck.CheckId, VerificationCheckTargets.Runtime,
                    "Kept apart from other users' apps", status,
                    "This app is not kept apart from other users' apps on DeployAt's shared server.",
                    OperatorDetail: Detail)
            ],
            sweepErrored: false,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

    private static DeployAIDbContext NewDb() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static async Task<Guid> SeedProjectAsync(DeployAIDbContext db, string userEmail)
    {
        var user = new User { Id = Guid.NewGuid(), GitHubLogin = "me", Email = userEmail };
        var project = new Project { Id = Guid.NewGuid(), UserId = user.Id, Name = "mine", GitHubRepoFullName = "me/mine" };
        db.Users.Add(user);
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project.Id;
    }
}
