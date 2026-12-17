namespace DeployAI.Core.Deployments.Generation;

/// <summary>
/// A pip install that works where Nixpacks builds a Python app.
/// </summary>
/// <remarks>
/// An install command DeployAt sends replaces Nixpacks' own, and in Nixpacks' Python image pip exists only
/// inside the virtual environment that install creates at <c>/opt/venv</c> (which Nixpacks also puts on the
/// start's PATH). The FastAPI test app (2026-12-15) sent a bare <c>pip install -r requirements.txt</c> and
/// failed every build with "pip: command not found".
/// </remarks>
public static class NixpacksPythonInstall
{
    /// <summary>What Nixpacks' own Python install runs before pip.</summary>
    public const string VirtualEnvironment = "python -m venv --copies /opt/venv && . /opt/venv/bin/activate";

    /// <summary>
    /// <paramref name="command"/> inside Nixpacks' virtual environment when it is a bare <c>pip install</c>;
    /// anything else, an already-wrapped command included, unchanged.
    /// </summary>
    public static string Wrap(string command) =>
        command.TrimStart().StartsWith("pip install", StringComparison.Ordinal)
            ? $"{VirtualEnvironment} && {command.Trim()}"
            : command;
}
