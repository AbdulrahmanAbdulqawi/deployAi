using System.Text.Json;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Reads the answer to Coolify's <c>GET /api/v1/version</c> and names the versions DeployAt gates
/// features on (docs/research/coolify-api.md: "check the instance version first").
/// </summary>
/// <remarks>
/// Anything that is not recognisably a version is <c>false</c>, never a best guess: guessing high
/// sends a field an older instance rejects, guessing low withholds one a newer instance would take,
/// and either way the caller would report a confident answer it never had.
/// </remarks>
internal static class CoolifyVersion
{
    /// <summary><c>dockerfile_target_build</c> (Docker's <c>--target</c>) arrived in v4.6.</summary>
    public static readonly Version DockerfileTargetBuild = new(4, 6, 0);

    /// <summary><c>GET applications/{uuid}/rollback-images</c> and <c>POST applications/{uuid}/rollback</c> arrived in v4.3.</summary>
    public static readonly Version Rollback = new(4, 3, 0);

    /// <summary>
    /// <c>POST deploy</c>'s <c>cancel_previous</c> (<c>none|queued|building</c>) arrived in v4.7.0: present in
    /// <c>app/Http/Controllers/Api/DeployController.php</c> at tag <c>v4.7.0</c>, absent at <c>v4.6.0</c>.
    /// </summary>
    public static readonly Version CancelPreviousDeployments = new(4, 7, 0);

    /// <summary>
    /// The application field <c>include_network_hosts_in_build</c> arrived in v4.7
    /// (docs/research/coolify-api.md §2.1, from the controller's <c>$allowedFields</c>); an older
    /// instance answers 422 "This field is not allowed" to it.
    /// </summary>
    public static readonly Version BuildNetworkHostsSetting = new(4, 7, 0);

    /// <summary>
    /// Accepts a plain-text body or a JSON string, an optional leading <c>v</c>, and a pre-release
    /// suffix (<c>4.0.0-beta.420</c> reads as 4.0.0).
    /// </summary>
    public static bool TryParse(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.StartsWith('"'))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                text = document.RootElement.GetString()?.Trim();
            }
            catch (JsonException)
            {
                return false;
            }

            if (string.IsNullOrEmpty(text))
            {
                return false;
            }
        }

        if (text[0] is 'v' or 'V')
        {
            text = text[1..];
        }

        var suffix = text.IndexOfAny(['-', '+']);
        if (suffix >= 0)
        {
            text = text[..suffix];
        }

        var parts = text.Split('.');
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || !parts[i].All(char.IsAsciiDigit) ||
                !int.TryParse(parts[i], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out numbers[i]))
            {
                return false;
            }
        }

        version = new Version(numbers[0], numbers[1], numbers[2]);
        return true;
    }
}
