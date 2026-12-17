using DeployAI.Core.Deployments.Generation;
using DeployAI.Providers.Coolify;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Coolify's API validates <c>start_command</c> against <c>SHELL_SAFE_COMMAND_PATTERN</c> and answers
/// 422 to anything else. MockHttp accepts any body, so the provider boundary tests cannot see that
/// refusal; these hold DeployAt's port of the rule to cases checked against Coolify's own pattern.
/// </summary>
public class CoolifyCommandRulesTests
{
    [Theory]
    [InlineData("node dist/index.js")]
    [InlineData("npm run build && npm start")]
    [InlineData("cd api && node server.js")]
    [InlineData("node -e 'require(1)'")]
    [InlineData("gunicorn app:app --bind \"0.0.0.0:8000\"")]
    [InlineData("sh -c 'npx prisma migrate deploy || { echo \"x\"; exit 1; }; exec node dist/index.js'")]
    public void AcceptsWhatCoolifyAccepts(string command)
    {
        Assert.True(CoolifyCommandRules.IsAccepted(command));
    }

    [Theory]
    [InlineData("sh -c 'node -e '\\''require(1)'\\'''")]
    [InlineData("node a.js; node b.js")]
    [InlineData("node server.js | tee log")]
    [InlineData("echo \"$HOME\"")]
    [InlineData("node server.js\nrm -rf /")]
    [InlineData("")]
    public void RefusesWhatCoolifyRefuses(string command)
    {
        Assert.False(CoolifyCommandRules.IsAccepted(command));
    }

    [Theory]
    [InlineData("node dist/index.js", "node dist/index.js")]
    [InlineData("uvicorn main:app --host 0.0.0.0 --port $PORT", "sh -c 'uvicorn main:app --host 0.0.0.0 --port $PORT'")]
    [InlineData("sh -c 'npx prisma migrate deploy; exec node a.js'", "sh -c 'npx prisma migrate deploy; exec node a.js'")]
    [InlineData("node -e 'x' --port $PORT", "node -e 'x' --port $PORT")]
    public void ForCoolify_QuotesOnlyWhatCoolifyWouldOtherwiseRefuse(string command, string expected)
    {
        Assert.Equal(expected, CoolifyCommandRules.ForCoolify(command));
    }

    [Fact]
    public void RefusesACommandLongerThanCoolifysLimit()
    {
        Assert.True(CoolifyCommandRules.IsAccepted(new string('a', CoolifyCommandRules.MaxCommandLength)));
        Assert.False(CoolifyCommandRules.IsAccepted(new string('a', CoolifyCommandRules.MaxCommandLength + 1)));
    }

    [Fact]
    public void AWrapAroundAQuotedCommandIsWhatCoolifyRefuses()
    {
        // The reason plan item 2.5 checks the wrapped command before sending it.
        Assert.True(CoolifyCommandRules.IsAccepted("node -e 'require(1)'"));
        Assert.False(CoolifyCommandRules.IsAccepted(ReleaseCommandWrapper.Wrap("npm run migrate", "node -e 'require(1)'")));
    }

    [Fact]
    public void AFailingLongWordReturnsQuickly()
    {
        var command = new string('a', 900) + "\\";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.False(CoolifyCommandRules.IsAccepted(command));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }
}
