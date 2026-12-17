using System.Text.Json;
using System.Text.RegularExpressions;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Infrastructure.Adapters;
using static DeployAI.Core.Deployments.Generation.DockerfileProcessStages;

namespace DeployAI.Tests.Adapters;

/// <summary>
/// Plan 3.31: a worker on a Dockerfile build runs as its own Coolify application built from its own
/// final stage. These pin the text transform every later item builds on -- above all that an app
/// with no workers gets a byte-identical file (no commit), and that the web app's own image, port
/// and health answers are unchanged when stages are added.
/// </summary>
public class DockerfileProcessStagesTests
{
    private const string Begin = "# DeployAt worker stages: begin";
    private const string End = "# DeployAt worker stages: end";

    private static string Dotnet() => DotnetServerDockerfile.Build(
        buildRootDirectory: "api",
        serviceDirectory: "api",
        csprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
        csprojFileName: "My.Api.csproj");

    private static readonly ProcessStage Mailer = new("mailer", "dotnet My.Api.dll --worker mail");

    private static IReadOnlyList<string> FromLines(string dockerfile) =>
        dockerfile.Replace("\r\n", "\n").Split('\n').Where(l => l.TrimStart().StartsWith("FROM ", StringComparison.OrdinalIgnoreCase)).ToList();

    [Fact]
    public void Apply_NoStages_LeavesGeneratedDockerfileByteIdentical()
    {
        var original = Dotnet();
        Assert.Equal(original, Apply(original, []));
    }

