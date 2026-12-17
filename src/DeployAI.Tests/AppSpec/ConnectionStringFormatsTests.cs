using DeployAI.Core.AppSpec;
using Xunit;

namespace DeployAI.Tests.AppSpec;

/// <summary>
/// The same cases as <c>CoolifyProviderDatabaseTests.ConvertUriToDotnetConnectionString_ConvertsPerScheme</c>:
/// this is the provider-neutral copy that plan item 3.8 makes the Coolify provider delegate to, so
/// the two must agree case for case until then.
/// </summary>
public class ConnectionStringFormatsTests
{
    [Theory]
    // Npgsql cannot parse a postgres:// URI out of ASP.NET configuration — it needs keywords.
    [InlineData("postgres://user:pass@db:5432/app", "Host=db;Port=5432;Database=app;Username=user;Password=pass")]
    [InlineData("postgresql://u%40x:p%3Aw@host:5433/my-db", "Host=host;Port=5433;Database=my-db;Username=u@x;Password=p:w")]
    // StackExchange.Redis wants host:port with options, not a redis:// URI.
    [InlineData("redis://:secret@redis:6379", "redis:6379,password=secret")]
    [InlineData("redis://redis:6380", "redis:6380")]
    [InlineData("rediss://:secret@redis:6379", "redis:6379,password=secret,ssl=true")]
    // Already-keyword values and unknown schemes pass through untouched.
    [InlineData("Host=db;Database=app;Username=u;Password=p", "Host=db;Database=app;Username=u;Password=p")]
    // MySqlConnector, like Npgsql, wants keywords; a mysql:// URI under ConnectionStrings__ fails at startup.
    [InlineData("mysql://user:pass@db:3306/app", "Server=db;Port=3306;Database=app;User ID=user;Password=pass")]
    [InlineData("mariadb://u%40x:p%3Aw@maria:3307/my-db", "Server=maria;Port=3307;Database=my-db;User ID=u@x;Password=p:w")]
    [InlineData("mysql://user:pass@db/app", "Server=db;Port=3306;Database=app;User ID=user;Password=pass")]
    // The Mongo driver takes a URI even under ConnectionStrings__: it is never rewritten.
    [InlineData("mongodb://user:pass@mongo:27017/app?authSource=admin", "mongodb://user:pass@mongo:27017/app?authSource=admin")]
    public void ToDotnet_ConvertsPerScheme(string input, string expected)
    {
        Assert.Equal(expected, ConnectionStringFormats.ToDotnet(input));
    }

    [Fact]
    public void ToDotnet_DefaultsThePostgresPort_WhenTheUriOmitsIt()
    {
        Assert.Equal(
            "Host=db;Port=5432;Database=app;Username=u;Password=p",
            ConnectionStringFormats.ToDotnet("postgres://u:p@db/app"));
    }
}
