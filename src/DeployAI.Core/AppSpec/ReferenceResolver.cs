using System.Security.Cryptography;
using System.Text;

namespace DeployAI.Core.AppSpec;

/// <summary>
/// One environment variable with its concrete value for this deploy. <paramref name="Provenance"/>
/// says where the value came from in plain words (<c>literal</c>, <c>secret</c>, <c>generated</c>,
/// <c>system</c>, <c>reference api.PUBLIC_URL</c>) and never carries the value itself.
/// </summary>
public sealed record ResolvedEnv(string Key, string Value, bool BuildTime, bool Secret, string Provenance)
{
    /// <summary>Keeps a secret value out of logs and exception text.</summary>
    public override string ToString() =>
        $"ResolvedEnv {{ Key = {Key}, Value = {(Secret ? "***" : Value)}, BuildTime = {BuildTime}, "
        + $"Secret = {Secret}, Provenance = {Provenance} }}";
}

/// <summary>
/// A binding that was left out of this deploy because a reference in it could not be resolved.
/// <paramref name="Reference"/> is the token that failed (for example <c>${{api.PUBLIC_URL}}</c>).
/// <paramref name="CouldNotLook"/> separates "DeployAI could not read the facts" from "the thing is
/// not there": the first is a gap in what DeployAI knows, the second a fact about the environment.
/// </summary>
public sealed record UnresolvedEnv(string Key, string Reference, string Reason, bool CouldNotLook);

/// <summary>
/// One service's resolved variables. <paramref name="Env"/> is ordered by key (ordinal);
/// <paramref name="EnvHash"/> is the lowercase hex SHA-256 described on <see cref="ReferenceResolver.HashEnv"/>.
/// </summary>
public sealed record ResolvedService(
    string Name,
    ServiceKind Kind,
    IReadOnlyList<ResolvedEnv> Env,
    IReadOnlyList<UnresolvedEnv> Unresolved,
    string EnvHash);

/// <summary>An <see cref="AppSpec"/> resolved against one deploy's <see cref="LiveFacts"/>.</summary>
public sealed record ResolvedSpec(string EnvironmentName, IReadOnlyList<ResolvedService> Services);

/// <summary>
/// Resolves an <see cref="AppSpec"/>'s <c>${{name.FIELD}}</c> references and adds DeployAI's
/// <see cref="SystemVariables"/>, against facts read fresh on every deploy (doc 14 §2.2, plan 3.6).
/// Pure: references read the live facts, never other bindings, so the order bindings or services are
/// resolved in does not change the answer.
/// <para>
/// A value with any token that cannot be resolved is left out entirely and reported in
/// <see cref="ResolvedService.Unresolved"/>. Writing <c>${{api.PUBLIC_URL}}/v1</c>, or a
/// half-resolved <c>/v1</c>, into an app turns a missing fact into a broken request at runtime that
/// nothing points back to; an omitted key is something the required-configuration check can name.
/// </para>
/// </summary>
public static class ReferenceResolver
{
    private const string IndexedSuffix = "__0";

    /// <summary>Resolves every service of <paramref name="spec"/>.</summary>
    public static ResolvedSpec Resolve(AppSpec spec, LiveFacts facts, SystemContext context)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(context);

