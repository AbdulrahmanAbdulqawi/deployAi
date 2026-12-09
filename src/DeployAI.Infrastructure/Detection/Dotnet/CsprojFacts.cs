using System.Xml;
using System.Xml.Linq;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Dotnet;

/// <summary>What a .NET project is, from its SDK, <c>OutputType</c> and test markers.</summary>
public enum DotnetProjectType
{
    /// <summary><c>Microsoft.NET.Sdk.Web</c>: an ASP.NET Core server.</summary>
    Web,

    /// <summary><c>Microsoft.NET.Sdk.Worker</c>: a long-running process with no HTTP port.</summary>
    Worker,

    /// <summary>
    /// <c>Microsoft.NET.Sdk.BlazorWebAssembly</c>: a website whose output is static files, not a server
    /// (fixture 36).
    /// </summary>
    BlazorWasm,

    /// <summary>The plain SDK with <c>OutputType</c> Exe: a console tool, never the server (fixture 37).</summary>
    Console,

    /// <summary>A class library other projects reference.</summary>
    Library,

    /// <summary>A test project.</summary>
    Test,
}

/// <summary>One <c>ProjectReference</c>, as written and as a repository path.</summary>
/// <param name="Include">The <c>Include</c> attribute exactly as the project file writes it.</param>
/// <param name="Path">
/// The referenced project file in <see cref="RepositoryPath"/> form, or null when the reference
/// cannot be named as one: it leaves the repository, or depends on a property such as
/// <c>$(SolutionDir)</c> whose value is not in the file.
/// </param>
public sealed record DotnetProjectReference(string Include, string? Path);

