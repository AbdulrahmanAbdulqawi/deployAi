using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Which files a snapshot reads. Every manifest a detector could need is read in one batch at the
/// pinned commit; everything else is answered from the tree listing alone. A lockfile's presence is
/// what matters, never its (often megabyte-sized) text, and a vendored copy of some dependency's
/// <c>package.json</c> is not evidence about the user's app.
/// </summary>
public class ManifestSelectorTests
{
    private static PathIndex Index(params string[] files) =>
        new(files.Select(f => new PathEntry(f, PathEntryKind.File, 100)));

    [Theory]
    [InlineData("package.json")]
    [InlineData("pnpm-workspace.yaml")]
    [InlineData("lerna.json")]
    [InlineData("rush.json")]
    [InlineData("nx.json")]
    [InlineData("turbo.json")]
    [InlineData("project.json")]
    [InlineData("angular.json")]
    [InlineData(".yarnrc.yml")]
    [InlineData("bunfig.toml")]
    [InlineData(".nvmrc")]
    [InlineData(".node-version")]
    [InlineData("vite.config.js")]
    [InlineData("vite.config.ts")]
    [InlineData("vite.config.mjs")]
    [InlineData("vite.config.mts")]
    [InlineData("vite.config.cjs")]
    [InlineData("vite.config.cts")]
    [InlineData("next.config.mjs")]
    [InlineData("next.config.js")]
    [InlineData("nuxt.config.ts")]
    [InlineData("svelte.config.js")]
    [InlineData("astro.config.mjs")]
    [InlineData("Backend.sln")]
    [InlineData("Backend.slnx")]
    [InlineData("Api.csproj")]
    [InlineData("Lib.fsproj")]
    [InlineData("Directory.Build.props")]
    [InlineData("Directory.Packages.props")]
    [InlineData("global.json")]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Production.json")]
    [InlineData("pyproject.toml")]
    [InlineData("requirements.txt")]
    [InlineData("Pipfile")]
    [InlineData("manage.py")]
    [InlineData(".python-version")]
    [InlineData("go.mod")]
    [InlineData("go.work")]
    [InlineData("Cargo.toml")]
    [InlineData("composer.json")]
    [InlineData("Gemfile")]
    [InlineData(".ruby-version")]
    [InlineData("pom.xml")]
    [InlineData("build.gradle")]
    [InlineData("build.gradle.kts")]
    [InlineData("settings.gradle")]
    [InlineData("settings.gradle.kts")]
    [InlineData("mix.exs")]
    [InlineData("deno.json")]
    [InlineData("deno.jsonc")]
    [InlineData("Procfile")]
    [InlineData("Dockerfile")]
    [InlineData("Dockerfile.prod")]
    [InlineData("api.dockerfile")]
    [InlineData("docker-compose.yml")]
    [InlineData("docker-compose.yaml")]
    [InlineData("docker-compose.prod.yml")]
    [InlineData("compose.yml")]
    [InlineData("compose.yaml")]
    [InlineData("render.yaml")]
    [InlineData("railway.json")]
    [InlineData("railway.toml")]
    [InlineData("vercel.json")]
    [InlineData("netlify.toml")]
    [InlineData("nixpacks.toml")]
    [InlineData("railpack.json")]
    [InlineData("app.json")]
    [InlineData("deployat.json")]
    // File names match case-insensitively: a repository written on Windows or macOS spells them freely.
    [InlineData("DOCKERFILE")]
    [InlineData("dockerfile")]
    [InlineData("Api.CSPROJ")]
    [InlineData("Package.JSON")]
    public void Select_ReadsEveryManifestClassFile(string fileName)
    {
        var selection = ManifestSelector.Select(Index(fileName, "apps/web/" + fileName));

        Assert.Equal(new[] { fileName, "apps/web/" + fileName }, selection.Paths);
        Assert.Empty(selection.NotRead);
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("src/index.ts")]
    [InlineData("tsconfig.json")]
    [InlineData("appsettings.Development.json")]
    [InlineData("Program.cs")]
    [InlineData("vite.config.json")]
    [InlineData("compose.override.yml")]
    [InlineData("docker-compose.json")]
    [InlineData("mypackage.json")]
    public void Select_LeavesOtherFilesToTheIndex(string path)
    {
        var selection = ManifestSelector.Select(Index(path));

        Assert.Empty(selection.Paths);
        Assert.Empty(selection.NotRead);
    }

    [Theory]
    [InlineData("package-lock.json")]
    [InlineData("pnpm-lock.yaml")]
    [InlineData("yarn.lock")]
    [InlineData("bun.lock")]
    [InlineData("bun.lockb")]
    [InlineData("uv.lock")]
    [InlineData("poetry.lock")]
    [InlineData("Cargo.lock")]
    [InlineData("packages.lock.json")]
    public void Select_NeverReadsALockfile_ItsPresenceIsInTheIndex(string lockfile)
    {
        var index = Index(lockfile, "apps/api/" + lockfile, "package.json");

        var selection = ManifestSelector.Select(index);

        Assert.Equal(new[] { "package.json" }, selection.Paths);
        Assert.Empty(selection.NotRead);
        Assert.True(index.Contains(lockfile));
    }

