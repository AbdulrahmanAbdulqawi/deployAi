using System.Diagnostics;
using DeployAI.Core.AppSpec;
using Xunit;

namespace DeployAI.Tests.AppSpec;

/// <summary>
/// The wrapper is what stops a cron run that outlives its schedule from overlapping the next one.
/// A provider's scheduler starts a run on every tick whether or not the last one finished, so a
/// slow job doubles up silently; the lock directory turns the second start into a logged skip.
/// </summary>
public class CronCommandWrapperTests
{
    [Fact]
    public void Wrap_TakesTheLock_TrapsItsRelease_ThenRunsTheCommandVerbatim()
    {
        const string command = "node -e \"console.log('it''s $HOME')\" && echo done";
        var script = CronCommandWrapper.Wrap("nightly", command, 300);

        Assert.Contains(
            "find /tmp -maxdepth 1 -name deployat-cron-nightly.lock -mmin +6 -exec rmdir {} +",
            script);
        Assert.Contains(
            "mkdir /tmp/deployat-cron-nightly.lock 2>/dev/null || { echo 'DeployAt: the previous run of nightly is still going; this run was skipped.'; exit 0; }",
            script);
        Assert.Contains("trap 'rmdir /tmp/deployat-cron-nightly.lock' EXIT", script);
        Assert.EndsWith(command + "\n", script);

        var find = script.IndexOf("find /tmp", StringComparison.Ordinal);
        var mkdir = script.IndexOf("mkdir /tmp", StringComparison.Ordinal);
        var trap = script.IndexOf("trap 'rmdir", StringComparison.Ordinal);
        var run = script.LastIndexOf(command, StringComparison.Ordinal);
        Assert.True(find >= 0 && find < mkdir && mkdir < trap && trap < run);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(60, 2)]
    [InlineData(61, 3)]
    [InlineData(3600, 61)]
    public void StaleLockAge_IsTimeoutPlusAMinute_RoundedUpToMinutes(int timeoutSeconds, int minutes)
    {
        var script = CronCommandWrapper.Wrap("job", "true", timeoutSeconds);

        Assert.Contains($"-mmin +{minutes} ", script);
    }

    [Fact]
    public void Wrap_IsByteIdenticalForTheSameInputs()
    {
        Assert.Equal(
            CronCommandWrapper.Wrap("nightly", "echo hi", 120),
            CronCommandWrapper.Wrap("nightly", "echo hi", 120));
    }

    [Theory]
    [InlineData("Nightly")]
    [InlineData("night ly")]
    [InlineData("x;rm -rf /")]
    [InlineData("")]
    [InlineData("-leading")]
    public void Wrap_RejectsAServiceNameOutsideTheGrammar(string name)
    {
        Assert.Throws<ArgumentException>(() => CronCommandWrapper.Wrap(name, "true", 60));
    }