    [Fact]
    public void Apply_OneWorker_NamesFinalStageAppendsSectionAndEndsOnDefaultStage()
    {
        var staged = Apply(Dotnet(), [Mailer]);

        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", staged);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS deployat-app", staged);
        Assert.Contains(Begin, staged);
        Assert.EndsWith(End + "\n", staged);
        Assert.Contains("FROM deployat-app AS deployat-worker-mailer", staged);
        Assert.Contains("HEALTHCHECK NONE", staged);
        Assert.Contains("ENTRYPOINT []", staged);
        Assert.Contains("CMD [\"/bin/sh\",\"-c\",\"dotnet My.Api.dll --worker mail\"]", staged);
        Assert.Equal("FROM deployat-app", FromLines(staged)[^1]);
        Assert.True(HasStage(staged, "deployat-worker-mailer"));
    }

    [Fact]
    public void Apply_IsIdempotent()
    {
        var stages = new[] { Mailer, new ProcessStage("billing", "node billing.js") };
        var once = Apply(Dotnet(), stages);
        Assert.Equal(once, Apply(once, stages));
    }

    [Fact]
    public void Apply_OrdersStagesByServiceNameOrdinal()
    {
        var staged = Apply(Dotnet(), [Mailer, new ProcessStage("billing", "node billing.js")]);
        Assert.True(staged.IndexOf("AS deployat-worker-billing", StringComparison.Ordinal)
            < staged.IndexOf("AS deployat-worker-mailer", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_RemovingAWorker_DropsItsStage()
    {
        var both = Apply(Dotnet(), [Mailer, new ProcessStage("billing", "node billing.js")]);
        var one = Apply(both, [Mailer]);

        Assert.False(HasStage(one, "deployat-worker-billing"));
        Assert.True(HasStage(one, "deployat-worker-mailer"));
        Assert.Equal(Apply(Dotnet(), [Mailer]), one);
    }

    [Fact]
    public void Apply_RemovingAllWorkers_DropsSectionButKeepsTheHarmlessRename()
    {
        var staged = Apply(Dotnet(), [Mailer]);
        var none = Apply(staged, []);

        Assert.DoesNotContain(Begin, none);
        Assert.DoesNotContain(End, none);
        Assert.DoesNotContain("deployat-worker", none);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS deployat-app", none);
        Assert.Equal("FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS deployat-app", FromLines(none)[^1]);
        // Stable from then on: no worker, no further change.
        Assert.Equal(none, Apply(none, []));
        Assert.Equal(staged, Apply(none, [Mailer]));
    }

    [Fact]
    public void Apply_CommandWithQuotesAndBackslashes_IsValidJsonInCmd()
    {
        const string command = "echo \"it's \\\"done\\\"\" && printf 'a\\nb' C:\\path\\";
        var staged = Apply(Dotnet(), [new ProcessStage("q", command)]);

        var cmd = staged.Replace("\r\n", "\n").Split('\n').Single(l => l.StartsWith("CMD ", StringComparison.Ordinal));
        var parsed = JsonSerializer.Deserialize<string[]>(cmd["CMD ".Length..]);
        Assert.Equal(["/bin/sh", "-c", command], parsed);
    }

    [Fact]
    public void Apply_ReusesAnAlreadyNamedFinalStage()
    {
        const string dockerfile = "FROM node:20 AS base\nRUN npm ci\nFROM base AS final\nCMD [\"node\",\"server.js\"]\n";
        var staged = Apply(dockerfile, [Mailer]);

        Assert.DoesNotContain("deployat-app", staged);
        Assert.Contains("FROM base AS final\n", staged);
        Assert.Contains("FROM final AS deployat-worker-mailer", staged);
        Assert.Equal("FROM final", FromLines(staged)[^1]);
    }

    [Fact]
    public void Apply_KeepsPlatformFlagWhenNamingTheFinalStage()
    {
        const string dockerfile = "FROM --platform=linux/amd64 node:20\nCMD [\"node\",\"server.js\"]\n";
        var staged = Apply(dockerfile, [Mailer]);
        Assert.StartsWith("FROM --platform=linux/amd64 node:20 AS deployat-app\n", staged);
    }

    [Fact]
    public void Apply_MultiLineFromContinuation_IsNamedOnce()
    {
        const string dockerfile = "FROM node:20 AS build\nRUN npm ci\nFROM \\\n  --platform=linux/amd64 \\\n  node:20-slim\nCMD [\"node\",\"server.js\"]\n";
        var staged = Apply(dockerfile, [Mailer]);

        Assert.Contains("FROM \\\n  --platform=linux/amd64 \\\n  node:20-slim AS deployat-app\n", staged);
        Assert.Contains("FROM deployat-app AS deployat-worker-mailer", staged);
        Assert.Equal(staged, Apply(staged, [Mailer]));
        Assert.Equal(["build", "deployat-app", "deployat-worker-mailer"], StageNames(staged));
    }

    [Fact]
    public void Apply_FollowsCrLfLineEndings()
    {
        var crlf = "FROM node:20\r\nCMD [\"node\",\"server.js\"]\r\n";
        var staged = Apply(crlf, [Mailer]);

        Assert.DoesNotContain("\n", Regex.Replace(staged, "\r\n", ""));
        Assert.Contains("FROM node:20 AS deployat-app\r\n", staged);
        Assert.Equal(staged, Apply(staged, [Mailer]));
    }

    [Fact]
    public void Apply_CollidingSlugs_GetNumberedSuffixes()
    {
        var staged = Apply(Dotnet(), [new ProcessStage("Mail Er", "a"), new ProcessStage("mail-er", "b")]);
        // Ordinal order: "Mail Er" < "mail-er", so the first keeps the plain name.
        Assert.Contains("AS deployat-worker-mail-er\n", staged);
        Assert.Contains("AS deployat-worker-mail-er-2\n", staged);
    }

    [Fact]
    public void StageNameAmong_GivesEachCollidingServiceTheNameApplyWroteForIt()
    {
        ProcessStage[] stages = [new("mail-er", "b"), new("Mail Er", "a")];
        var staged = Apply(Dotnet(), stages);

        Assert.Equal("deployat-worker-mail-er", StageNameAmong(stages, "Mail Er"));
        Assert.Equal("deployat-worker-mail-er-2", StageNameAmong(stages, "mail-er"));
        Assert.True(HasStage(staged, StageNameAmong(stages, "mail-er")));
        Assert.Equal("deployat-worker-other", StageNameAmong(stages, "other"));
    }

    // Plan item 4.11 (owner decision D-D): a stage of DeployAt's name that the user wrote outside
    // DeployAt's section is theirs. HasStage alone called it present, so the worker was built from a
    // stage that may run something else, and Apply could add a second stage of the same name.
    private const string UserMailerStage =
        "FROM node:20 AS base\nWORKDIR /app\n\nFROM base AS deployat-worker-mailer\nCMD [\"node\", \"mail.js\"]\n\nFROM base\n";

    [Fact]
    public void OwnerOf_InsideTheSectionIsDeployAts_OutsideIsTheUsers_AbsentIsNone()
    {
        var staged = Apply("FROM node:20\nCMD [\"node\", \"server.js\"]\n", [Mailer]);
        Assert.Equal(StageOwner.DeployAt, OwnerOf(staged, "deployat-worker-mailer"));
        Assert.Equal(StageOwner.DeployAt, OwnerOf(staged, "DEPLOYAT-WORKER-MAILER"));
        Assert.Equal(StageOwner.User, OwnerOf(staged, AppStageName));
        Assert.Equal(StageOwner.User, OwnerOf(UserMailerStage, "deployat-worker-mailer"));
        Assert.Equal(StageOwner.None, OwnerOf(UserMailerStage, "deployat-worker-billing"));
        Assert.Equal(StageOwner.None, OwnerOf(null, "deployat-worker-mailer"));
    }

    [Fact]
    public void OwnerOf_AnUnterminatedSectionRunsToTheEndOfTheFile()
    {
        var unterminated = "FROM node:20 AS app\n" + Begin + "\nFROM app AS deployat-worker-mailer\nCMD [\"x\"]\n";
        Assert.Equal(StageOwner.DeployAt, OwnerOf(unterminated, "deployat-worker-mailer"));
        Assert.Equal(StageOwner.User, OwnerOf(unterminated, "app"));
    }

    [Fact]
    public void Apply_LeavesOutAUserOwnedStageName_AndIsIdempotent()
    {
        var billing = new ProcessStage("billing", "node billing.js");
        var staged = Apply(UserMailerStage, [Mailer, billing]);

        Assert.Equal(1, Regex.Matches(staged, "AS deployat-worker-mailer\\b", RegexOptions.IgnoreCase).Count);
        Assert.Contains("CMD [\"node\", \"mail.js\"]", staged);
        Assert.Contains("AS deployat-worker-billing\n", staged);
        Assert.Equal(StageOwner.DeployAt, OwnerOf(staged, "deployat-worker-billing"));
        Assert.Equal(StageOwner.User, OwnerOf(staged, "deployat-worker-mailer"));
        Assert.Equal(staged, Apply(staged, [Mailer, billing]));
        Assert.Equal(["deployat-worker-mailer"], UserOwnedWorkerStageNames(staged, [Mailer, billing]));
    }

    [Fact]
    public void Apply_EveryStageUserOwned_WritesNoSection_AndRemovesAnOldOne()
    {
        Assert.Equal(UserMailerStage, Apply(UserMailerStage, [Mailer]));
        Assert.Equal(["deployat-worker-mailer"], UserOwnedWorkerStageNames(UserMailerStage, [Mailer]));

        var withOldSection = Apply(UserMailerStage, [new ProcessStage("billing", "node billing.js")]);
        Assert.Contains(Begin, withOldSection);
        var after = Apply(withOldSection, [Mailer]);
        Assert.DoesNotContain(Begin, after);
        Assert.Equal(StageOwner.User, OwnerOf(after, "deployat-worker-mailer"));
        Assert.Equal(after, Apply(after, [Mailer]));
    }

    [Fact]
    public void Apply_AUserOwnedNameNeverShiftsTheSuffixesOfTheOthers()
    {
        // "Mail Er" sorts first and takes the bare name; the user owns it, so it is left out -- and
        // "mail-er" still gets -2, the name the orchestrator derives with StageNameAmong.
        const string userOwnsBare =
            "FROM node:20 AS base\nFROM base AS deployat-worker-mail-er\nCMD [\"x\"]\nFROM base\n";
        ProcessStage[] stages = [new("Mail Er", "a"), new("mail-er", "b")];
        var staged = Apply(userOwnsBare, stages);

        Assert.Contains("AS deployat-worker-mail-er-2\n", staged);
        Assert.Equal(StageOwner.DeployAt, OwnerOf(staged, StageNameAmong(stages, "mail-er")));
        Assert.Equal(1, Regex.Matches(staged, "AS deployat-worker-mail-er\\n").Count);
        Assert.Equal(["deployat-worker-mail-er"], UserOwnedWorkerStageNames(userOwnsBare, stages));
    }

    [Theory]
    [InlineData("mailer", "deployat-worker-mailer")]
    [InlineData("Mail Er", "deployat-worker-mail-er")]
    [InlineData("--a///b__c..d--", "deployat-worker-a-b__c..d")]
    [InlineData("é!!", "deployat-worker")]
    [InlineData("", "deployat-worker")]
    public void StageName_Slugs(string service, string expected)
    {
        Assert.Equal(expected, StageName(service));
    }

    [Fact]
    public void StageName_IsAtMost63Characters_AndEndsCleanly()
    {
        var name = StageName(new string('a', 46) + "-" + new string('b', 40));
        Assert.True(name.Length <= 63);
        Assert.StartsWith("deployat-worker-", name);
        Assert.False(name.EndsWith('-'));
        Assert.Equal(name, StageName(new string('a', 46) + "-" + new string('b', 40)));
    }

    [Fact]
    public void HasStage_TrueForNamedStage_CaseInsensitive_FalseOtherwise()
    {
        const string dockerfile = "FROM node:20 AS Build\n# FROM node:20 AS ghost\nRUN echo AS ghost\nFROM build\n";
        Assert.True(HasStage(dockerfile, "build"));
        Assert.False(HasStage(dockerfile, "ghost"));
        Assert.False(HasStage(dockerfile, "missing"));
        Assert.False(HasStage(null, "build"));
    }

    [Fact]
    public void StagedOutput_KeepsTheDefaultBuildsPortAndHealthAnswers()
    {
        var original = Dotnet();
        var staged = Apply(original, [Mailer, new ProcessStage("billing", "node billing.js")]);

        Assert.Equal(GeneratedDockerfile.ResolveExposedPort(original), GeneratedDockerfile.ResolveExposedPort(staged));
        Assert.Equal(GeneratedDockerfile.DeclaredHealthcheck(original), GeneratedDockerfile.DeclaredHealthcheck(staged));
        Assert.NotNull(GeneratedDockerfile.ResolveExposedPort(staged));

        const string withCheck = "FROM node:20 AS base\nEXPOSE 3000\nHEALTHCHECK CMD curl -f http://localhost:3000/\n";
        var stagedCheck = Apply(withCheck, [Mailer]);
        Assert.Equal(DockerfileHealthcheck.Declared, GeneratedDockerfile.DeclaredHealthcheck(stagedCheck));
        Assert.Equal(3000, GeneratedDockerfile.ResolveExposedPort(stagedCheck));
    }
}