        var lookup = new FactLookup(spec, facts);
        var services = spec.Services
            .Select(service => ResolveService(service, lookup, context))
            .ToList();
        return new ResolvedSpec(spec.EnvironmentName, services);
    }

    /// <summary>
    /// The lowercase hex SHA-256 over <paramref name="env"/> sorted by key (ordinal), one
    /// <c>len:key=len:value|buildtime|secret</c> line each; the length prefixes keep a value holding a
    /// newline from reading as a second entry. Secret values are part of the hash — a rotated secret
    /// must change it — and appear in no text this class produces.
    /// </summary>
    public static string HashEnv(IEnumerable<ResolvedEnv> env)
    {
        var builder = new StringBuilder();
        foreach (var entry in env.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            builder.Append(entry.Key.Length).Append(':').Append(entry.Key)
                .Append('=').Append(entry.Value.Length).Append(':').Append(entry.Value)
                .Append('|').Append(entry.BuildTime ? "true" : "false")
                .Append('|').Append(entry.Secret ? "true" : "false")
                .Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static ResolvedService ResolveService(ServiceSpec service, FactLookup lookup, SystemContext context)
    {
        var env = new Dictionary<string, ResolvedEnv>(StringComparer.Ordinal);
        var unresolved = new List<UnresolvedEnv>();
        var explicitKeys = new HashSet<string>(service.Env.Select(b => b.Key), StringComparer.Ordinal);

        foreach (var binding in service.Env)
        {
            // A later binding of the same key wins, resolved or not: a stale earlier value must not
            // survive because the one meant to replace it could not be resolved.
            env.Remove(binding.Key);
            unresolved.RemoveAll(u => u.Key == binding.Key);

            var secret = binding.Secret || binding.Source is ValueSource.Secret or ValueSource.Generated;
            switch (binding.Source)
            {
                case ValueSource.Reference:
                    ResolveReference(binding, secret, lookup, explicitKeys, env, unresolved);
                    break;
                default:
                    env[binding.Key] = new ResolvedEnv(binding.Key, binding.Value, binding.BuildTime, secret, ProvenanceOf(binding.Source));
                    break;
            }
        }

        foreach (var system in SystemValues(service, lookup, context))
        {
            // A user binding with the same key wins, even an unresolved one: substituting DeployAI's
            // value for one the user chose would be a silent override.
            if (!explicitKeys.Contains(system.Key))
            {
                env[system.Key] = system;
            }
        }

        var ordered = env.Values.OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
        return new ResolvedService(service.Name, service.Kind, ordered, unresolved, HashEnv(ordered));
    }

    private static void ResolveReference(
        EnvBinding binding,
        bool secret,
        FactLookup lookup,
        HashSet<string> explicitKeys,
        Dictionary<string, ResolvedEnv> env,
        List<UnresolvedEnv> unresolved)
    {
        var parsed = EnvReference.Parse(binding.Value);
        if (parsed.HasErrors)
        {
            var error = parsed.Errors[0];
            unresolved.Add(new UnresolvedEnv(binding.Key, error.Text, error.Message, CouldNotLook: false));
            return;
        }

        var answers = parsed.Tokens.Select(token => (Token: token, Answer: lookup.Lookup(token.Name, token.Field))).ToList();
        var failure = answers.FirstOrDefault(a => a.Answer.Failed && a.Answer.CouldNotLook);
        if (failure.Token is null)
        {
            failure = answers.FirstOrDefault(a => a.Answer.Failed);
        }

        if (failure.Token is not null)
        {
            unresolved.Add(new UnresolvedEnv(
                binding.Key,
                binding.Value.Substring(failure.Token.Start, failure.Token.Length),
                failure.Answer.Reason!,
                failure.Answer.CouldNotLook));
            return;
        }

        secret = secret || answers.Any(a => a.Answer.Sensitive);
        var provenance = parsed.Tokens.Count == 0
            ? ProvenanceOf(ValueSource.Literal)
            : "reference " + string.Join(", ", parsed.Tokens.Select(t => $"{t.Name}.{t.Field}").Distinct(StringComparer.Ordinal));

        // ASP.NET binds AllowedOrigins__0, __1, ... as an array, one origin per key; a comma-joined
        // list written into __0 becomes a single origin that matches nothing (CrossProviderUrlWiring
        // .IsIndexedAllowedOriginsKey). So a bare PUBLIC_ORIGINS on an __0 key expands to one key each.
        if (binding.Key.EndsWith(IndexedSuffix, StringComparison.Ordinal)
            && parsed.Tokens.Count == 1
            && parsed.Tokens[0] is { Start: 0, Field: ReferenceFields.PublicOrigins } only
            && only.Length == binding.Value.Length)
        {
            var prefix = binding.Key[..^IndexedSuffix.Length] + "__";
            var origins = answers[0].Answer.List!;
            for (var i = 0; i < origins.Count; i++)
            {
                var key = prefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (i == 0 || !explicitKeys.Contains(key))
                {
                    env[key] = new ResolvedEnv(key, origins[i], binding.BuildTime, secret, provenance);
                }
            }

            return;
        }

        var value = new StringBuilder(binding.Value);
        for (var i = answers.Count - 1; i >= 0; i--)
        {
            var (token, answer) = answers[i];
            value.Remove(token.Start, token.Length).Insert(token.Start, answer.Value);
        }

        env[binding.Key] = new ResolvedEnv(binding.Key, value.ToString(), binding.BuildTime, secret, provenance);
    }

    private static IEnumerable<ResolvedEnv> SystemValues(ServiceSpec service, FactLookup lookup, SystemContext context)
    {
        yield return Sys(SystemVariables.ServiceName, service.Name);
        yield return Sys(SystemVariables.ServiceKind, ServiceKindValues.ToValue(service.Kind));
        yield return Sys(SystemVariables.Environment, context.EnvironmentName);
        if (!string.IsNullOrEmpty(context.CommitSha))
        {
            yield return Sys(SystemVariables.GitCommitSha, context.CommitSha);
        }

        var facts = lookup.KnownServiceFacts(service.Name);
        if (facts is null)
        {
            yield break;
        }

        if (ServiceKindValues.HasPublicDomain(service.Kind) && Origin.Normalize(facts.PublicUrl) is { } publicUrl)
        {
            yield return Sys(SystemVariables.PublicUrl, publicUrl);
        }

        if (PrivateUrl(facts) is { } privateUrl)
        {
            yield return Sys(SystemVariables.PrivateUrl, privateUrl);
        }

        static ResolvedEnv Sys(string key, string value) => new(key, value, BuildTime: false, Secret: false, "system");
    }

    private static string? PrivateUrl(ServiceFacts facts) =>
        string.IsNullOrWhiteSpace(facts.PrivateHost) || facts.Port is null
            ? null
            : $"http://{facts.PrivateHost}:{facts.Port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    private static string ProvenanceOf(ValueSource source) => source switch
    {
        ValueSource.Literal => "literal",
        ValueSource.Secret => "secret",
        ValueSource.Generated => "generated",
        ValueSource.System => "system",
        _ => "reference"
    };

    /// <summary>What one <c>name.FIELD</c> resolved to: a value (and, for origins, the list) or a reason it did not.</summary>
    private sealed record Answer(string? Value, IReadOnlyList<string>? List, string? Reason, bool CouldNotLook, bool Sensitive)
    {
        public bool Failed => Reason is not null;

        public static Answer Of(string value, bool sensitive = false) => new(value, null, null, false, sensitive);

        public static Answer NotThere(string reason) => new(null, null, reason, false, false);

        public static Answer Unknown(string reason) => new(null, null, reason, true, false);
    }

    private sealed class FactLookup
    {
        private readonly Dictionary<string, ServiceKind> _serviceKinds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _datastores = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ServiceFacts> _serviceFacts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DatastoreFacts> _datastoreFacts = new(StringComparer.Ordinal);

        public FactLookup(AppSpec spec, LiveFacts facts)
        {
            foreach (var service in spec.Services)
            {
                _serviceKinds.TryAdd(service.Name, service.Kind);
            }

            foreach (var datastore in spec.Datastores)
            {
                _datastores.Add(datastore.Name);
            }

            foreach (var fact in facts.Services ?? [])
            {
                _serviceFacts.TryAdd(fact.Name, fact);
            }

            foreach (var fact in facts.Datastores ?? [])
            {
                _datastoreFacts.TryAdd(fact.Name, fact);
            }
        }

        public ServiceFacts? KnownServiceFacts(string name) =>
            _serviceFacts.TryGetValue(name, out var facts) && facts.State == FactState.Known ? facts : null;

        public Answer Lookup(string name, string field)
        {
            if (_serviceKinds.TryGetValue(name, out var kind))
            {
                return _serviceFacts.TryGetValue(name, out var facts)
                    ? StateAnswer(name, facts.State, facts.Reason) ?? ServiceField(name, kind, facts, field)
                    : Answer.Unknown($"no live facts were read for {name}");
            }

            if (_datastores.Contains(name))
            {
                return _datastoreFacts.TryGetValue(name, out var facts)
                    ? StateAnswer(name, facts.State, facts.Reason) ?? DatastoreField(name, facts, field)
                    : Answer.Unknown($"no live facts were read for {name}");
            }

            return Answer.NotThere($"{name} is not part of this app");
        }

        private static Answer? StateAnswer(string name, FactState state, string? reason) => state switch
        {
            FactState.NotCreated => Answer.NotThere($"{name} has not been created yet"),
            FactState.CouldNotRead => Answer.Unknown(string.IsNullOrWhiteSpace(reason) ? $"{name} could not be read" : reason),
            _ => null
        };

        private static Answer ServiceField(string name, ServiceKind kind, ServiceFacts facts, string field)
        {
            var noPublicAddress = Answer.NotThere($"{name} has no public address");
            var noPrivateAddress = Answer.NotThere($"{name} has no private address");
            var noPort = Answer.NotThere($"{name} has no known port");
            switch (field)
            {
                case ReferenceFields.PublicUrl:
                    return ServiceKindValues.HasPublicDomain(kind) && Origin.Normalize(facts.PublicUrl) is { } url
                        ? Answer.Of(url)
                        : noPublicAddress;
                case ReferenceFields.PublicOrigins:
                {
                    if (!ServiceKindValues.HasPublicDomain(kind))
                    {
                        return noPublicAddress;
                    }

                    var origins = new[] { facts.PublicUrl }.Concat(facts.PublicOrigins ?? [])
                        .Select(Origin.Normalize)
                        .OfType<string>()
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    return origins.Count == 0
                        ? noPublicAddress
                        : new Answer(string.Join(",", origins), origins, null, false, false);
                }
                case ReferenceFields.PrivateHost:
                    return string.IsNullOrWhiteSpace(facts.PrivateHost) ? noPrivateAddress : Answer.Of(facts.PrivateHost);
                case ReferenceFields.Port:
                    return facts.Port is { } port ? Answer.Of(port.ToString(System.Globalization.CultureInfo.InvariantCulture)) : noPort;
                case ReferenceFields.PrivateUrl:
                    return string.IsNullOrWhiteSpace(facts.PrivateHost) ? noPrivateAddress
                        : facts.Port is null ? noPort
                        : Answer.Of(PrivateUrl(facts)!);
                default:
                    return Answer.NotThere($"{name} cannot be referenced for {field}");
            }
        }

        private static Answer DatastoreField(string name, DatastoreFacts facts, string field)
        {
            if (string.IsNullOrWhiteSpace(facts.InternalUrl))
            {
                // The datastore exists, so a missing address is a read that came back empty, not an absence.
                return Answer.Unknown($"{name} exists but its internal connection address could not be read");
            }

            var url = facts.InternalUrl;
            switch (field)
            {
                // The URL and the connection string carry the database password: secret wherever they land.
                case ReferenceFields.DatabaseUrl or ReferenceFields.RedisUrl:
                    return Answer.Of(url, sensitive: true);
                case ReferenceFields.ConnectionString:
                    return Answer.Of(ConnectionStringFormats.ToDotnet(url), sensitive: true);
                case ReferenceFields.Host or ReferenceFields.Port:
                {
                    // The reason never quotes the URL: it holds the password.
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                    {
                        return Answer.NotThere($"{name}'s connection address is not in a form DeployAI can read");
                    }

                    if (field == ReferenceFields.Host)
                    {
                        return Answer.Of(uri.Host);
                    }

                    var port = uri.Port > 0 ? uri.Port : DefaultPort(facts.Engine);
                    return Answer.Of(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                default:
                    return Answer.NotThere($"{name} cannot be referenced for {field}");
            }
        }

        private static int DefaultPort(DatastoreEngine engine) => engine switch
        {
            DatastoreEngine.Postgres => 5432,
            DatastoreEngine.Redis => 6379,
            DatastoreEngine.MySql or DatastoreEngine.MariaDb => 3306,
            DatastoreEngine.MongoDb => 27017,
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unknown datastore engine.")
        };
    }

    private static class Origin
    {
        /// <summary>
        /// scheme://host[:port] with no path and no trailing slash, scheme and host lowercase, the
        /// default port dropped. A bare host is taken as https. Null when it is not an http(s) URL.
        /// </summary>
        public static string? Normalize(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            var candidate = url.Trim();
            if (!candidate.Contains("://", StringComparison.Ordinal))
            {
                candidate = "https://" + candidate;
            }

            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrEmpty(uri.Host))
            {
                return null;
            }

            var origin = $"{uri.Scheme}://{uri.Host}";
            return uri.IsDefaultPort ? origin : $"{origin}:{uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        }
    }
}
