using System.Text.RegularExpressions;

namespace DeployAI.Api.Services.DeploymentTemplates;

/// <summary>
/// The install step of the compose web Dockerfile template, and the correction for files it wrote before
/// the step existed.
/// </summary>
/// <remarks>
/// Applyat (2026-12-10, deploy 077ba0de): the template ran a bare <c>npm ci</c> on node:22's npm 10, the
/// lockfile was written by the npm 11.8.0 that package.json pins, and npm ci refused it as out of sync.
/// <c>SsrFrontendDockerfile</c> had answered both halves for standalone websites that morning; the compose
/// template was a second writer nobody updated. The image reads the pin itself at build time, because the
/// template renderer never sees package.json, and that is also what lets one block serve a new file and a
/// corrected one.
/// </remarks>
internal static class ComposeWebDockerfile
{
    internal const string InstallBlock =
        "# package.json may pin npm (packageManager: npm@x.y.z); the lockfile was written by that npm, and an\n" +
        "# older one calls it out of sync. npm ci is the reproducible install; npm install covers a lockfile\n" +
        "# that has drifted from package.json.\n" +
        "RUN pin=$(node -p \"(/^npm@([0-9]+\\.[0-9]+\\.[0-9]+[0-9A-Za-z.-]*)/.exec(require('./package.json').packageManager || '') || [])[1] || ''\") \\\n" +
        "    && if [ -n \"$pin\" ]; then npm install -g \"npm@$pin\"; fi\n" +
        "RUN npm ci || npm install\n";

    // The template's own opening comment: a Dockerfile without it is the user's, and is never rewritten.
    private const string TemplateSignature = "as the context, so every COPY below is relative to that";

    private static readonly Regex BareNpmCi = new(@"^RUN npm ci[ \t]*\r?\n", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>
    /// The file with its bare <c>npm ci</c> replaced by <see cref="InstallBlock"/>, or null when it is not a
    /// file this template wrote, or already has the block.
    /// </summary>
    internal static string? Refresh(string? content)
    {
        if (content is null
            || !content.Contains(TemplateSignature, StringComparison.Ordinal)
            || !content.Contains("COPY package*.json ./", StringComparison.Ordinal))
        {
            return null;
        }

        var match = BareNpmCi.Match(content);
        return match.Success
            ? string.Concat(content.AsSpan(0, match.Index), InstallBlock, content.AsSpan(match.Index + match.Length))
            : null;
    }
}
