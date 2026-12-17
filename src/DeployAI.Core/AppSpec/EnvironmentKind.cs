namespace DeployAI.Core.AppSpec;

/// <summary>
/// The kind of environment an <see cref="AppSpec"/> describes (doc 14 §2.2). Only
/// <see cref="Production"/> is built in Phase 3; staging and preview arrive with later phases.
/// </summary>
public enum EnvironmentKind
{
    /// <summary>The environment users reach.</summary>
    Production,

    /// <summary>A long-lived pre-production environment.</summary>
    Staging,

    /// <summary>A short-lived environment for one pull request.</summary>
    Preview
}

/// <summary>The persisted and wire string values of <see cref="EnvironmentKind"/>.</summary>
public static class EnvironmentKindValues
{
    public const string Production = "production";
    public const string Staging = "staging";
    public const string Preview = "preview";

    /// <summary>Converts an <see cref="EnvironmentKind"/> to its stored string value.</summary>
    public static string ToValue(EnvironmentKind kind) => kind switch
    {
        EnvironmentKind.Production => Production,
        EnvironmentKind.Staging => Staging,
        EnvironmentKind.Preview => Preview,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown environment kind.")
    };

    /// <summary>Parses a stored environment kind value, case-insensitively.</summary>
    public static bool TryParse(string? value, out EnvironmentKind kind)
    {
        foreach (var candidate in Enum.GetValues<EnvironmentKind>())
        {
            if (string.Equals(value, ToValue(candidate), StringComparison.OrdinalIgnoreCase))
            {
                kind = candidate;
                return true;
            }
        }

        kind = default;
        return false;
    }
}
