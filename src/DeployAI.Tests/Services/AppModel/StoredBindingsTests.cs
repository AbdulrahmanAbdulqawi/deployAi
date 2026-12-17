using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// The JSON a service's bindings are stored as (plan items 3.9, 3.10). The writer stores it and the deploy
/// order reads it, so a change to the shape would leave every stored row unreadable to one of them.
/// </summary>
public class StoredBindingsTests
{
    /// <summary>Exactly what <c>ServiceEnvironmentWriter</c> stored before the options moved here.</summary>
    private const string StoredByTheWriter =
        """[{"key":"Cors__Origins__0","source":"reference","value":"${{web.PUBLIC_ORIGINS}}","buildTime":false,"secret":false,"why":"read by Program.cs"}]""";

    private static readonly EnvBinding Cors =
        new("Cors__Origins__0", ValueSource.Reference, "${{web.PUBLIC_ORIGINS}}", false, false, "read by Program.cs");

    [Fact]
    public void Serialize_WritesTheShapeTheWriterAlwaysStored()
    {
        Assert.Equal(StoredByTheWriter, StoredBindings.Serialize([Cors]));
    }

    [Fact]
    public void TryParse_ReadsARowTheWriterStored()
    {
        Assert.True(StoredBindings.TryParse(StoredByTheWriter, out var bindings));
        Assert.Equal(Cors, Assert.Single(bindings));
    }

    [Fact]
    public void RoundTrips()
    {
        var bindings = new[]
        {
            Cors,
            new EnvBinding("SECRET_KEY", ValueSource.Generated, "", false, true, "generated"),
            new EnvBinding("API_URL", ValueSource.Literal, "https://x", true, false, "")
        };

        Assert.True(StoredBindings.TryParse(StoredBindings.Serialize(bindings), out var read));
        Assert.Equal(bindings, read);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]")]
    public void NothingStored_IsNoBindings(string? json)
    {
        Assert.True(StoredBindings.TryParse(json, out var bindings));
        Assert.Empty(bindings);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("""[{"key":""")]
    [InlineData("""{"key":"X"}""")]
    [InlineData("""[{"key":"X","source":"telepathy"}]""")]
    public void BadJson_IsRefused_NotThrown(string json)
    {
        Assert.False(StoredBindings.TryParse(json, out var bindings));
        Assert.Empty(bindings);
    }
}
