using System.Xml;
using System.Xml.Linq;

namespace DeployAI.Infrastructure.Detection.Java;

/// <summary>The <c>&lt;parent&gt;</c> of a pom.</summary>
/// <param name="GroupId">The parent's groupId.</param>
/// <param name="ArtifactId">The parent's artifactId.</param>
/// <param name="Version">The parent's version as written, which a module with none of its own inherits.</param>
/// <param name="RelativePath">
/// The <c>&lt;relativePath&gt;</c> as written: <c>null</c> when absent (Maven then looks at
/// <c>../pom.xml</c>), the empty string for <c>&lt;relativePath/&gt;</c>, which tells Maven to fetch the
/// parent from a repository and never look locally.
/// </param>
internal sealed record PomParent(string? GroupId, string? ArtifactId, string? RelativePath, string? Version = null);

/// <summary>One direct <c>&lt;dependency&gt;</c> of a pom.</summary>
internal sealed record PomDependency(string? GroupId, string ArtifactId);

/// <summary>
/// The parts of a <c>pom.xml</c> detection reads, from the project's own elements only: its artifactId,
/// never the parent's; its direct dependencies, never <c>dependencyManagement</c>'s, which only pins
/// versions.
/// </summary>
/// <remarks>
/// <see cref="Version"/> and <see cref="FinalName"/> are as written: a <c>${revision}</c> stays a property
/// reference, because what it resolves to is decided at build time, not in the repository (plan item 2.27).
/// </remarks>
internal sealed record PomFile(
    string? ArtifactId,
    string? Packaging,
    IReadOnlyList<string> Modules,
    PomParent? Parent,
    IReadOnlyDictionary<string, string> Properties,
    IReadOnlyList<PomDependency> Dependencies,
    IReadOnlyList<string> Plugins,
    string? Version = null,
    string? FinalName = null)
{
    /// <summary>The pom in <paramref name="text"/>; <c>null</c> when it is not XML with a <c>project</c> root.</summary>
    public static PomFile? Parse(string text)
    {
        XDocument document;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(text.TrimStart('﻿', ' ', '\t', '\r', '\n')), settings);
            document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }

        if (document.Root is not { } project || project.Name.LocalName != "project")
            return null;

        var parent = Child(project, "parent") is { } p
            ? new PomParent(Value(p, "groupId"), Value(p, "artifactId"), Child(p, "relativePath")?.Value.Trim(), Value(p, "version"))
            : null;

        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in Child(project, "properties")?.Elements() ?? [])
            properties[property.Name.LocalName] = property.Value.Trim();

        return new PomFile(
            Value(project, "artifactId"),
            Value(project, "packaging"),
            Children(Child(project, "modules"), "module").Select(m => m.Value.Trim()).Where(m => m.Length > 0).ToList(),
            parent,
            properties,
            Children(Child(project, "dependencies"), "dependency")
                .Select(d => (Group: Value(d, "groupId"), Artifact: Value(d, "artifactId")))
                .Where(d => d.Artifact is { Length: > 0 })
                .Select(d => new PomDependency(d.Group, d.Artifact!))
                .ToList(),
            Children(Child(Child(project, "build"), "plugins"), "plugin")
                .Select(pl => Value(pl, "artifactId"))
                .OfType<string>()
                .ToList(),
            Value(project, "version"),
            Child(project, "build") is { } build ? Value(build, "finalName") : null);
    }

    private static XElement? Child(XElement? element, string name) =>
        element?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static IEnumerable<XElement> Children(XElement? element, string name) =>
        element?.Elements().Where(e => e.Name.LocalName == name) ?? [];

    private static string? Value(XElement element, string name) =>
        Child(element, name)?.Value.Trim() is { Length: > 0 } value ? value : null;
}
