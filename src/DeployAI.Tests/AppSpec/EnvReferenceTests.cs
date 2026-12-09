using DeployAI.Core.AppSpec;
using Xunit;

namespace DeployAI.Tests.AppSpec;

public class EnvReferenceTests
{
    [Fact]
    public void Parse_SingleToken_ReturnsNameFieldAndSpan()
    {
        var result = EnvReference.Parse("${{api.PUBLIC_URL}}");

        Assert.False(result.HasErrors);
        var token = Assert.Single(result.Tokens);
        Assert.Equal("api", token.Name);
        Assert.Equal("PUBLIC_URL", token.Field);
        Assert.Equal(0, token.Start);
        Assert.Equal("${{api.PUBLIC_URL}}".Length, token.Length);
    }

    [Fact]
    public void Parse_EmbeddedToken_KeepsSpanInsideSurroundingText()
    {
        const string value = "prefix ${{api.PUBLIC_URL}}/v1";

        var result = EnvReference.Parse(value);

        var token = Assert.Single(result.Tokens);
        Assert.Equal(7, token.Start);
        Assert.Equal("${{api.PUBLIC_URL}}", value.Substring(token.Start, token.Length));
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_MultipleTokens_ReturnsAllInOrder()
    {
        const string value = "${{web.PUBLIC_ORIGINS}},${{admin-ui.PUBLIC_URL}} ${{db.DATABASE_URL}}";

        var result = EnvReference.Parse(value);

        Assert.Equal(
            new[] { ("web", "PUBLIC_ORIGINS"), ("admin-ui", "PUBLIC_URL"), ("db", "DATABASE_URL") },
            result.Tokens.Select(t => (t.Name, t.Field)));
        Assert.All(result.Tokens, t => Assert.StartsWith("${{", value.Substring(t.Start, t.Length)));
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData("${{api.}}")]
    [InlineData("${{API.x}}")]
    [InlineData("${{api}}")]
    [InlineData("${{api.public_url}}")]
    [InlineData("${{-api.PORT}}")]
    [InlineData("${{ api.PORT }}")]
    [InlineData("${{api.PORT")]
    public void Parse_MalformedToken_IsReportedNotPassedThrough(string value)
    {
        var result = EnvReference.Parse(value);

        Assert.Empty(result.Tokens);
        var error = Assert.Single(result.Errors);
        Assert.Equal(0, error.Start);
        Assert.Equal(value, error.Text);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public void Parse_MalformedBesideValid_ReportsBoth()
    {
        const string value = "${{api.PUBLIC_URL}}/${{api.}}";

        var result = EnvReference.Parse(value);

        Assert.Single(result.Tokens);
        var error = Assert.Single(result.Errors);
        Assert.Equal(value.IndexOf("${{api.}}", StringComparison.Ordinal), error.Start);
        Assert.Equal("${{api.}}", error.Text);
    }

    [Theory]
    [InlineData("${NOT_A_REF}")]
    [InlineData("plain value")]
    [InlineData("$")]
    [InlineData("")]
    [InlineData(null)]
    public void Parse_NonReferenceText_IsLeftAlone(string? value)
    {
        var result = EnvReference.Parse(value);

        Assert.Empty(result.Tokens);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_NameLongerThan63Characters_IsMalformed()
    {
        var name = new string('a', 64);

        var result = EnvReference.Parse("${{" + name + ".PORT}}");

        Assert.Empty(result.Tokens);
        Assert.Single(result.Errors);
    }

    [Theory]
    [InlineData("api", true)]
    [InlineData("0api", true)]
    [InlineData("my-api", true)]
    [InlineData("-api", false)]
    [InlineData("Api", false)]
    [InlineData("api_1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidName_FollowsTheGrammar(string? name, bool expected)
    {
        Assert.Equal(expected, EnvReference.IsValidName(name));
    }

    [Fact]
    public void KindValues_RoundTrip()
    {
        foreach (var kind in Enum.GetValues<ServiceKind>())
        {
            Assert.True(ServiceKindValues.TryParse(ServiceKindValues.ToValue(kind), out var parsed));
            Assert.Equal(kind, parsed);
        }

        foreach (var engine in Enum.GetValues<DatastoreEngine>())
        {
            Assert.True(DatastoreEngineValues.TryParse(DatastoreEngineValues.ToValue(engine), out var parsed));
            Assert.Equal(engine, parsed);
        }

        foreach (var kind in Enum.GetValues<EnvironmentKind>())
        {
            Assert.True(EnvironmentKindValues.TryParse(EnvironmentKindValues.ToValue(kind), out var parsed));
            Assert.Equal(kind, parsed);
        }

        Assert.False(ServiceKindValues.TryParse("server", out _));
        Assert.Equal("mariadb", DatastoreEngineValues.ToValue(DatastoreEngine.MariaDb));
    }

    [Fact]
    public void HasPublicDomain_OnlyStaticAndWeb()
    {
        Assert.Equal(
            new[] { ServiceKind.Static, ServiceKind.Web },
            Enum.GetValues<ServiceKind>().Where(ServiceKindValues.HasPublicDomain));
    }
}
