using System.Text.RegularExpressions;

namespace DeployAI.Api.Services.AppModel;

/// <summary>What an environment variable's name says the app wants in it (<see cref="EnvKeyClassifier"/>).</summary>
public enum EnvKeyClass
{
    /// <summary>The app's own business; DeployAI binds nothing to it.</summary>
    Other,

    /// <summary>Allowed CORS origins, comma-separated, in one value.</summary>
    OriginList,

    /// <summary>One element of an ASP.NET string[] of origins (<c>Cors__Origins__0</c>).</summary>
    OriginIndexed,

    /// <summary>The one URL of the frontend that calls this server.</summary>
    SingleFrontendUrl,

    /// <summary>The server's own public URL.</summary>
    OwnApiUrl,

    /// <summary>A website's pointer at the API it calls.</summary>
    WebsiteApiUrl,

    /// <summary>A SQL database URL (<c>postgres://…</c>).</summary>
    DatabaseUri,

    /// <summary>An ADO.NET connection string under <c>ConnectionStrings__</c>.</summary>
    DotnetConnectionString,

    /// <summary>A <c>ConnectionStrings__</c> key whose name says it is Redis (StackExchange format, not a URL).</summary>
    RedisConnectionString,

    /// <summary>A Redis URL (<c>redis://…</c>).</summary>
    RedisUri,

    /// <summary>A MongoDB URL (<c>mongodb://…</c>).</summary>
    MongoUri,

    /// <summary>A MySQL or MariaDB URL (<c>mysql://…</c>).</summary>
    MySqlUri
}

/// <summary>
/// Reads the class of a configuration key from its name, case-insensitively. This is "detect the class",
/// not "guess a name": the builder binds a key only after the app was seen to read it, and the class
/// decides what it is bound to. Exact names are checked before suffixes, so <c>API_URL</c> is the
/// server's own URL while <c>VITE_API_URL</c> is a website's pointer at it.
/// </summary>
public static partial class EnvKeyClassifier
{
    private const string ConnectionStringsPrefix = "ConnectionStrings__";

    private static readonly HashSet<string> OriginListNames =
        new(["CORS_ALLOWED_ORIGINS", "ALLOWED_ORIGINS", "CORS_ORIGINS", "AllowedOrigins"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> SingleFrontendUrlNames =
        new(["FRONTEND_URL", "CLIENT_URL", "WEB_URL", "CORS_ORIGIN"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> OwnApiUrlNames =
        new(["API_URL", "PUBLIC_API_URL"], StringComparer.OrdinalIgnoreCase);

    // A bare *__BaseUrl or *__ApiUrl is as often a third-party section's address (Stripe__BaseUrl) as this
    // app's, and binding the website URL over it breaks the app; only sections that name the app itself count.
    private static readonly HashSet<string> FrontendUrlSections =
        new(["App", "Frontend", "Client", "Web", "Site", "Spa"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> OwnApiUrlSections =
        new(["App", "Api", "Server", "Backend"], StringComparer.OrdinalIgnoreCase);

    private static readonly string[] WebsiteApiUrlSuffixes = ["API_URL", "API_BASE_URL", "API_BASE"];

    private static readonly HashSet<string> DatabaseUriNames =
        new(["DATABASE_URL", "POSTGRES_URL"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> MongoUriNames =
        new(["MONGODB_URI", "MONGODB_URL", "MONGO_URI", "MONGO_URL"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> MySqlUriNames =
        new(["MYSQL_URL", "MYSQL_URI", "MARIADB_URL"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The class of <paramref name="key"/>; <see cref="EnvKeyClass.Other"/> for null or blank.</summary>
    public static EnvKeyClass Classify(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return EnvKeyClass.Other;
        }

        key = key.Trim();

        if (key.StartsWith(ConnectionStringsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var name = key[ConnectionStringsPrefix.Length..];
            if (name.Length == 0)
            {
                return EnvKeyClass.Other;
            }

            return name.Contains("redis", StringComparison.OrdinalIgnoreCase)
                ? EnvKeyClass.RedisConnectionString
                : EnvKeyClass.DotnetConnectionString;
        }

        if (TryGetIndexedPrefix(key, out _))
        {
            return EnvKeyClass.OriginIndexed;
        }

        if (OriginListNames.Contains(key) || EndsWith(key, "__AllowedOrigins") || EndsWith(key, "__Origins"))
        {
            return EnvKeyClass.OriginList;
        }

        if (SingleFrontendUrlNames.Contains(key) || EndsWith(key, "__FrontendUrl") || IsSectionKey(key, "__BaseUrl", FrontendUrlSections))
        {
            return EnvKeyClass.SingleFrontendUrl;
        }

        if (OwnApiUrlNames.Contains(key) || IsSectionKey(key, "__ApiUrl", OwnApiUrlSections))
        {
            return EnvKeyClass.OwnApiUrl;
        }

        // API_URL itself was taken above; API_BASE_URL and API_BASE count on their own.
        if (WebsiteApiUrlSuffixes.Any(suffix => key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
        {
            return EnvKeyClass.WebsiteApiUrl;
        }

        if (DatabaseUriNames.Contains(key) || EndsWith(key, "_DATABASE_URL"))
        {
            return EnvKeyClass.DatabaseUri;
        }

        if (key.Equals("REDIS_URL", StringComparison.OrdinalIgnoreCase) || EndsWith(key, "_REDIS_URL"))
        {
            return EnvKeyClass.RedisUri;
        }

        if (MongoUriNames.Contains(key) || EndsWith(key, "_MONGODB_URI") || EndsWith(key, "_MONGO_URL"))
        {
            return EnvKeyClass.MongoUri;
        }

        if (MySqlUriNames.Contains(key) || EndsWith(key, "_MYSQL_URL"))
        {
            return EnvKeyClass.MySqlUri;
        }

        return EnvKeyClass.Other;
    }

    /// <summary>
    /// True when <paramref name="key"/> is one element of an indexed origins array
    /// (<c>Cors__Origins__0</c>, <c>AllowedOrigins__3</c>); <paramref name="prefix"/> is the array's key.
    /// </summary>
    public static bool TryGetIndexedPrefix(string? key, out string prefix)
    {
        var match = key is null ? Match.Empty : IndexedOriginsPattern().Match(key.Trim());
        prefix = match.Success ? match.Groups["prefix"].Value : string.Empty;
        return match.Success;
    }

    private static bool EndsWith(string key, string suffix) =>
        key.Length > suffix.Length && key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    private static bool IsSectionKey(string key, string suffix, HashSet<string> sections) =>
        EndsWith(key, suffix) && sections.Contains(key[..^suffix.Length]);

    [GeneratedRegex(@"^(?<prefix>.*Origins)__\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IndexedOriginsPattern();
}
