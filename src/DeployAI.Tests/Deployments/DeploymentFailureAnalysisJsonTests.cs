using System.Text.Json;
using DeployAI.Core.Deployments;

namespace DeployAI.Tests.Deployments;

/// <summary>
/// The analysis is stored as JSON on every failed deployment target, so the reason added in plan
/// item 2.1 has to survive a round trip -- and every analysis stored before it existed has to keep
/// rendering, with no reason rather than an exception.
/// </summary>
public class DeploymentFailureAnalysisJsonTests
{
    public static TheoryData<ReleaseFailureReason, string> EveryReason => new()
    {
        { ReleaseFailureReason.CodeBuild, "code_build" },
        { ReleaseFailureReason.ImageBuild, "image_build" },
        { ReleaseFailureReason.MigrationFailed, "migration_failed" },
        { ReleaseFailureReason.NeverHealthy, "never_healthy" },
        { ReleaseFailureReason.PortMismatch, "port_mismatch" },
        { ReleaseFailureReason.OomKilled, "oom_killed" },
        { ReleaseFailureReason.EarlyExit, "early_exit" },
        { ReleaseFailureReason.CrashLoop, "crash_loop" },
        { ReleaseFailureReason.ProviderError, "provider_error" },
        { ReleaseFailureReason.Inconclusive, "inconclusive" },
        { ReleaseFailureReason.PreflightBlocked, "preflight_blocked" }
    };

    [Fact]
    public void EveryReasonHasAWireValue()
    {
        // A reason added to the enum without a row above would round-trip to null silently.
        Assert.Equal(Enum.GetValues<ReleaseFailureReason>().Length, EveryReason.Count());
    }

    [Theory]
    [MemberData(nameof(EveryReason))]
    public void EveryReason_RoundTrips_AsItsSnakeCaseString(ReleaseFailureReason reason, string wire)
    {
        var analysis = new DeploymentFailureAnalysis(
            DeploymentFailureCategory.Unknown, "summary", "excerpt", ["a.cs"], false, 2, reason);

        var json = DeploymentFailureAnalysisJson.ToJson(analysis);
        using var document = JsonDocument.Parse(json);
        var parsed = DeploymentFailureAnalysisJson.Parse(json);

        Assert.Equal(wire, document.RootElement.GetProperty("reason").GetString());
        Assert.Equal(wire, ReleaseFailureReasonValues.ToValue(reason));
        Assert.Equal(reason, ReleaseFailureReasonValues.Parse(wire));
        Assert.NotNull(parsed);
        Assert.Equal(reason, parsed!.Reason);
        Assert.Equal("summary", parsed.Summary);
        Assert.Equal(2, parsed.ErrorCount);
    }

    [Fact]
    public void JsonStoredBeforeReasonsExisted_ParsesWithNoReason()
    {
        // Exactly the shape every failed target written before plan item 2.1 holds.
        const string legacy = """
            {"Category":"code_build","Summary":"Build failed (error TS).","ErrorExcerpt":"x","ReferencedFiles":["src/a.ts"],"CanRequestClaudeFix":true,"ErrorCount":1}
            """;

        var parsed = DeploymentFailureAnalysisJson.Parse(legacy);

        Assert.NotNull(parsed);
        Assert.Null(parsed!.Reason);
        Assert.Equal(DeploymentFailureCategory.CodeBuild, parsed.Category);
        Assert.True(parsed.CanRequestClaudeFix);
    }

    [Theory]
    [InlineData("\"exploded\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    public void AnUnknownReason_ParsesToNull_NeverThrows(string reasonJson)
    {
        // A reason written by a newer DeployAt and read by an older one, or a hand-edited row.
        var json = $$"""{"Category":"unknown","Summary":"s","CanRequestClaudeFix":false,"ErrorCount":0,"reason":{{reasonJson}}}""";

        var parsed = DeploymentFailureAnalysisJson.Parse(json);

        Assert.NotNull(parsed);
        Assert.Null(parsed!.Reason);
    }

    [Fact]
    public void ANullReason_IsLeftOutOfTheJson()
    {
        var json = DeploymentFailureAnalysisJson.ToJson(
            new DeploymentFailureAnalysis(DeploymentFailureCategory.Unknown, "s", null, [], false));

        using var document = JsonDocument.Parse(json);
        Assert.False(document.RootElement.TryGetProperty("reason", out _));
    }
}
