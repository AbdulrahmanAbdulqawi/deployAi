using DeployAI.Core.Deployments.Generation;

namespace DeployAI.Tests.Deployments;

/// <summary>
/// The migrate-then-start wrapper for Nixpacks builds on Coolify (plan item 2.5). Coolify's
/// <c>pre_deployment_command</c> runs in the old container (DD-10), so the release step has to run as
/// part of the new container's start; a quoting slip here either never runs the migration or runs a
/// different command than the repository declared.
/// </summary>
public class ReleaseCommandWrapperTests
{
    [Fact]
    public void Wrap_RunsTheReleaseCommandThenExecsTheStartCommand()
    {
        var wrapped = ReleaseCommandWrapper.Wrap("npx prisma migrate deploy", "node dist/index.js");

        Assert.Equal(
            $"sh -c 'npx prisma migrate deploy || {{ echo \"{ReleaseLogMarkers.MigrationFailed}\"; exit 1; }}; exec node dist/index.js'",
            wrapped);
    }

    [Fact]
    public void Wrap_PrintsTheMigrationFailedMarkerBeforeTheStartCommand()
    {
        var wrapped = ReleaseCommandWrapper.Wrap("rake db:migrate", "bundle exec puma");

        var marker = wrapped.IndexOf(ReleaseLogMarkers.MigrationFailed, StringComparison.Ordinal);
        Assert.True(marker > 0);
        Assert.True(marker < wrapped.IndexOf("exec bundle exec puma", StringComparison.Ordinal));
    }

    [Fact]
    public void Wrap_EscapesSingleQuotesInBothCommands()
    {
        var wrapped = ReleaseCommandWrapper.Wrap("echo 'migrating' && npm run migrate", "node -e 'require(\"./server\")'");

        Assert.Equal(
            "sh -c 'echo '\\''migrating'\\'' && npm run migrate || { echo \"" + ReleaseLogMarkers.MigrationFailed
            + "\"; exit 1; }; exec node -e '\\''require(\"./server\")'\\'''",
            wrapped);
    }

    [Fact]
    public void Wrap_KeepsAnAndChainInsideTheReleaseStep()
    {
        var wrapped = ReleaseCommandWrapper.Wrap("npm run migrate && npm run seed", "npm start");

        Assert.StartsWith("sh -c 'npm run migrate && npm run seed || {", wrapped);
        Assert.EndsWith("exec npm start'", wrapped);
    }

    [Theory]
    [InlineData("npx prisma migrate deploy && node dist/index.js", "npx prisma migrate deploy", true)]
    [InlineData("sh -c 'npx prisma migrate deploy; node dist/index.js'", "npx prisma migrate deploy", true)]
    [InlineData("node dist/index.js", "npx prisma migrate deploy", false)]
    [InlineData("npx prisma migrate dev && node dist/index.js", "npx prisma migrate deploy", false)]
    [InlineData("npm run migrate:prod && node dist/index.js", "npm run migrate", false)]
    [InlineData("npm run migrate && node dist/index.js", "npm run migrate", true)]
    [InlineData("node dist/index.js; npm run migrate", "npm run migrate", true)]
    public void AlreadyRuns_IsTrueOnlyWhenTheStartCommandHoldsTheReleaseCommandVerbatim(
        string start, string release, bool expected)
    {
        Assert.Equal(expected, ReleaseCommandWrapper.AlreadyRuns(start, release));
    }

    [Fact]
    public void AlreadyRuns_IsTrueForAStartCommandThisWrapperProduced()
    {
        // A wrapped start that somehow came back as the configured start is never wrapped twice.
        var wrapped = ReleaseCommandWrapper.Wrap("npm run migrate", "npm start");

        Assert.True(ReleaseCommandWrapper.AlreadyRuns(wrapped, "npm run migrate"));
    }

    // Review of plan item 2.5: `exec` replaces the shell with the FIRST simple command only. A compound
    // start (a Procfile `web: cd api && node server.js`, `npm run build && npm start`) put behind `exec`
    // either fails outright (`exec: cd: not found`, exit 127) or runs its first half and exits 0 with
    // the app never started. Both worked before they were wrapped.

    [Theory]
    [InlineData("cd api && node server.js")]
    [InlineData("npm run build && npm start")]
    [InlineData("export NODE_ENV=production; node server.js")]
    [InlineData("PORT=3000 node server.js")]
    [InlineData("node server.js | tee app.log")]
    [InlineData("cd api")]
    public void Wrap_RunsACompoundOrBuiltinStartWithoutExec(string start)
    {
        var wrapped = ReleaseCommandWrapper.Wrap("npm run migrate", start);

        Assert.Equal(
            $"sh -c 'npm run migrate || {{ echo \"{ReleaseLogMarkers.MigrationFailed}\"; exit 1; }}; {start}'",
            wrapped);
    }

