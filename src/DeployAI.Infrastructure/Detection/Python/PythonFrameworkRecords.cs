namespace DeployAI.Infrastructure.Detection.Python;

/// <summary>What a Python framework makes of the unit that depends on it.</summary>
internal enum PythonFrameworkKind
{
    /// <summary>An HTTP server.</summary>
    Web,

    /// <summary>A background worker with no HTTP port (a task queue).</summary>
    Worker,

    /// <summary>A documentation site generator: tooling, never the deployed app.</summary>
    Documentation,
}

/// <summary>How a web framework's app is started.</summary>
internal enum PythonStartKind
{
    /// <summary>Nothing DeployAI can name: a worker's app module, documentation.</summary>
    None,

    /// <summary>Django: gunicorn on the settings package's <c>wsgi</c> module, read from <c>manage.py</c>.</summary>
    DjangoWsgi,

    /// <summary>An ASGI <c>app</c> object served by uvicorn.</summary>
    AsgiApp,

    /// <summary>A WSGI <c>app</c> object served by gunicorn.</summary>
    WsgiApp,
}

/// <summary>One framework the Python detector recognises.</summary>
/// <param name="Slug">The framework slug the deployable carries.</param>
/// <param name="Kind">What the unit is when this framework is its strongest match.</param>
/// <param name="Dependencies">Normalised package names, any of which selects the record.</param>
/// <param name="Start">How its start command is built.</param>
/// <param name="MarkerFile">A file at the app root that selects the record on its own (<c>manage.py</c>).</param>
internal sealed record PythonFrameworkRecord(
    string Slug,
    PythonFrameworkKind Kind,
    IReadOnlyList<string> Dependencies,
    PythonStartKind Start,
    string? MarkerFile = null);

/// <summary>
/// The Python framework table (plan item 1.37), as data like <c>NodeFrameworkRecords</c>: what the
/// legacy <c>ServerBuildDetector</c> and <c>RepositoryClassifier</c> knew about Python, plus the two
/// shapes they got wrong. Order is the tie-break: a web framework beats a task queue (a Django app that
/// also runs Celery is a server), and both beat documentation tooling.
/// </summary>
/// <remarks>
/// Fixture 14 is why documentation is in the table at all: a root <c>requirements.txt</c> holding only
/// MkDocs beside an Express server read as a Python app, and a Python app beside a Node one was a
/// question nobody could answer usefully. A unit whose only recognised dependency is a docs generator
/// is tooling, and says so.
/// </remarks>
internal static class PythonFrameworkRecords
{
    /// <summary>The detector name on every <c>Evidence</c> the Python detector writes.</summary>
    public const string DetectorName = "python-detector";

    /// <summary>Where an ASGI or WSGI <c>app</c> object is looked for, relative to the app root, in order.</summary>
    public static IReadOnlyList<string> AppModuleCandidates { get; } = ["main.py", "app.py", "app/main.py", "src/main.py"];

    /// <summary>The start commands; <c>{0}</c> is the dotted module (or, for Django, the settings package).</summary>
    public static string StartTemplate(PythonStartKind kind) => kind switch
    {
        PythonStartKind.DjangoWsgi => "gunicorn {0}.wsgi --bind 0.0.0.0:$PORT",
        PythonStartKind.AsgiApp => "uvicorn {0}:app --host 0.0.0.0 --port $PORT",
        PythonStartKind.WsgiApp => "gunicorn {0}:app --bind 0.0.0.0:$PORT",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "this kind has no start command"),
    };

    /// <summary>Every record, in tie-break order.</summary>
    public static IReadOnlyList<PythonFrameworkRecord> All { get; } =
    [
        new("django", PythonFrameworkKind.Web, ["django"], PythonStartKind.DjangoWsgi, MarkerFile: "manage.py"),
        new("fastapi", PythonFrameworkKind.Web, ["fastapi"], PythonStartKind.AsgiApp),
        new("flask", PythonFrameworkKind.Web, ["flask"], PythonStartKind.WsgiApp),

        new("celery", PythonFrameworkKind.Worker, ["celery"], PythonStartKind.None),
        new("dramatiq", PythonFrameworkKind.Worker, ["dramatiq"], PythonStartKind.None),
        new("rq", PythonFrameworkKind.Worker, ["rq"], PythonStartKind.None),

        new("mkdocs", PythonFrameworkKind.Documentation, ["mkdocs"], PythonStartKind.None),
        new("sphinx", PythonFrameworkKind.Documentation, ["sphinx"], PythonStartKind.None),
    ];
}
