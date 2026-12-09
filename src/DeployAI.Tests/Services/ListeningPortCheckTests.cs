using DeployAI.Api.Services;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 2.6. A Node, Python or Go app listening on a port other than the one the proxy routes to
/// gives a healthy container behind a 502, and nothing said why. The app's own startup line says which
/// port it took; these tests hold each format it is read from.
/// </summary>
public class ListeningPortCheckTests
{
    private static ListeningAnnouncement One(string line) =>
        Assert.Single(ListeningPortCheck.Parse([line]));

    [Fact]
    public void AspNet_NowListeningOn_AllInterfaces()
    {
        var a = One("info: Microsoft.Hosting.Lifetime[14]      Now listening on: http://[::]:8080");

        Assert.Equal(8080, a.Port);
        Assert.Equal(ListeningHost.Reachable, a.Host);
        Assert.Equal(ListeningSource.FrameworkBind, a.Source);
    }

    [Fact]
    public void AspNet_NowListeningOn_Localhost_IsLoopback()
    {
        var a = One("      Now listening on: http://localhost:5000");

        Assert.Equal(5000, a.Port);
        Assert.Equal(ListeningHost.Loopback, a.Host);
    }

    [Fact]
    public void Uvicorn_RunningOn()
    {
        var a = One("INFO:     Uvicorn running on http://0.0.0.0:8000 (Press CTRL+C to quit)");

        Assert.Equal(8000, a.Port);
        Assert.Equal(ListeningHost.Reachable, a.Host);
        Assert.Equal(ListeningSource.FrameworkBind, a.Source);
    }

    [Fact]
    public void Uvicorn_WithColourCodes_IsStillRead()
    {
        var a = One("INFO:     Uvicorn running on \u001b[1mhttp://127.0.0.1:8000\u001b[0m (Press CTRL+C to quit)");

        Assert.Equal(8000, a.Port);
        Assert.Equal(ListeningHost.Loopback, a.Host);
    }

    [Fact]
    public void Gunicorn_ListeningAt()
    {
        var a = One("[2026-12-09 10:00:00 +0000] [1] [INFO] Listening at: http://0.0.0.0:8000 (1)");

        Assert.Equal(8000, a.Port);
        Assert.Equal(ListeningHost.Reachable, a.Host);
        Assert.Equal(ListeningSource.FrameworkBind, a.Source);
    }

    [Fact]
    public void Next_StartedServerOn()
    {
        var a = One("ready - started server on 0.0.0.0:3000, url: http://localhost:3000");

        Assert.Equal(3000, a.Port);
        Assert.Equal(ListeningHost.Reachable, a.Host);
        Assert.Equal(ListeningSource.FrameworkBind, a.Source);
    }

    [Fact]
    public void Next_LocalUrl_IsOnlyAHint()
    {
        var a = One("   - Local:        http://localhost:3000");

        Assert.Equal(3000, a.Port);
        Assert.Equal(ListeningSource.UrlHint, a.Source);
    }

    [Theory]
    [InlineData("Listening on port 3000", 3000)]
    [InlineData("server listening on :8080", 8080)]
    [InlineData("App listening on http://localhost:4000", 4000)]
    [InlineData("Server running on http://localhost:5001", 5001)]
    [InlineData("Server is running on port 7000", 7000)]
    public void Generic_AppMessages(string line, int port)
    {
        var a = One(line);

        Assert.Equal(port, a.Port);
        Assert.Equal(ListeningSource.AppMessage, a.Source);
    }

    // A number that is not after "port", a colon or host: -- or is followed by a dot -- is not a port.
    [Theory]
    [InlineData("listening on 192.168.1.5")]
    [InlineData("Server running on 16 cores")]
    [InlineData("Server is running on Node 20.11.1")]
    public void Generic_NumbersThatAreNotPorts_AreIgnored(string line)
    {
        Assert.Empty(ListeningPortCheck.Parse([line]));
    }

    [Theory]
    [InlineData("listening on 192.168.1.5:8080", 8080)]
    [InlineData("listening on 3000", 3000)]
    public void Generic_AddressWithPort_AndBarePort_StillRead(string line, int port)
    {
        Assert.Equal(port, One(line).Port);
    }

    [Fact]
    public void LinesThatSayNothingAboutAPort_AreIgnored()
    {
        Assert.Empty(ListeningPortCheck.Parse([
            "info: Microsoft.Hosting.Lifetime[0]",
            "      Application started. Press Ctrl+C to shut down.",
            "npm run build",
            "Compiled successfully in 3000ms"
        ]));
    }