    // Plan item 2.22: Coolify keeps whatever start_command it was last sent, so a wrapped start whose
    // app later lost its start ran the old migration and the old start forever. Taking it back is safe
    // only for a command this wrapper wrote; anything else in that field is the user's.

    [Theory]
    [InlineData("npx prisma migrate deploy", "node dist/index.js")]
    [InlineData("rake db:migrate", "bundle exec puma")]
    [InlineData("echo 'migrating' && npm run migrate", "node -e 'require(\"./server\")'")]
    [InlineData("npm run migrate && npm run seed", "npm start")]
    [InlineData("npm run migrate", "cd api && node server.js")]
    [InlineData("npm run migrate", "npm run build && npm start")]
    [InlineData("npm run migrate", "export NODE_ENV=production; node server.js")]
    [InlineData("npm run migrate", "PORT=3000 node server.js")]
    [InlineData("npm run migrate", "node server.js | tee app.log")]
    [InlineData("npm run migrate", "cd api")]
    [InlineData("mix ecto.migrate", "mix phx.server")]
    public void IsWrapper_IsTrueForEveryCommandWrapProduces(string release, string start)
    {
        Assert.True(ReleaseCommandWrapper.IsWrapper(ReleaseCommandWrapper.Wrap(release, start)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("npm start")]
    [InlineData("node server.js")]
    [InlineData("sh -c 'npm start'")]
    [InlineData("sh -c 'npx prisma migrate deploy || exit 1; exec node dist/index.js'")]
    [InlineData("sh -c 'npx prisma migrate deploy && node dist/index.js'")]
    public void IsWrapper_IsFalseForAnythingTheUserWrote(string? command)
    {
        Assert.False(ReleaseCommandWrapper.IsWrapper(command));
    }

    [Theory]
    [InlineData("node dist/index.js", true)]
    [InlineData("bundle exec puma -C config/puma.rb", true)]
    [InlineData("node -e 'a(); b()'", true)]
    [InlineData("gunicorn app:app --bind \"0.0.0.0:8000\"", true)]
    [InlineData("cd api && node server.js", false)]
    [InlineData("npm run build && npm start", false)]
    [InlineData("node a.js; node b.js", false)]
    [InlineData("node server.js &", false)]
    [InlineData("(node server.js)", false)]
    [InlineData("export A=1", false)]
    [InlineData("FOO=bar node server.js", false)]
    public void IsOneSimpleCommand_OnlyForWhatExecCanReplaceTheShellWith(string start, bool expected)
    {
        Assert.Equal(expected, ReleaseCommandWrapper.IsOneSimpleCommand(start));
    }

    [ShellFact]
    public void TheWrappedCommandRunsACompoundStartToTheEnd()
    {
        var (exit, output) = RunShell(ReleaseCommandWrapper.Wrap("echo migrated", "cd / && echo started-in-$(pwd)"));

        Assert.Equal(0, exit);
        Assert.Contains("migrated", output);
        Assert.Contains("started-in-/", output);
    }

    [ShellFact]
    public void TheWrappedCommandExecsASimpleStart()
    {
        var (exit, output) = RunShell(ReleaseCommandWrapper.Wrap("true", "echo started"));

        Assert.Equal(0, exit);
        Assert.Equal("started", output.Trim());
    }

    [ShellFact]
    public void AFailingReleasePrintsTheMarkerAndNeverStarts()
    {
        var (exit, output) = RunShell(ReleaseCommandWrapper.Wrap("false", "cd / && echo started"));

        Assert.Equal(1, exit);
        Assert.Contains(ReleaseLogMarkers.MigrationFailed, output);
        Assert.DoesNotContain("started", output);
    }

    private static (int Exit, string Output) RunShell(string command)
    {
        // Coolify runs start_command through a shell; /bin/sh -c <command> stands in for it.
        var info = new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(command);
        using var process = System.Diagnostics.Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(10_000), "the wrapped command did not finish");
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    /// <summary>A fact that runs only where <c>/bin/sh</c> exists (CI is Linux; skipped elsewhere).</summary>
    private sealed class ShellFactAttribute : FactAttribute
    {
        public ShellFactAttribute()
        {
            if (!File.Exists("/bin/sh"))
            {
                Skip = "no /bin/sh on this machine";
            }
        }
    }
}
