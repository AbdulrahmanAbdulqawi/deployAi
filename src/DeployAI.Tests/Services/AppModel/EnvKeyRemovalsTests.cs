using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// Plan item 3.24: which env keys a Coolify deploy proposes for removal. Before, a key DeployAt stopped
/// binding was only named in the log and left on the app for good, and when an app's origin list shrank the
/// extra <c>Cors__AllowedOrigins__{k}</c> keys the resolver had expanded stayed and kept allowing an origin
/// the user had dropped.
/// </summary>
public class EnvKeyRemovalsTests
{
    private static readonly Guid Target = Guid.NewGuid();
    private static readonly Guid Service = Guid.NewGuid();

    private static IReadOnlyList<RemovalCandidate> Run(
        string[]? previouslyBound = null,
        string[]? boundNow = null,
        string[]? writtenNow = null,
        string[]? live = null,
        string[]? userSet = null,
        string[]? carried = null) =>
        EnvKeyRemovals.Candidates(Target, Service, previouslyBound ?? [], boundNow ?? [], writtenNow ?? [], live ?? [],
            userSet ?? [], carried ?? []);

    [Fact]
    public void AKeyBoundBeforeAndNoLongerBound_IsProposed_InTheTargetsScope()
    {
        var candidates = Run(previouslyBound: ["OLD_KEY", "KEPT"], boundNow: ["KEPT"], writtenNow: ["KEPT"], live: ["OLD_KEY", "KEPT"]);

        var candidate = Assert.Single(candidates);
        Assert.Equal("OLD_KEY", candidate.Subject);
        Assert.Equal(RemovalKind.EnvKey, candidate.Kind);
        Assert.Equal(Target, candidate.DeployTargetId);
        Assert.Equal(Service, candidate.ServiceId);
        Assert.Equal("DeployAt set this from references before and no longer does", candidate.Reason);
    }

    [Fact]
    public void AKeyTheUserSet_IsNeverProposed_EvenWhenDeployAtBoundItBefore()
    {
        Assert.Empty(Run(previouslyBound: ["OLD_KEY"], live: ["OLD_KEY"], userSet: ["OLD_KEY"], carried: ["OLD_KEY"]));
    }

    [Fact]
    public void AKeyNotOnTheApp_IsNotProposed()
    {
        Assert.Empty(Run(previouslyBound: ["OLD_KEY"], live: ["OTHER"]));
    }

    [Fact]
    public void ShrunkOrigins_ProposeTheLeftOverIndexedKeys_AndKeepTheWrittenOnes()
    {
        string[] live = ["Cors__AllowedOrigins__0", "Cors__AllowedOrigins__1", "Cors__AllowedOrigins__2", "Cors__AllowedOrigins__3"];

        var candidates = Run(
            previouslyBound: ["Cors__AllowedOrigins__0"],
            boundNow: ["Cors__AllowedOrigins__0"],
            writtenNow: ["Cors__AllowedOrigins__0", "Cors__AllowedOrigins__1"],
            live: live);

        Assert.Equal(["Cors__AllowedOrigins__2", "Cors__AllowedOrigins__3"], candidates.Select(c => c.Subject).OrderBy(s => s, StringComparer.Ordinal));
        Assert.All(candidates, c => Assert.Equal(
            "DeployAt now writes 2 allowed origin(s) under Cors__AllowedOrigins__*; this one is left over", c.Reason));
    }

    [Fact]
    public void ANonIntegerSuffix_IsNotTakenForAnIndexedSibling()
    {
        Assert.Empty(Run(
            boundNow: ["Cors__Origins__0"],
            writtenNow: ["Cors__Origins__0"],
            live: ["Cors__Origins__0", "Cors__Origins__x", "Cors__Origins__-1", "Cors__Origins__1a"]));
    }

    /// <summary>
    /// An origin key that is bound but could not be resolved this run was not written at all: how many
    /// origins there should be is unknown, so nothing under it is "left over".
    /// </summary>
    [Fact]
    public void IndexedSiblingsOfAnUnwrittenBoundKey_AreNotProposed_BecauseTheCountIsUnknown()
    {
        Assert.Empty(Run(
            previouslyBound: ["Cors__AllowedOrigins__0"],
            boundNow: ["Cors__AllowedOrigins__0"],
            live: ["Cors__AllowedOrigins__0", "Cors__AllowedOrigins__1"]));
    }

    [Fact]
    public void ACarriedSubjectStillOnTheAppAndUnbound_StaysACandidate_AfterTheBindingsForgotIt()
    {
        var candidate = Assert.Single(Run(live: ["OLD_KEY"], carried: ["OLD_KEY"]));

        Assert.Equal("OLD_KEY", candidate.Subject);
    }

    [Fact]
    public void ACarriedSubjectBoundAgain_DropsOut()
    {
        Assert.Empty(Run(boundNow: ["OLD_KEY"], writtenNow: ["OLD_KEY"], live: ["OLD_KEY"], carried: ["OLD_KEY"]));
    }

    [Fact]
    public void AKeyWrittenThisRun_IsNeverProposed()
    {
        Assert.Empty(Run(previouslyBound: ["K"], writtenNow: ["K"], live: ["K"], carried: ["K"]));
    }
}