    [Theory]
    [InlineData("node_modules/left-pad/package.json")]
    [InlineData("apps/web/node_modules/next/package.json")]
    [InlineData(".git/modules/x/package.json")]
    [InlineData("backend/src/Api/bin/Release/net8.0/appsettings.json")]
    [InlineData("backend/src/Api/obj/Api.csproj")]
    [InlineData("apps/web/dist/package.json")]
    [InlineData("vendor/laravel/framework/composer.json")]
    [InlineData("Api/Bin/appsettings.json")]
    public void Select_SkipsVendoredAndBuildOutputDirectories(string path)
    {
        var selection = ManifestSelector.Select(Index(path, "package.json"));

        Assert.Equal(new[] { "package.json" }, selection.Paths);
        Assert.Empty(selection.NotRead);
    }

    [Fact]
    public void Select_ADirectoryNamedLikeAnExcludedOne_IsOnlyExcludedAsAWholeSegment()
    {
        var selection = ManifestSelector.Select(Index("distribution/package.json", "binary-tools/package.json"));

        Assert.Equal(new[] { "binary-tools/package.json", "distribution/package.json" }, selection.Paths);
    }

    [Fact]
    public void Select_ManifestsOver256KB_AreNotRead_AndSaySo()
    {
        var index = new PathIndex(
        [
            new PathEntry("package.json", PathEntryKind.File, ManifestSelector.MaxFileSize),
            new PathEntry("apps/huge/package.json", PathEntryKind.File, ManifestSelector.MaxFileSize + 1),
            new PathEntry("apps/unknown/package.json", PathEntryKind.File, null),
        ]);

        var selection = ManifestSelector.Select(index);

        // A size the listing did not give is not a reason to skip the read.
        Assert.Equal(new[] { "package.json", "apps/unknown/package.json" }, selection.Paths);
        var notRead = Assert.Single(selection.NotRead);
        Assert.Equal("apps/huge/package.json", notRead.Path);
        Assert.Equal(UnreadableReason.TooLarge, notRead.Reason);
    }

    [Fact]
    public void Select_OrdersShallowPathsFirst()
    {
        var selection = ManifestSelector.Select(Index("apps/web/package.json", "package.json", "apps/package.json"));

        Assert.Equal(new[] { "package.json", "apps/package.json", "apps/web/package.json" }, selection.Paths);
    }

    [Fact]
    public void Select_PutsExamplesTemplatesFixturesTestsAndDocsLast()
    {
        var selection = ManifestSelector.Select(Index(
            "examples/basic/package.json",
            "templates/starter/package.json",
            "packages/core/fixtures/app/package.json",
            "tests/e2e/package.json",
            "test-apps/one/package.json",
            "docs/package.json",
            "apps/web/deep/nested/package.json",
            "package.json"));

        Assert.Equal(
            new[] { "package.json", "apps/web/deep/nested/package.json" },
            selection.Paths.Take(2));
        Assert.Equal(8, selection.Paths.Count);
    }

    [Fact]
    public void Select_OverTheReadBudget_RecordsTheRestAsBudgetExceeded_ExamplesFirstToGo()
    {
        var files = new List<string> { "package.json", "apps/web/package.json" };
        files.AddRange(Enumerable.Range(0, 5).Select(i => $"examples/e{i}/package.json"));

        var selection = ManifestSelector.Select(Index(files.ToArray()), readBudget: 4);

        Assert.Equal(4, selection.Paths.Count);
        Assert.Equal(new[] { "package.json", "apps/web/package.json" }, selection.Paths.Take(2));
        Assert.Equal(3, selection.NotRead.Count);
        Assert.All(selection.NotRead, u =>
        {
            Assert.Equal(UnreadableReason.ReadBudgetExceeded, u.Reason);
            Assert.StartsWith("examples/", u.Path);
        });
    }

    [Fact]
    public void Select_DefaultBudgetIs300Files()
    {
        var files = Enumerable.Range(0, 310).Select(i => $"packages/p{i:D3}/package.json").ToArray();

        var selection = ManifestSelector.Select(Index(files));

        Assert.Equal(300, selection.Paths.Count);
        Assert.Equal(10, selection.NotRead.Count);
        Assert.All(selection.NotRead, u => Assert.Equal(UnreadableReason.ReadBudgetExceeded, u.Reason));
    }

    [Fact]
    public void Select_IgnoresDirectoriesAndSubmodules()
    {
        var index = new PathIndex(
        [
            new PathEntry("package.json", PathEntryKind.Directory),
            new PathEntry("Dockerfile", PathEntryKind.Submodule),
            new PathEntry("app/package.json", PathEntryKind.File, 10),
        ]);

        var selection = ManifestSelector.Select(index);

        Assert.Equal(new[] { "app/package.json" }, selection.Paths);
    }
}