    [Fact]
    public void MultiLineText_IsSplit()
    {
        var found = ListeningPortCheck.Parse(["building\nUvicorn running on http://0.0.0.0:8000\ndone"]);

        Assert.Equal(8000, Assert.Single(found).Port);
    }

    [Fact]
    public void Judge_SamePort_Matches()
    {
        var verdict = ListeningPortCheck.Judge(ListeningPortCheck.Parse(["Now listening on: http://[::]:8080"]), 8080);

        Assert.Equal(PortVerdictKind.Matches, verdict.Kind);
    }

    [Fact]
    public void Judge_OtherPort_IsAMismatch_NamingThePort()
    {
        var verdict = ListeningPortCheck.Judge(
            ListeningPortCheck.Parse(["INFO:     Uvicorn running on http://0.0.0.0:8000"]), 3000);

        Assert.Equal(PortVerdictKind.Mismatch, verdict.Kind);
        Assert.Equal(8000, verdict.Port);
    }

    [Fact]
    public void Judge_FrameworkBoundToLoopback_IsLoopbackOnly()
    {
        var verdict = ListeningPortCheck.Judge(
            ListeningPortCheck.Parse(["INFO:     Uvicorn running on http://127.0.0.1:3000"]), 3000);

        Assert.Equal(PortVerdictKind.LoopbackOnly, verdict.Kind);
        Assert.Equal(3000, verdict.Port);
    }

    [Fact]
    public void Judge_NextLocalLine_IsNotLoopbackEvidence()
    {
        // Next prints "- Local: http://localhost:3000" while it binds every interface.
        var verdict = ListeningPortCheck.Judge(
            ListeningPortCheck.Parse(["   ▲ Next.js 14.2.3", "   - Local:        http://localhost:3000"]), 3000);

        Assert.Equal(PortVerdictKind.Matches, verdict.Kind);
    }

    [Fact]
    public void Judge_AnExplicitBindLine_WinsOverTheNextHint()
    {
        var verdict = ListeningPortCheck.Judge(
            ListeningPortCheck.Parse([
                "   - Local:        http://localhost:3000",
                "ready - started server on 0.0.0.0:4000"
            ]), 3000);

        Assert.Equal(PortVerdictKind.Mismatch, verdict.Kind);
        Assert.Equal(4000, verdict.Port);
    }

    [Fact]
    public void Judge_AnAppMessageNamingLocalhost_IsNotLoopbackEvidence()
    {
        // Express apps commonly print "http://localhost:PORT" while app.listen(PORT) binds everything.
        var verdict = ListeningPortCheck.Judge(
            ListeningPortCheck.Parse(["Server running on http://localhost:3000"]), 3000);

        Assert.Equal(PortVerdictKind.Matches, verdict.Kind);
    }

    [Fact]
    public void Judge_ConflictingPorts_IsUnknown()
    {
        var verdict = ListeningPortCheck.Judge(
            ListeningPortCheck.Parse(["Listening on port 4000", "Listening on port 5000"]), 3000);

        Assert.Equal(PortVerdictKind.Unknown, verdict.Kind);
    }

    [Fact]
    public void Judge_SeveralPorts_OneOfThemRouted_Matches()
    {
        // Kestrel bound to two URLs; the proxy reaches the app on one of them.
        var verdict = ListeningPortCheck.Judge(
            ListeningPortCheck.Parse(["Now listening on: http://[::]:8080", "Now listening on: http://[::]:5000"]), 8080);

        Assert.Equal(PortVerdictKind.Matches, verdict.Kind);
    }

    [Fact]
    public void Judge_TheSameLineRepeatedAcrossRestarts_IsOnePort()
    {
        var verdict = ListeningPortCheck.Judge(
            ListeningPortCheck.Parse(["Uvicorn running on http://0.0.0.0:8000", "Uvicorn running on http://0.0.0.0:8000"]), 3000);

        Assert.Equal(PortVerdictKind.Mismatch, verdict.Kind);
        Assert.Equal(8000, verdict.Port);
    }

    [Fact]
    public void Judge_NothingParsed_IsUnknown()
    {
        Assert.Equal(PortVerdictKind.Unknown, ListeningPortCheck.Judge([], 3000).Kind);
    }
}
