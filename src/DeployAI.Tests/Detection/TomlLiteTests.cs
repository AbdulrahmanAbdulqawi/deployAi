using DeployAI.Infrastructure.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// The TOML subset the Python detectors read (plan item 1.37). Before it, <c>ManifestFallback</c> read
/// a <c>pyproject.toml</c> one line at a time for its name, which is enough for a name and nothing
/// else: a dependency list spread over several lines, or <c>core = { workspace = true }</c>, reads as
/// nothing at all. Malformed input is null, never an exception and never a half-read table that reads
/// as "declares nothing".
/// </summary>
public class TomlLiteTests
{
    [Fact]
    public void ReadsTables_DottedHeaders_Strings_AndMultiLineArrays_SkippingComments()
    {
        var doc = TomlLite.Parse("""
            # A uv workspace root.
            [project]
            name = "acme"   # trailing comment
            requires-python = ">=3.11"
            dependencies = [
                "fastapi>=0.110",  # the web framework
                'uvicorn[standard]',
                "core",
            ]

            [tool.uv.workspace]
            members = ["packages/*"]
            exclude = ["packages/legacy"]

            [tool.uv.sources]
            core = { workspace = true }
            other = { path = "../other", editable = false }
            """);

        Assert.NotNull(doc);
        var project = doc!.Table("project")!;
        Assert.Equal("acme", project.String("name"));
        Assert.Equal(">=3.11", project.String("requires-python"));
        Assert.Equal(["fastapi>=0.110", "uvicorn[standard]", "core"], project.StringArray("dependencies"));

        var workspace = doc.Table("tool.uv.workspace")!;
        Assert.Equal(["packages/*"], workspace.StringArray("members"));
        Assert.Equal(["packages/legacy"], workspace.StringArray("exclude"));

        var sources = doc.Table("tool.uv.sources")!;
        Assert.True(sources.Table("core")!.Bool("workspace"));
        Assert.Equal("../other", sources.Table("other")!.String("path"));
        Assert.False(sources.Table("other")!.Bool("editable"));
        Assert.Equal(["core", "other"], sources.Keys);
    }

    [Fact]
    public void ReadsDottedKeys_QuotedKeys_NumbersAndArraysOfTables()
    {
        var doc = TomlLite.Parse("""
            [tool.poetry]
            name = "svc"
            version = "0.1.0"

            [tool.poetry.dependencies]
            python = "^3.11"
            flask = { version = "^3.0", extras = ["async"] }
            "zope.interface" = "6"

            [[tool.poetry.source]]
            name = "private"
            priority = 1

            [[tool.poetry.source]]
            name = "pypi"

            [tool.ruff]
            line-length = 120
            lint.select = ["E", "F"]
            """);

        Assert.NotNull(doc);
        var deps = doc!.Table("tool.poetry.dependencies")!;
        Assert.Equal(["python", "flask", "zope.interface"], deps.Keys);
        Assert.Equal("^3.0", deps.Table("flask")!.String("version"));
        Assert.Equal(["async"], deps.Table("flask")!.StringArray("extras"));

        var sources = doc.Table("tool.poetry")!.TableArray("source")!;
        Assert.Equal(["private", "pypi"], sources.Select(s => s.String("name")));
        Assert.Equal(new TomlRaw("1"), sources[0].Get("priority"));

        Assert.Equal(["E", "F"], doc.Table("tool.ruff.lint")!.StringArray("select"));
        Assert.Equal(new TomlRaw("120"), doc.Table("tool.ruff")!.Get("line-length"));
    }

    [Fact]
    public void ReadsMultiLineAndEscapedStrings()
    {
        var doc = TomlLite.Parse("[project]\n"
                                 + "description = \"\"\"\nA \"quoted\" service.\nTwo lines.\"\"\"\n"
                                 + "readme = '''\nC:\\raw\\path'''\n"
                                 + "license = \"MIT \\u00e9\\t\"\n"
                                 + "authors = []\n");

        Assert.NotNull(doc);
        var project = doc!.Table("project")!;
        Assert.Equal("A \"quoted\" service.\nTwo lines.", project.String("description"));
        Assert.Equal("C:\\raw\\path", project.String("readme"));
        Assert.Equal("MIT \u00e9\t", project.String("license"));
        Assert.Equal([], project.StringArray("authors"));
    }

    [Fact]
    public void AMixedArray_IsNotAStringArray_ButStillParses()
    {
        var doc = TomlLite.Parse("ports = [8000, \"8001\"]\n");

        Assert.NotNull(doc);
        Assert.Null(doc!.StringArray("ports"));
        Assert.NotNull(doc.Get("ports"));
    }

    [Fact]
    public void AnEmptyDocument_IsAnEmptyTable()
    {
        var doc = TomlLite.Parse("# nothing here\n\n");

        Assert.NotNull(doc);
        Assert.Empty(doc!.Keys);
    }

    [Theory]
    [InlineData("[project\nname = \"x\"\n")]
    [InlineData("name = \"unterminated\n")]
    [InlineData("dependencies = [\"a\", \"b\"\n")]
    [InlineData("name = \"a\"\nname = \"b\"\n")]
    [InlineData("[project]\n[project]\n")]
    [InlineData("name \"x\"\n")]
    [InlineData("x = { a = 1\n")]
    [InlineData("name = \"a\" trailing\n")]
    [InlineData("<<<<<<< HEAD\n")]
    public void MalformedInput_IsNull_NeverAnException(string text)
    {
        Assert.Null(TomlLite.Parse(text));
    }

    [Fact]
    public void Null_IsNull()
    {
        Assert.Null(TomlLite.Parse(null));
    }
}
