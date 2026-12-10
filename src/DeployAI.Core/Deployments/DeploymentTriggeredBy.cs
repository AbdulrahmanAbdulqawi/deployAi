namespace DeployAI.Core.Deployments;

/// <summary>Who/what started a deployment - a user action, an inbound GitHub push webhook (auto-deploy), or a rollback to an earlier release.</summary>
public enum DeploymentTriggeredBy
{
    User,
    Webhook,

    /// <summary>
    /// A deployment that restores an earlier release rather than shipping new code. Stored as itself so
    /// it is never read back as an ordinary user deploy of the commit it restored.
    /// </summary>
    Rollback
}

/// <summary>String constants and conversions for <see cref="DeploymentTriggeredBy"/> values as stored on a deployment.</summary>
public static class DeploymentTriggeredByValues
{
    public const string User = "user";
    public const string Webhook = "webhook";
    public const string Rollback = "rollback";

    /// <summary>Converts a <see cref="DeploymentTriggeredBy"/> enum value to its stored string.</summary>
    public static string ToApiValue(DeploymentTriggeredBy triggeredBy) =>
        triggeredBy switch
        {
            DeploymentTriggeredBy.User => User,
            DeploymentTriggeredBy.Webhook => Webhook,
            DeploymentTriggeredBy.Rollback => Rollback,
            _ => User
        };

    /// <summary>Parses a stored string back into the <see cref="DeploymentTriggeredBy"/> enum, defaulting to <see cref="DeploymentTriggeredBy.User"/>.</summary>
    public static DeploymentTriggeredBy FromApiValue(string? value)
    {
        if (string.Equals(value, Webhook, StringComparison.OrdinalIgnoreCase))
        {
            return DeploymentTriggeredBy.Webhook;
        }

        if (string.Equals(value, Rollback, StringComparison.OrdinalIgnoreCase))
        {
            return DeploymentTriggeredBy.Rollback;
        }

        return DeploymentTriggeredBy.User;
    }
}
