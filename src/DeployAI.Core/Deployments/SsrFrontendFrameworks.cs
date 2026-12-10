namespace DeployAI.Core.Deployments;

/// <summary>
/// Frontend frameworks that compile environment values into the built bundle instead of reading
/// them at runtime: Next.js inlines <c>NEXT_PUBLIC_*</c>, Vite <c>VITE_*</c>, Angular swaps its
/// environment files. Two consequences follow, and both are silent failures, which is why this
/// list is shared rather than restated per call site:
/// <list type="bullet">
/// <item>The values must be present when the build command runs, not just at runtime.</item>
/// <item>A cached build serves the previous values, so a config change needs a fresh build.</item>
/// </list>
/// </summary>
public static class SsrFrontendFrameworks
{
    private static readonly HashSet<string> Frameworks = new(StringComparer.OrdinalIgnoreCase)
    {
        "next", "nextjs", "nuxt", "sveltekit", "remix",
        "vite", "react", "vue", "svelte", "astro", "angular"
    };

    public static bool Inlines(string? framework) =>
        !string.IsNullOrWhiteSpace(framework) && Frameworks.Contains(framework.Trim());

    /// <summary>Frameworks whose build is a server that renders pages per request.</summary>
    private static readonly HashSet<string> ServerRendered = new(StringComparer.OrdinalIgnoreCase)
    {
        "next", "nextjs", "nuxt", "sveltekit", "remix"
    };

    /// <summary>
    /// Whether <paramref name="framework"/> renders pages on a server, as opposed to building files a
    /// static host serves. Not the same question as <see cref="Inlines"/>: Angular, Vite, React, Vue and
    /// Svelte inline their environment at build time and still produce only files. Treating the two as one
    /// labelled every Angular and Vite site a web service (plan item 3.43). Astro is either, and only a
    /// start command says it was built with a server adapter.
    /// </summary>
    public static bool RendersOnServer(string? framework, string? startCommand = null)
    {
        if (string.IsNullOrWhiteSpace(framework))
            return false;

        var name = framework.Trim();
        if (ServerRendered.Contains(name))
            return true;

        return string.Equals(name, "astro", StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(startCommand);
    }
}