/// <summary>What one <c>.csproj</c> or <c>.fsproj</c> says about itself.</summary>
/// <param name="Path">The project file, in <see cref="RepositoryPath"/> form.</param>
/// <param name="Sdk">The SDK that decides the project's type, without a version (<c>Microsoft.NET.Sdk.Web</c>).</param>
/// <param name="OutputType">The <c>OutputType</c> property, when set.</param>
/// <param name="IsTestProject">
/// An explicit <c>IsTestProject</c> when the file sets one; otherwise whether it references a test
/// framework or uses the MSTest SDK.
/// </param>
/// <param name="TestPackages">The test-framework packages it references.</param>
/// <param name="ProjectReferences">Every <c>ProjectReference</c>, in file order.</param>
/// <param name="AssemblyName">The assembly it builds: <c>AssemblyName</c>, else the file name.</param>
/// <param name="TargetFrameworks">From <c>TargetFramework</c> or <c>TargetFrameworks</c>.</param>
/// <param name="SpaRoot">The <c>SpaRoot</c> property as written (<c>ClientApp\</c>), when set.</param>
/// <param name="PackageReferences">Every <c>PackageReference</c> it names, in file order.</param>
/// <remarks>
/// The type comes from what the file declares, never from a folder or file name. D6 in
/// <c>docs/research/deployat-current-detection.md</c>: a directory holding <c>App.Tests.csproj</c> and
/// <c>App.csproj</c> had the test project deployed as the server, because it sorted first.
/// </remarks>
public sealed record CsprojFacts(
    string Path,
    string? Sdk,
    string? OutputType,
    bool IsTestProject,
    IReadOnlyList<string> TestPackages,
    IReadOnlyList<DotnetProjectReference> ProjectReferences,
    string AssemblyName,
    IReadOnlyList<string> TargetFrameworks,
    string? SpaRoot = null,
    IReadOnlyList<string>? PackageReferences = null)
{
    private const string WebSdk = "Microsoft.NET.Sdk.Web";
    private const string WorkerSdk = "Microsoft.NET.Sdk.Worker";
    private const string BlazorWasmSdk = "Microsoft.NET.Sdk.BlazorWebAssembly";
    private const string MsTestSdk = "MSTest.Sdk";

    /// <summary>SDKs that decide the type on their own, most specific first.</summary>
    private static readonly string[] TypedSdks = [MsTestSdk, BlazorWasmSdk, WorkerSdk, WebSdk];

    private static readonly HashSet<string> TestFrameworkPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.NET.Test.Sdk", "xunit", "xunit.v3", "nunit", "MSTest.TestFramework", "MSTest",
    };

    /// <summary>The project's type: test markers first, then SDK, then <c>OutputType</c>.</summary>
    public DotnetProjectType ProjectType
    {
        get
        {
            // Before the SDK: an integration-test project on the Web SDK is a test, not a second server.
            if (IsTestProject)
                return DotnetProjectType.Test;
            if (SdkIs(WebSdk))
                return DotnetProjectType.Web;
            if (SdkIs(WorkerSdk))
                return DotnetProjectType.Worker;
            if (SdkIs(BlazorWasmSdk))
                return DotnetProjectType.BlazorWasm;
            if (OutputType is { } output
                && (output.Equals("Exe", StringComparison.OrdinalIgnoreCase) || output.Equals("WinExe", StringComparison.OrdinalIgnoreCase)))
                return DotnetProjectType.Console;
            return DotnetProjectType.Library;
        }
    }

    /// <summary>The <see cref="UnitKind"/> for <see cref="ProjectType"/>.</summary>
    public UnitKind Kind => ProjectType switch
    {
        DotnetProjectType.Test => UnitKind.Test,
        DotnetProjectType.Library => UnitKind.Library,
        _ => UnitKind.Application,
    };

    /// <summary>Whether <paramref name="path"/> is a C# or F# project file.</summary>
    public static bool IsProjectFile(string path) =>
        path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads <paramref name="text"/>, the project file at <paramref name="path"/>. Null when it is not a
    /// well-formed MSBuild project: a file that could not be parsed says nothing, and must not be read
    /// as a library with no references.
    /// </summary>
    public static CsprojFacts? Parse(string path, string text)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(text);
        var projectPath = RepositoryPath.Normalize(path) ?? path;

        XDocument doc;
        try
        {
            doc = XDocument.Parse(text);
        }
        catch (XmlException)
        {
            return null;
        }

        if (doc.Root is not { } root || root.Name.LocalName != "Project")
            return null;

        var fileName = System.IO.Path.GetFileNameWithoutExtension(RepositoryPath.FileName(projectPath));
        var directory = RepositoryPath.Parent(projectPath) ?? RepositoryPath.Root;

        var sdks = Sdks(root).ToList();
        var sdk = TypedSdks.FirstOrDefault(t => sdks.Contains(t, StringComparer.OrdinalIgnoreCase)) ?? sdks.FirstOrDefault();

        var packages = Items(root, "PackageReference").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var testPackages = packages
            .Where(TestFrameworkPackages.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var isTest = bool.TryParse(Property(root, "IsTestProject"), out var explicitTest)
            ? explicitTest
            : testPackages.Count > 0 || sdks.Contains(MsTestSdk, StringComparer.OrdinalIgnoreCase);

        var references = Items(root, "ProjectReference")
            .Select(include => new DotnetProjectReference(include, ResolveReference(directory, include)))
            .ToList();

        var assemblyName = Property(root, "AssemblyName")?.Replace("$(MSBuildProjectName)", fileName, StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(assemblyName) || assemblyName.Contains("$(", StringComparison.Ordinal))
            assemblyName = fileName;

        var frameworks = (Property(root, "TargetFrameworks") ?? Property(root, "TargetFramework") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        return new CsprojFacts(projectPath, sdk, Property(root, "OutputType"), isTest, testPackages, references, assemblyName, frameworks,
            Property(root, "SpaRoot"), packages);
    }

    private bool SdkIs(string name) => string.Equals(Sdk, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>A reference resolved only when it names a project file; a glob or property is no path.</summary>
    private static string? ResolveReference(string directory, string include)
    {
        var resolved = MsBuildPath.Resolve(directory, include);
        return resolved is not null && !resolved.Contains('*') ? resolved : null;
    }

    /// <summary>
    /// Every SDK the project names: <c>Project Sdk="A;B/1.0"</c>, <c>&lt;Sdk Name="…"/&gt;</c>, and
    /// <c>&lt;Import Sdk="…"/&gt;</c>, without versions.
    /// </summary>
    private static IEnumerable<string> Sdks(XElement root)
    {
        var declared = new List<string?> { (string?)root.Attribute("Sdk") };
        declared.AddRange(root.Elements().Where(e => e.Name.LocalName == "Sdk").Select(e => (string?)e.Attribute("Name")));
        declared.AddRange(root.Elements().Where(e => e.Name.LocalName == "Import").Select(e => (string?)e.Attribute("Sdk")));

        return declared
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .SelectMany(s => s!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(s => s.Split('/')[0].Trim())
            .Where(s => s.Length > 0);
    }

    /// <summary>
    /// The last value MSBuild would see for a property: unconditioned definitions win, since a
    /// conditioned one (<c>'$(Configuration)' == 'Debug'</c>) may not apply to the build that deploys.
    /// </summary>
    private static string? Property(XElement root, string name)
    {
        var definitions = root.Elements()
            .Where(g => g.Name.LocalName == "PropertyGroup")
            .SelectMany(g => g.Elements().Where(e => e.Name.LocalName == name).Select(e => (Element: e, Group: g)))
            .ToList();
        var chosen = definitions.LastOrDefault(d => d.Element.Attribute("Condition") is null && d.Group.Attribute("Condition") is null);
        var value = (chosen.Element ?? definitions.LastOrDefault().Element)?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>The <c>Include</c> of every item of <paramref name="itemType"/> in any item group.</summary>
    private static IEnumerable<string> Items(XElement root, string itemType) =>
        root.Elements()
            .Where(g => g.Name.LocalName == "ItemGroup")
            .SelectMany(g => g.Elements().Where(e => e.Name.LocalName == itemType))
            .Select(e => ((string?)e.Attribute("Include"))?.Trim())
            .Where(i => !string.IsNullOrEmpty(i))
            .Select(i => i!);
}
