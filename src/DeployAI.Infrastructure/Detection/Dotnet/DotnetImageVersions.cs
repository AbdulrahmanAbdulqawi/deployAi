using System.Text.Json;
using System.Text.RegularExpressions;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Dotnet;

/// <summary>
/// The .NET versions a generated image is built and run on, and the sentence that says where they came
/// from.
/// </summary>
/// <param name="SdkMajor">The major of the <c>dotnet/sdk</c> build image.</param>
/// <param name="RuntimeMajor">The major of the <c>dotnet/aspnet</c> runtime image, and of <c>dotnet-ef</c>.</param>
/// <param name="Known">False when nothing declared a version and <see cref="DotnetImageVersions.DefaultMajor"/> was used.</param>
/// <param name="Line">One plain sentence for the deploy log.</param>
/// <param name="WorthSaying">
/// False when the project file itself states the framework and nothing pins a different SDK: the image
/// then says nothing the project does not, and repeating it on every deploy is noise.
/// </param>
public sealed record DotnetImageVersion(int SdkMajor, int RuntimeMajor, bool Known, string Line, bool WorthSaying = true);

/// <summary>
/// Which .NET a project builds for, read the way MSBuild and the <c>dotnet</c> host read it: the project
/// file's <c>TargetFramework</c>, else the nearest <c>Directory.Build.props</c> above it, and the SDK that
/// <c>global.json</c> at the build context pins.
/// </summary>
/// <remarks>
/// Applyat's first deploy (2026-12-10): <c>net10.0</c> lived in <c>Directory.Build.props</c>, both
/// Dockerfile generators read only the project file and fell back to .NET 8 without a word, and the build
/// failed with "Requested SDK version: 10.0.102 … Installed SDKs:" — on the first deploy and on every
/// per-deploy regeneration after it. A shared props file is the normal shape of a solution with several
/// projects, so every such app would have hit it.
/// </remarks>
public static class DotnetImageVersions
{
    /// <summary>Used only when nothing in the repository declares a version, and then said so.</summary>
    public const int DefaultMajor = 8;

