using DeployAI.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Platform;

/// <summary>
/// Takes the operator's Coolify address and token out of a line a user reads (plan item 6.1).
/// </summary>
/// <remarks>
/// The deploy log persists exception messages as they are, and an <c>HttpRequestException</c> from the
/// operator's Coolify names its host and port ("No such host is known. (host:8443)"). Applied to every
/// deploy log line rather than at each catch: the three catches review found were not the only ones, and
/// a new catch should not have to remember.
/// </remarks>
public sealed class PlatformSecretRedactor
{
    private const string Replacement = "DeployAt's servers";
    private readonly string[] _secrets;

    public PlatformSecretRedactor(IOptions<PlatformOptions> options)
    {
        var platform = options.Value;
        if (!platform.Enabled)
        {
            _secrets = [];
            return;
        }

        var secrets = new List<string> { platform.CoolifyToken!.Trim(), platform.CoolifyUrl!.Trim().TrimEnd('/') };
        if (Uri.TryCreate(platform.CoolifyUrl!.Trim(), UriKind.Absolute, out var uri))
        {
            secrets.Add(uri.GetLeftPart(UriPartial.Authority));
            secrets.Add($"{uri.Host}:{uri.Port}");
            secrets.Add(uri.Host);
        }

        // Longest first, so the whole URL goes before the host inside it is replaced on its own.
        _secrets = secrets.Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(s => s.Length).ToArray();
    }

    public string Redact(string line)
    {
        foreach (var secret in _secrets)
        {
            line = line.Replace(secret, Replacement, StringComparison.OrdinalIgnoreCase);
        }

        return line;
    }
}
