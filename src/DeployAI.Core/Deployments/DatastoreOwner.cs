namespace DeployAI.Core.Deployments;

/// <summary>
/// Which deployable owns an app's data: the one its databases are placed beside, whose settings carry
/// their connection strings, and whose code is read for what it needs. A server, or a compose app (it
/// holds the API); failing both, a website that renders on a server, because then that website is the
/// app's server. A Next.js app with its own API routes and Prisma (2026-12-15) was one website target,
/// and every datastore path asked only for "the server", so nothing it needed would have been created.
/// </summary>
/// <remarks>
/// A server-rendered website beside a real server never owns the data: in a split app the Next.js front
/// end calls the API, and handing it the database too would wire two writers to one schema.
/// </remarks>
public static class DatastoreOwner
{
    /// <summary>Whether <paramref name="config"/> is a server or a compose app: always an owner.</summary>
    public static bool RunsTheApi(DeployTargetConfig config) =>
        config.IsDeployableTarget &&
        (DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Server) || config.IsComposeTarget);

    /// <summary>Whether <paramref name="config"/> is a website that renders pages on a server process.</summary>
    public static bool IsServerRenderedSite(DeployTargetConfig config) =>
        config.IsDeployableTarget &&
        !config.IsComposeTarget &&
        DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Website) &&
        SsrFrontendFrameworks.RendersOnServer(config.Framework, config.StartCommand);

    /// <summary>The owner among <paramref name="items"/>, or null when nothing there runs server code.</summary>
    public static T? Pick<T>(IEnumerable<T> items, Func<T, DeployTargetConfig> config)
    {
        var list = items as IReadOnlyList<T> ?? items.ToList();
        foreach (var item in list)
        {
            if (RunsTheApi(config(item)))
                return item;
        }

        foreach (var item in list)
        {
            if (IsServerRenderedSite(config(item)))
                return item;
        }

        return default;
    }
}