    private static readonly Regex SingleFramework = new(
        @"<TargetFramework>\s*([^<]*?)\s*</TargetFramework>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ManyFrameworks = new(
        @"<TargetFrameworks>\s*([^<]*?)\s*</TargetFrameworks>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Moniker = new(@"^net(\d+)\.\d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Resolves the versions for the project at <paramref name="manifestPath"/>, built with
    /// <paramref name="buildRoot"/> as the Docker build context.
    /// </summary>
    public static DotnetImageVersion Resolve(RepositorySnapshot snapshot, string manifestPath, string? buildRoot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var framework = TargetFramework(snapshot, manifestPath);
        var sdk = GlobalJsonSdk(snapshot, buildRoot);

        if (framework.Major is null && sdk.Major is null)
        {
            var why = string.Join(" ", new[] { framework.Detail, sdk.Detail }.Where(d => d is not null));
            return new DotnetImageVersion(
                DefaultMajor, DefaultMajor, Known: false,
                $"DeployAt could not tell which .NET this app targets, so the image uses .NET {DefaultMajor}. {why}".TrimEnd());
        }

        var runtime = framework.Major ?? sdk.Major!.Value;
        var sdkMajor = Math.Max(runtime, sdk.Major ?? runtime);

        var line = framework.Major is { } f
            ? $"The image uses .NET {f}, from {framework.Source}."
            : $"The image uses .NET {runtime}, from the SDK {sdk.Source} pins; no TargetFramework was found. {framework.Detail}".TrimEnd();
        if (sdk.Major is { } s && s != runtime)
        {
            line += $" It builds with the .NET {s} SDK that {sdk.Source} pins.";
        }

        var plain = framework.Major is not null
                    && string.Equals(framework.Source, RepositoryPath.Normalize(manifestPath), StringComparison.Ordinal)
                    && sdkMajor == runtime;
        return new DotnetImageVersion(sdkMajor, runtime, Known: true, line, WorthSaying: !plain);
    }

    /// <summary>The highest <c>netN.M</c> major an MSBuild file declares, or <c>null</c>.</summary>
    public static int? FrameworkMajor(string? msbuildText)
    {
        if (string.IsNullOrWhiteSpace(msbuildText))
            return null;

        var declared = SingleFramework.Match(msbuildText) is { Success: true } one
            ? one.Groups[1].Value
            : ManyFrameworks.Match(msbuildText) is { Success: true } many ? many.Groups[1].Value : null;
        if (declared is null)
            return null;

        return declared.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(m => Moniker.Match(m))
            .Where(m => m.Success && int.TryParse(m.Groups[1].Value, out _))
            .Select(m => (int?)int.Parse(m.Groups[1].Value))
            .Max();
    }

    /// <summary>A version and the file that declared it, or why none was found.</summary>
    public sealed record Found(int? Major, string? Source, string? Detail);

    /// <summary>
    /// The framework major <paramref name="manifestPath"/> builds for: its own <c>TargetFramework</c>, else
    /// the one it inherits from <c>Directory.Build.props</c>, naming the file.
    /// </summary>
    public static Found TargetFrameworkOf(RepositorySnapshot snapshot, string manifestPath) =>
        TargetFramework(snapshot, manifestPath);

    /// <summary>
    /// The project file first, then <c>Directory.Build.props</c> walking up. MSBuild imports only the
    /// nearest one; a parent is read only when that one imports it (the documented
    /// <c>GetPathOfFileAbove</c> pattern).
    /// </summary>
    private static Found TargetFramework(RepositorySnapshot snapshot, string manifestPath)
    {
        var path = RepositoryPath.Normalize(manifestPath);
        if (path is null || !snapshot.TryReadText(path, out var project))
            return new Found(null, null, $"{manifestPath} could not be read.");

        if (FrameworkMajor(project) is { } own)
            return new Found(own, path, null);

        for (var dir = RepositoryPath.Parent(path); dir is not null; dir = RepositoryPath.Parent(dir))
        {
            var props = RepositoryPath.Combine(dir, "Directory.Build.props")!;
            switch (snapshot.Lookup(props))
            {
                case PathState.Absent or PathState.Directory:
                    if (dir.Length == 0)
                        return new Found(null, null, $"{path} sets no TargetFramework and no Directory.Build.props above it does.");
                    continue;
                case PathState.FileRead:
                    break;
                default:
                    return new Found(null, null, $"{props} could not be read ({snapshot.Lookup(props)}).");
            }

            snapshot.TryReadText(props, out var text);
            if (FrameworkMajor(text) is { } major)
                return new Found(major, props, null);

            var importsParent = text.Contains("GetPathOfFileAbove", StringComparison.OrdinalIgnoreCase)
                                && text.Contains("Directory.Build.props", StringComparison.OrdinalIgnoreCase);
            if (!importsParent || dir.Length == 0)
                return new Found(null, null, $"Neither {path} nor {props} sets a TargetFramework DeployAt can read.");
        }

        return new Found(null, null, $"{path} sets no TargetFramework.");
    }

    /// <summary>
    /// <c>global.json</c> at the build context: the build runs <c>dotnet publish</c> there, and the host
    /// looks no further up than the files <c>COPY . .</c> brought in.
    /// </summary>
    private static Found GlobalJsonSdk(RepositorySnapshot snapshot, string? buildRoot)
    {
        var path = RepositoryPath.Combine(RepositoryPath.Normalize(buildRoot) ?? RepositoryPath.Root, "global.json")!;
        if (!snapshot.TryReadText(path, out var text))
        {
            return snapshot.Lookup(path) is PathState.Absent
                ? new Found(null, null, null)
                : new Found(null, null, $"{path} could not be read ({snapshot.Lookup(path)}).");
        }

        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("sdk", out var sdk)
                && sdk.ValueKind == JsonValueKind.Object
                && sdk.TryGetProperty("version", out var version)
                && version.ValueKind == JsonValueKind.String
                && version.GetString() is { } value
                && int.TryParse(value.Split('.')[0], out var major))
            {
                return new Found(major, $"{path} ({value})", null);
            }

            return new Found(null, null, null);
        }
        catch (JsonException)
        {
            return new Found(null, null, $"{path} is not valid JSON.");
        }
    }
}
