using DeployAI.Api.Services.AppModel;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

public class EnvKeyClassifierTests
{
    [Theory]
    // A list of origins in one value.
    [InlineData("CORS_ALLOWED_ORIGINS", EnvKeyClass.OriginList)]
    [InlineData("ALLOWED_ORIGINS", EnvKeyClass.OriginList)]
    [InlineData("CORS_ORIGINS", EnvKeyClass.OriginList)]
    [InlineData("cors_allowed_origins", EnvKeyClass.OriginList)]
    [InlineData("Cors__AllowedOrigins", EnvKeyClass.OriginList)]
    [InlineData("Auth__AllowedOrigins", EnvKeyClass.OriginList)]
    [InlineData("Cors__Origins", EnvKeyClass.OriginList)]
    [InlineData("cors__origins", EnvKeyClass.OriginList)]
    // One origin per indexed key: how ASP.NET binds a string[].
    [InlineData("Cors__Origins__0", EnvKeyClass.OriginIndexed)]
    [InlineData("Cors__AllowedOrigins__0", EnvKeyClass.OriginIndexed)]
    [InlineData("AllowedOrigins__0", EnvKeyClass.OriginIndexed)]
    [InlineData("cors__origins__1", EnvKeyClass.OriginIndexed)]
    // One frontend URL.
    [InlineData("FRONTEND_URL", EnvKeyClass.SingleFrontendUrl)]
    [InlineData("CLIENT_URL", EnvKeyClass.SingleFrontendUrl)]
    [InlineData("WEB_URL", EnvKeyClass.SingleFrontendUrl)]
    [InlineData("CORS_ORIGIN", EnvKeyClass.SingleFrontendUrl)]
    [InlineData("frontend_url", EnvKeyClass.SingleFrontendUrl)]
    [InlineData("App__FrontendUrl", EnvKeyClass.SingleFrontendUrl)]
    [InlineData("App__BaseUrl", EnvKeyClass.SingleFrontendUrl)]
    // The server's own public URL.
    [InlineData("API_URL", EnvKeyClass.OwnApiUrl)]
    [InlineData("PUBLIC_API_URL", EnvKeyClass.OwnApiUrl)]
    [InlineData("App__ApiUrl", EnvKeyClass.OwnApiUrl)]
    [InlineData("api_url", EnvKeyClass.OwnApiUrl)]
    // A website's pointer at its API.
    [InlineData("NEXT_PUBLIC_API_URL", EnvKeyClass.WebsiteApiUrl)]
    [InlineData("VITE_API_URL", EnvKeyClass.WebsiteApiUrl)]
    [InlineData("API_BASE_URL", EnvKeyClass.WebsiteApiUrl)]
    [InlineData("REACT_APP_API_BASE", EnvKeyClass.WebsiteApiUrl)]
    [InlineData("vite_api_url", EnvKeyClass.WebsiteApiUrl)]
    // Databases.
    [InlineData("DATABASE_URL", EnvKeyClass.DatabaseUri)]
    [InlineData("POSTGRES_URL", EnvKeyClass.DatabaseUri)]
    [InlineData("PRIMARY_DATABASE_URL", EnvKeyClass.DatabaseUri)]
    [InlineData("database_url", EnvKeyClass.DatabaseUri)]
    [InlineData("ConnectionStrings__Default", EnvKeyClass.DotnetConnectionString)]
    [InlineData("ConnectionStrings__Postgres", EnvKeyClass.DotnetConnectionString)]
    [InlineData("connectionstrings__defaultconnection", EnvKeyClass.DotnetConnectionString)]
    [InlineData("ConnectionStrings__Redis", EnvKeyClass.RedisConnectionString)]
    [InlineData("ConnectionStrings__RedisCache", EnvKeyClass.RedisConnectionString)]
    [InlineData("REDIS_URL", EnvKeyClass.RedisUri)]
    [InlineData("CACHE_REDIS_URL", EnvKeyClass.RedisUri)]
    [InlineData("redis_url", EnvKeyClass.RedisUri)]
    // MongoDB and MySQL/MariaDB URLs: until plan 3.38 these were Other, so a provisioned MongoDB or
    // MySQL existed and never reached the app that read it.
    [InlineData("MONGODB_URI", EnvKeyClass.MongoUri)]
    [InlineData("MONGODB_URL", EnvKeyClass.MongoUri)]
    [InlineData("MONGO_URI", EnvKeyClass.MongoUri)]
    [InlineData("MONGO_URL", EnvKeyClass.MongoUri)]
    [InlineData("mongodb_uri", EnvKeyClass.MongoUri)]
    [InlineData("APP_MONGODB_URI", EnvKeyClass.MongoUri)]
    [InlineData("SESSION_MONGO_URL", EnvKeyClass.MongoUri)]
    [InlineData("MYSQL_URL", EnvKeyClass.MySqlUri)]
    [InlineData("MYSQL_URI", EnvKeyClass.MySqlUri)]
    [InlineData("MARIADB_URL", EnvKeyClass.MySqlUri)]
    [InlineData("mysql_url", EnvKeyClass.MySqlUri)]
    [InlineData("REPORTS_MYSQL_URL", EnvKeyClass.MySqlUri)]
    // Everything else is the app's own business.
    [InlineData("JWT_SECRET", EnvKeyClass.Other)]
    [InlineData("Jwt__Key", EnvKeyClass.Other)]
    [InlineData("STRIPE_KEY", EnvKeyClass.Other)]
    // A third-party section's URL is that service's address, not this app's frontend or API.
    [InlineData("Stripe__BaseUrl", EnvKeyClass.Other)]
    [InlineData("Stripe__ApiUrl", EnvKeyClass.Other)]
    [InlineData("", EnvKeyClass.Other)]
    [InlineData("ConnectionStrings__", EnvKeyClass.Other)]
    public void Classify_ReadsTheClassFromTheName(string key, EnvKeyClass expected) =>
        Assert.Equal(expected, EnvKeyClassifier.Classify(key));

    [Fact]
    public void Classify_Null_IsOther() =>
        Assert.Equal(EnvKeyClass.Other, EnvKeyClassifier.Classify(null));

    [Theory]
    [InlineData("Cors__Origins__0", "Cors__Origins")]
    [InlineData("AllowedOrigins__3", "AllowedOrigins")]
    public void TryGetIndexedPrefix_ReturnsTheArrayKey(string key, string expected)
    {
        Assert.True(EnvKeyClassifier.TryGetIndexedPrefix(key, out var prefix));
        Assert.Equal(expected, prefix);
    }

    [Fact]
    public void TryGetIndexedPrefix_NonIndexedKey_IsFalse() =>
        Assert.False(EnvKeyClassifier.TryGetIndexedPrefix("Cors__Origins", out _));
}
