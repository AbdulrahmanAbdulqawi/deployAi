namespace DeployAI.Api.Services.Detection;

/// <summary>
/// The dependency lists outside .NET where an app names its database driver. The FastAPI and Go test
/// apps (2026-12-15) each read <c>DATABASE_URL</c> and named PostgreSQL only here (psycopg, pgx); with
/// nothing reading these files the plan offered no database, and both deployed into a crash on their
/// first connection. The plan and the deploy-time scan read the same list, so they give one answer.
/// </summary>
internal static class DependencyManifestEvidence
{
    public static readonly IReadOnlyList<string> FileNames =
    [
        "requirements.txt",
        "pyproject.toml",
        "Pipfile",
        "go.mod",
        "package.json",
        "composer.json",
        "Gemfile",
    ];

    public static async Task<IReadOnlyList<string>> ReadAsync(Func<string, Task<string?>> read)
    {
        var contents = new List<string>();
        foreach (var name in FileNames)
        {
            if (await read(name) is { Length: > 0 } content)
                contents.Add(content);
        }

        return contents;
    }
}
