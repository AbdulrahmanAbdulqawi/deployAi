using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Explicit;

namespace DeployAI.Tests.Detection;

/// <summary>
/// A Procfile, read as explicit-config evidence (plan item 1.20, doc 14 open question 5: read, never
/// written). Fixture 35 in <c>docs/research/detection-and-root-resolution.md</c>: a Procfile with
/// <c>web:</c> and <c>release:</c> starts from <c>web</c> and records <c>release</c> as the pre-deploy
/// command. An unreadable Procfile must never read as one that declares no processes.
/// </summary>
public class ProcfileReaderTests
{
    [Fact]
    public void WebWorkerAndRelease_AreEachAProcess_WithExplicitConfigEvidence()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Procfile", "web: npm start\nworker: node worker.js\nrelease: npx prisma migrate deploy\n")
            .Build();

        var procfile = ProcfileReader.Read(snapshot, "Procfile");

        Assert.False(procfile.IsInconclusive);
        Assert.Equal("", procfile.Directory);
        Assert.Equal(["web", "worker", "release"], procfile.Processes.Select(p => p.Name));
        Assert.Equal(["npm start", "node worker.js", "npx prisma migrate deploy"], procfile.Processes.Select(p => p.Command));
        var web = procfile.Processes[0].Evidence;
        Assert.Equal("Procfile", web.Path);
        Assert.Equal(ExplicitConfig.Detector, web.Detector);
        Assert.Equal(EvidenceTiers.ExplicitConfig, web.Tier);
        Assert.Contains("Procfile web: npm start", web.Fact, StringComparison.Ordinal);
    }

    [Fact]
    public void CommentsBlankLinesAndWhitespace_AreSkipped()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("api/Procfile", "# the web process\n\n   \nweb:   bundle exec puma -C config/puma.rb   \r\n# worker: off\n")
            .Build();

        var procfile = ProcfileReader.Read(snapshot, "api/Procfile");

        Assert.False(procfile.IsInconclusive);
        Assert.Equal("api", procfile.Directory);
        var web = Assert.Single(procfile.Processes);
        Assert.Equal("web", web.Name);
        Assert.Equal("bundle exec puma -C config/puma.rb", web.Command);
    }

    [Fact]
    public void ADuplicatedProcessName_KeepsTheLast_AndSaysSo()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Procfile", "web: node old.js\nweb: node new.js\n")
            .Build();

        var procfile = ProcfileReader.Read(snapshot, "Procfile");

        Assert.False(procfile.IsInconclusive);
        var web = Assert.Single(procfile.Processes);
        Assert.Equal("node new.js", web.Command);
        Assert.NotNull(procfile.Reason);
        Assert.Contains("web", procfile.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnreadableProcfile_IsInconclusive_NotAFileDeclaringNothing()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .Path("Procfile", 400_000)
            .Unreadable("Procfile", UnreadableReason.TooLarge)
            .Build();

        var procfile = ProcfileReader.Read(snapshot, "Procfile");

        Assert.True(procfile.IsInconclusive);
        Assert.Empty(procfile.Processes);
        Assert.Contains("Procfile", procfile.Reason, StringComparison.Ordinal);
        Assert.Contains("could not be read", procfile.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AProcfileWithNoValidLine_IsInconclusive()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Procfile", "# nothing yet\nthis is not a process\n")
            .Build();

        var procfile = ProcfileReader.Read(snapshot, "Procfile");

        Assert.True(procfile.IsInconclusive);
        Assert.Empty(procfile.Processes);
        Assert.Contains("Procfile", procfile.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Fixture35_WebStarts_ReleaseIsThePreDeployCommand_OtherProcessesAreWorkers()
    {
        var snapshot = SnapshotFixture.Repo("o/heroku-app")
            .File("Procfile", "web: gunicorn app:app\nrelease: python manage.py migrate\nqueue: celery -A app worker\n")
            .File("requirements.txt", "django\n")
            .Build();

        var result = ExplicitConfig.Read(snapshot);

        var procfile = Assert.Single(result.Procfiles);
        Assert.Equal(3, procfile.Processes.Count);
        Assert.All(result.Services, s => Assert.Equal(ExplicitSource.Procfile, s.Source));
        Assert.Equal(2, result.Services.Count);

        var web = Assert.Single(result.Services, s => s.Role == UnitRole.Server);
        Assert.Equal("web", web.Name);
        Assert.Equal("", web.AppRoot);
        Assert.Equal("gunicorn app:app", web.StartCommand);
        Assert.Equal("python manage.py migrate", web.ReleaseCommand);
        Assert.Equal("Procfile", web.SourcePath);
        Assert.NotEmpty(web.Evidence);

        var queue = Assert.Single(result.Services, s => s.Role == UnitRole.Worker);
        Assert.Equal("queue", queue.Name);
        Assert.Equal("celery -A app worker", queue.StartCommand);
        Assert.Null(queue.ReleaseCommand);
    }
}