    [Fact]
    public void Wrap_RejectsANonPositiveTimeoutAndAnEmptyCommand()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CronCommandWrapper.Wrap("job", "true", 0));
        Assert.Throws<ArgumentException>(() => CronCommandWrapper.Wrap("job", "  ", 60));
    }

    [Fact]
    public void IsWrapped_RecognisesTheWrapperOnly()
    {
        var wrapped = CronCommandWrapper.Wrap("job", "echo hi", 60);

        Assert.True(CronCommandWrapper.IsWrapped(wrapped));
        Assert.False(CronCommandWrapper.IsWrapped("echo hi"));
        Assert.False(CronCommandWrapper.IsWrapped(null));
        Assert.False(CronCommandWrapper.IsWrapped(""));
    }

    [Fact]
    public void WrappedScript_ParsesUnderSh()
    {
        if (!File.Exists("/bin/sh"))
        {
            return;
        }

        var script = CronCommandWrapper.Wrap("nightly", "echo \"a b\" | tr a-z A-Z", 300);
        var (exit, _, error) = RunSh(["-n", "-c", script], workingDirectory: Path.GetTempPath(), TimeSpan.FromSeconds(10));

        Assert.True(exit == 0, error);
    }

    [Fact]
    public async Task SecondConcurrentRun_ExitsZeroWithTheSkipLine_AndTheLockIsReleasedAfter()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/sh"))
        {
            return;
        }

        var name = "test-" + Guid.NewGuid().ToString("N")[..12];
        var lockDir = $"/tmp/deployat-cron-{name}.lock";
        var workDir = Directory.CreateTempSubdirectory("cronwrap-").FullName;
        try
        {
            // The first run holds the lock until the test opens a gate file, not for a fixed time: under a
            // loaded full-suite run a timed sleep let the first run finish before the second one started,
            // which failed this test once at the end of Phase 3.
            var gate = Path.Combine(workDir, "gate");
            var script = CronCommandWrapper.Wrap(name, $"while [ ! -e '{gate}' ]; do sleep 0.1; done; echo first-finished", 60);
            var first = Task.Run(() => RunSh(["-c", script], workDir, TimeSpan.FromSeconds(60)));

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!Directory.Exists(lockDir) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Assert.True(Directory.Exists(lockDir), "the first run never took the lock");

            var second = RunSh(["-c", script], workDir, TimeSpan.FromSeconds(30));
            Assert.Equal(0, second.Exit);
            Assert.Contains($"DeployAt: the previous run of {name} is still going; this run was skipped.", second.Output);
            Assert.DoesNotContain("first-finished", second.Output);

            File.WriteAllText(gate, "go");
            var firstResult = await first;
            Assert.Equal(0, firstResult.Exit);
            Assert.Contains("first-finished", firstResult.Output);
            Assert.False(Directory.Exists(lockDir), "the lock outlived the run that took it");
        }
        finally
        {
            if (Directory.Exists(lockDir))
            {
                Directory.Delete(lockDir);
            }

            Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void StaleLock_LeftByAKilledRun_IsRemoved_AndTheRunProceeds()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/sh"))
        {
            return;
        }

        var name = "test-" + Guid.NewGuid().ToString("N")[..12];
        var lockDir = $"/tmp/deployat-cron-{name}.lock";
        Directory.CreateDirectory(lockDir);
        try
        {
            // A provider-killed run never reaches its EXIT trap; its lock ages past timeout + 1 minute.
            Directory.SetLastWriteTimeUtc(lockDir, DateTime.UtcNow.AddHours(-2));
            var script = CronCommandWrapper.Wrap(name, "echo ran-after-stale-lock", 60);

            var result = RunSh(["-c", script], Path.GetTempPath(), TimeSpan.FromSeconds(10));

            Assert.Equal(0, result.Exit);
            Assert.Contains("ran-after-stale-lock", result.Output);
            Assert.DoesNotContain("this run was skipped", result.Output);
            Assert.False(Directory.Exists(lockDir), "the run did not release the lock it took");
        }
        finally
        {
            if (Directory.Exists(lockDir))
            {
                Directory.Delete(lockDir);
            }
        }
    }

    [Fact]
    public void FreshLock_IsNotRemoved_SoTheRunIsSkipped()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/sh"))
        {
            return;
        }

        var name = "test-" + Guid.NewGuid().ToString("N")[..12];
        var lockDir = $"/tmp/deployat-cron-{name}.lock";
        Directory.CreateDirectory(lockDir);
        try
        {
            var script = CronCommandWrapper.Wrap(name, "echo should-not-run", 60);

            var result = RunSh(["-c", script], Path.GetTempPath(), TimeSpan.FromSeconds(10));

            Assert.Equal(0, result.Exit);
            Assert.DoesNotContain("should-not-run", result.Output);
            Assert.Contains("this run was skipped", result.Output);
            Assert.True(Directory.Exists(lockDir), "a fresh lock must stay in place");
        }
        finally
        {
            if (Directory.Exists(lockDir))
            {
                Directory.Delete(lockDir);
            }
        }
    }

    [Fact]
    public void FailingCommand_KeepsItsExitCode_AndReleasesTheLock()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/sh"))
        {
            return;
        }

        var name = "test-" + Guid.NewGuid().ToString("N")[..12];
        var script = CronCommandWrapper.Wrap(name, "exit 7", 60);

        var result = RunSh(["-c", script], Path.GetTempPath(), TimeSpan.FromSeconds(10));

        Assert.Equal(7, result.Exit);
        Assert.False(Directory.Exists($"/tmp/deployat-cron-{name}.lock"));
    }

    private static (int Exit, string Output, string Error) RunSh(string[] args, string workingDirectory, TimeSpan timeout)
    {
        var info = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("sh did not finish");
        }

        return (process.ExitCode, output.Result, error.Result);
    }
}
