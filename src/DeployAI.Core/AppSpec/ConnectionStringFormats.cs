namespace DeployAI.Core.AppSpec;

/// <summary>
/// Converts a datastore connection URL into the shapes particular drivers expect. A provider-neutral
/// copy of <c>CoolifyProvider.ConvertUriToDotnetConnectionString</c>, which plan item 3.8 makes
/// delegate here; until then the two must agree case for case (both test classes hold the same cases).
/// </summary>
public static class ConnectionStringFormats
{
    /// <summary>
    /// postgres://user:pass@host:5432/db → Host=host;Port=5432;Database=db;Username=user;Password=pass
    /// redis://:pass@host:6379 → host:6379,password=pass. Anything that isn't one of those URIs passes
    /// through untouched — it may already be in the right shape. Npgsql cannot parse a postgres:// URI
    /// out of ASP.NET configuration, and StackExchange.Redis wants host:port with options.
    /// </summary>
    public static string ToDotnet(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
        {
            return uri;
        }

        switch (parsed.Scheme.ToLowerInvariant())
        {
            case "postgres" or "postgresql":
            {
                var userInfo = parsed.UserInfo.Split(':', 2);
                var username = Uri.UnescapeDataString(userInfo[0]);
                var password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty;
                var databaseName = Uri.UnescapeDataString(parsed.AbsolutePath.TrimStart('/'));
                var port = parsed.Port > 0 ? parsed.Port : 5432;
                return $"Host={parsed.Host};Port={port};Database={databaseName};Username={username};Password={password}";
            }
            case "redis" or "rediss":
            {
                var port = parsed.Port > 0 ? parsed.Port : 6379;
                var value = $"{parsed.Host}:{port}";
                var userInfo = parsed.UserInfo.Split(':', 2);
                var password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : null;
                if (!string.IsNullOrEmpty(password))
                {
                    value += $",password={password}";
                }

                if (parsed.Scheme.Equals("rediss", StringComparison.OrdinalIgnoreCase))
                {
                    value += ",ssl=true";
                }

                return value;
            }
            default:
                return uri;
        }
    }
}
