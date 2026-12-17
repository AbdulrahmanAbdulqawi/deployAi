using DeployAI.Core.Providers;

namespace DeployAI.Api.Services;

/// <summary>
/// Which Coolify server and GitHub App a new app takes without asking (plan item 4.24, D-N): DeployAt
/// asks only what it cannot know, and once. Null means the wizard must ask.
/// </summary>
public static class CoolifyDefaultChoices
{
    /// <summary>The only server; else the one remembered on the connection while Coolify still lists it.</summary>
    public static string? Server(IReadOnlyList<CoolifyInfrastructureResource> servers, string? remembered)
    {
        if (servers.Count == 1)
        {
            return servers[0].Id;
        }

        return Listed(servers, remembered);
    }

    /// <summary>
    /// The remembered app while it can read the repository (or nothing said it cannot); else the only app
    /// whose installation can read it; else the only app.
    /// </summary>
    /// <param name="readable">The apps that can read the repository, or null when that could not be told.</param>
    public static string? GithubApp(
        IReadOnlyList<CoolifyInfrastructureResource> githubApps,
        IReadOnlyList<string>? readable,
        string? remembered)
    {
        if (githubApps.Count == 1)
        {
            return githubApps[0].Id;
        }

        var rememberedApp = Listed(githubApps, remembered);
        if (rememberedApp is not null && (readable is null || readable.Contains(rememberedApp, StringComparer.Ordinal)))
        {
            return rememberedApp;
        }

        if (readable is { Count: 1 } && Listed(githubApps, readable[0]) is { } onlyReader)
        {
            return onlyReader;
        }

        return null;
    }

    private static string? Listed(IReadOnlyList<CoolifyInfrastructureResource> resources, string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : resources.FirstOrDefault(resource => resource.Id == id)?.Id;
}
