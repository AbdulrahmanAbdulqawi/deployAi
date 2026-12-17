using System.Text.RegularExpressions;

namespace DeployAI.Core.AppSpec;

/// <summary>One well-formed <c>${{name.FIELD}}</c> token in a binding value, with its span in that value.</summary>
public sealed record EnvReferenceToken(string Name, string Field, int Start, int Length);

/// <summary>A <c>${{...}}</c> that does not match the reference grammar, with its span and a plain-words message.</summary>
public sealed record EnvReferenceError(int Start, int Length, string Text, string Message);

/// <summary>
/// Everything <see cref="EnvReference.Parse"/> found in one value: the well-formed tokens and every
/// malformed one. A malformed token is never silently passed through as literal text.
/// </summary>
public sealed record EnvReferenceParseResult(
    IReadOnlyList<EnvReferenceToken> Tokens,
    IReadOnlyList<EnvReferenceError> Errors)
{
    /// <summary>True when the value held at least one malformed <c>${{...}}</c>.</summary>
    public bool HasErrors => Errors.Count > 0;
}

/// <summary>
/// The reference grammar of doc 14 §2.2: a binding value may embed any number of
/// <c>${{name.FIELD}}</c> tokens (for example <c>${{api.PUBLIC_URL}}/v1</c>), where <c>name</c> is a
/// service or datastore of the same <see cref="AppSpec"/> and <c>FIELD</c> one of
/// <see cref="ReferenceFields"/>. A single-brace <c>${NAME}</c> is shell or framework syntax and is
/// left alone.
/// </summary>
public static class EnvReference
{
    /// <summary>The grammar of a service or datastore name: lowercase, digits and hyphens, at most 63 characters.</summary>
    public const string NamePattern = "[a-z0-9][a-z0-9-]{0,62}";

    /// <summary>The grammar of a referenced field: an upper-case identifier.</summary>
    public const string FieldPattern = "[A-Z][A-Z0-9_]*";

    private const string Open = "${{";
    private const string Close = "}}";

    private static readonly Regex NameRegex = new("^" + NamePattern + "\\z", RegexOptions.CultureInvariant);
    private static readonly Regex InnerRegex = new(
        "^(?<name>" + NamePattern + ")\\.(?<field>" + FieldPattern + ")\\z", RegexOptions.CultureInvariant);

    /// <summary>True when <paramref name="name"/> matches <see cref="NamePattern"/> in full.</summary>
    public static bool IsValidName(string? name) => name is not null && NameRegex.IsMatch(name);

    /// <summary>
    /// Finds every <c>${{...}}</c> token in <paramref name="value"/>. Each one either parses as
    /// <c>name.FIELD</c> or is returned as an error with its span; an unterminated <c>${{</c> is an
    /// error running to the end of the value. A null or empty value has neither.
    /// </summary>
    public static EnvReferenceParseResult Parse(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return new([], []);
        }

        var tokens = new List<EnvReferenceToken>();
        var errors = new List<EnvReferenceError>();
        var index = 0;
        while ((index = value.IndexOf(Open, index, StringComparison.Ordinal)) >= 0)
        {
            var close = value.IndexOf(Close, index + Open.Length, StringComparison.Ordinal);
            if (close < 0)
            {
                errors.Add(new EnvReferenceError(
                    index,
                    value.Length - index,
                    value[index..],
                    "This reference is never closed: it needs \"}}\" after the name and field."));
                break;
            }

            var length = close + Close.Length - index;
            var inner = value.Substring(index + Open.Length, close - index - Open.Length);
            var match = InnerRegex.Match(inner);
            if (match.Success)
            {
                tokens.Add(new EnvReferenceToken(match.Groups["name"].Value, match.Groups["field"].Value, index, length));
            }
            else
            {
                errors.Add(new EnvReferenceError(
                    index,
                    length,
                    value.Substring(index, length),
                    "This reference is not in the form ${{name.FIELD}}: a lowercase service or database name, "
                    + "a dot, and an upper-case field such as PUBLIC_URL."));
            }

            index += length;
        }

        return new(tokens, errors);
    }
}

/// <summary>The fields a reference may ask of a service or a datastore (doc 14 §2.2).</summary>
public static class ReferenceFields
{
    /// <summary>A service's public URL, scheme included. Static and Web services only.</summary>
    public const string PublicUrl = "PUBLIC_URL";

    /// <summary>A service's public origins, comma-separated, for CORS. Static and Web services only.</summary>
    public const string PublicOrigins = "PUBLIC_ORIGINS";

    /// <summary>A service's URL inside the environment's network. Not for Worker or Cron services.</summary>
    public const string PrivateUrl = "PRIVATE_URL";

    /// <summary>A service's host name inside the environment's network. Not for Worker or Cron services.</summary>
    public const string PrivateHost = "PRIVATE_HOST";

    /// <summary>The port a service or datastore listens on.</summary>
    public const string Port = "PORT";

    /// <summary>A SQL datastore's connection URL.</summary>
    public const string DatabaseUrl = "DATABASE_URL";

    /// <summary>A Redis datastore's connection URL.</summary>
    public const string RedisUrl = "REDIS_URL";

    /// <summary>A datastore's connection string in the form its drivers expect.</summary>
    public const string ConnectionString = "CONNECTION_STRING";

    /// <summary>A datastore's host name inside the environment's network.</summary>
    public const string Host = "HOST";

    /// <summary>The fields a service can be referenced for.</summary>
    public static IReadOnlySet<string> ServiceFields { get; } =
        new HashSet<string>(StringComparer.Ordinal) { PublicUrl, PublicOrigins, PrivateUrl, PrivateHost, Port };

    /// <summary>The fields a datastore can be referenced for.</summary>
    public static IReadOnlySet<string> DatastoreFields { get; } =
        new HashSet<string>(StringComparer.Ordinal) { DatabaseUrl, RedisUrl, ConnectionString, Host, Port };
}

/// <summary>
/// The variables DeployAI sets on every service itself (<see cref="ValueSource.System"/>).
/// <c>PORT</c> is deliberately absent: it stays owned by plan item 2.6's
/// <c>DeploymentOrchestrator.EnsurePortSettingAsync</c>, which writes it from the port the started
/// app actually listens on; a second writer here would race it.
/// </summary>
public static class SystemVariables
{
    public const string ServiceName = "DEPLOYAT_SERVICE_NAME";
    public const string ServiceKind = "DEPLOYAT_SERVICE_KIND";
    public const string Environment = "DEPLOYAT_ENVIRONMENT";
    public const string GitCommitSha = "DEPLOYAT_GIT_COMMIT_SHA";
    public const string PublicUrl = "DEPLOYAT_PUBLIC_URL";
    public const string PrivateUrl = "DEPLOYAT_PRIVATE_URL";

    /// <summary>Every system variable name.</summary>
    public static IReadOnlyList<string> All { get; } =
        [ServiceName, ServiceKind, Environment, GitCommitSha, PublicUrl, PrivateUrl];
}
