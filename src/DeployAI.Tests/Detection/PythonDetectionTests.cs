using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Python detection (plan item 1.37; research §4 and §6.4 fixtures 14–17). Until this item the
/// workspace map found Python units and the pipeline put every one in <c>Undetectable</c>: a Flask API
/// beside a Vite site disappeared from detection's plan, so the deployment plan fell back to the legacy
/// classifier for any repository with a Python server in it, and nothing legacy could be retired.
///
/// Every value here carries its evidence (the file and the fact), and a Python unit that does not deploy
/// says why — documentation tooling, a library — rather than reading as "DeployAt cannot detect Python".
/// </summary>
public class PythonDetectionTests
{
    private static readonly DetectionPipeline Pipeline = new();

    private static DetectionResult Detect(SnapshotFixture fixture) => Pipeline.Detect(fixture.Build(), []);

    private static DeployableUnit Deployable(DetectionResult result, string appRoot) =>
        Assert.Single(result.Deployables, d => d.AppRoot == appRoot);

    private static void AssertValue<T>(DetectedValue<T> value, T expected, DetectionStatus status)
    {
        Assert.Equal(status, value.Status);
        Assert.Equal(expected, value.Value);
    }

    private static void AssertSettled(DetectionResult result)
    {
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
        Assert.Empty(result.InconclusiveReasons);
    }

    private static void AssertEvidenceOn(DetectedValue<string> value, string path) =>
        Assert.Contains(value.Evidence ?? [], e => e.Path == path);

    // ---- Fixtures 14–17 ----------------------------------------------------------------------------

    [Fact]
    public void Fixture14_ARequirementsFileForMkDocs_BesideAnExpressServer_IsDocumentationTooling_AndTheServerIsNode()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","scripts":{"start":"node server.js"},"dependencies":{"express":"^4.19.0"}}""")
            .Path("package-lock.json", 40_000)
            .Path("server.js")
            .File("requirements.txt", "mkdocs==1.6.0\nmkdocs-material>=9  # theme\n")
            .Path("mkdocs.yml"));

        var server = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, server.Role);
        Assert.Equal("package.json", server.ManifestPath);
        AssertValue(server.Framework, "express", DetectionStatus.Detected);

        var docs = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Python);
        Assert.Equal(UnitKind.Tooling, docs.Kind);
        Assert.Contains("documentation tooling", docs.NotDeployedReason);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));
        AssertSettled(result);
    }

    private static SnapshotFixture Fixture15(string web, string worker) => SnapshotFixture.Repo("o/r")
        .File("Procfile", $"web: {web}\nworker: {worker}\n")
        .File("services/api/pyproject.toml", """
            [project]
            name = "api"
            requires-python = ">=3.11"
            dependencies = [
                "fastapi>=0.110",
                "uvicorn[standard]>=0.29",
            ]
            """)
        .Path("services/api/main.py")
        .File("services/worker/pyproject.toml", """
            [project]
            name = "worker"
            dependencies = ["celery[redis]>=5.3"]
            """)
        .Path("services/worker/tasks.py");

    [Fact]
    public void Fixture15_ARootProcfileNamingTwoPythonServices_BindsEachProcessToItsUnit()
    {
        const string web = "cd services/api && uvicorn main:app --host 0.0.0.0 --port $PORT";
        const string worker = "celery -A services.worker.tasks worker --loglevel=info";
        var result = Detect(Fixture15(web, worker));

        Assert.Equal(["services/api", "services/worker"], result.Deployables.Select(d => d.AppRoot));

        // Each unit is built and run from its own folder, so a command the Procfile wrote from the
        // repository root is rewritten to run there: `cd services/api` inside services/api's
        // container fails, and `services.worker.tasks` cannot be imported from services/worker.
        var api = Deployable(result, "services/api");
        Assert.Equal(UnitRole.Server, api.Role);
        AssertValue(api.Framework, "fastapi", DetectionStatus.Detected);
        AssertValue(api.Run.StartCommand, "uvicorn main:app --host 0.0.0.0 --port $PORT", DetectionStatus.Detected);
        AssertEvidenceOn(api.Run.StartCommand, "Procfile");
        AssertValue(api.RuntimeVersion, ">=3.11", DetectionStatus.Detected);
        Assert.Equal("services/api", api.Build.BuildContext.Value);
        Assert.Equal("services/api", api.Build.WorkingDirectory.Value);

        var celery = Deployable(result, "services/worker");
        Assert.Equal(UnitRole.Worker, celery.Role);
        AssertValue(celery.Framework, "celery", DetectionStatus.Detected);
        AssertValue(celery.Run.StartCommand, "celery -A tasks worker --loglevel=info", DetectionStatus.Defaulted);
        Assert.Contains("services.worker.tasks", celery.Run.StartCommand.Reason);
        AssertEvidenceOn(celery.Run.StartCommand, "Procfile");
        AssertEvidenceOn(celery.Run.StartCommand, "services/worker/tasks.py");
        Assert.Equal("services/worker", celery.Build.BuildContext.Value);
        Assert.Equal("services/worker", celery.Build.WorkingDirectory.Value);

        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.StartCommand);
        AssertSettled(result);
    }

    [Theory]
    [InlineData(
        "uvicorn main:app --app-dir services/api --host 0.0.0.0 --port $PORT", "uvicorn main:app --app-dir . --host 0.0.0.0 --port $PORT", DetectionStatus.Detected,
        "celery -A services.worker.tasks worker --concurrency 2", "celery -A tasks worker --concurrency 2", DetectionStatus.Defaulted)]
    [InlineData(
        "gunicorn --chdir services/api -k uvicorn.workers.UvicornWorker main:app", "gunicorn --chdir . -k uvicorn.workers.UvicornWorker main:app", DetectionStatus.Detected,
        "cd services/worker && celery -A tasks worker", "celery -A tasks worker", DetectionStatus.Detected)]
    [InlineData(
        "uvicorn services.api.main:app --port $PORT", "uvicorn main:app --port $PORT", DetectionStatus.Defaulted,
        "celery -A services.worker.tasks worker", "celery -A tasks worker", DetectionStatus.Defaulted)]
    [InlineData(
        "uvicorn main:app --app-dir=services/api/src", "uvicorn main:app --app-dir=src", DetectionStatus.Detected,
        "cd services/worker/jobs && celery -A tasks worker", "cd jobs && celery -A tasks worker", DetectionStatus.Detected)]
    public void Fixture15_AProcessIsBoundByAppDir_Chdir_Cd_OrItsModulePath_AndRewrittenToRunFromItsUnit(
        string web, string expectedWeb, DetectionStatus webStatus, string worker, string expectedWorker, DetectionStatus workerStatus)
    {
        var result = Detect(Fixture15(web, worker));

        var api = Deployable(result, "services/api");
        AssertValue(api.Run.StartCommand, expectedWeb, webStatus);
        AssertEvidenceOn(api.Run.StartCommand, "Procfile");
        Assert.Equal("services/api", api.Build.WorkingDirectory.Value);

        var celery = Deployable(result, "services/worker");
        AssertValue(celery.Run.StartCommand, expectedWorker, workerStatus);
        AssertEvidenceOn(celery.Run.StartCommand, "Procfile");
        Assert.Equal("services/worker", celery.Build.WorkingDirectory.Value);
        Assert.Equal(UnitRole.Worker, celery.Role);
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.StartCommand);
    }

    [Theory]
    [InlineData("celery -A services.worker worker")]
    [InlineData("celery -A services.worker.missing worker")]
    public void Fixture15_AModulePathThatCannotBeRewrittenToItsUnit_IsBoundButItsStartIsInconclusive(string worker)
    {
        // `-A services.worker` names the unit's own folder as a package: from inside that folder there
        // is no module to rewrite it to. `services.worker.missing` names a module the unit does not
        // hold. Either way the command as written cannot run from services/worker, and a guess could.
        var result = Detect(Fixture15("cd services/api && uvicorn main:app --port $PORT", worker));

        var celery = Deployable(result, "services/worker");
        Assert.Equal(UnitRole.Worker, celery.Role);
        Assert.Equal(DetectionStatus.Inconclusive, celery.Run.StartCommand.Status);
        Assert.Contains(worker, celery.Run.StartCommand.Reason);
        Assert.Contains("services/worker", celery.Run.StartCommand.Reason);
        AssertEvidenceOn(celery.Run.StartCommand, "Procfile");
    }

    [Fact]
    public void Fixture15_AProcessThatNamesNoUnit_IsAQuestionNamingTheCandidates_NeverABindToTheFirst()
    {
        const string web = "cd services/api && uvicorn main:app --port $PORT";
        var result = Detect(Fixture15(web, "python run_worker.py"));

        AssertValue(Deployable(result, "services/api").Run.StartCommand, "uvicorn main:app --port $PORT", DetectionStatus.Detected);
        var worker = Deployable(result, "services/worker");
        Assert.NotEqual("python run_worker.py", worker.Run.StartCommand.Value);

        var question = Assert.Single(result.Ambiguities, a => a.Field == SpecOverrideFields.StartCommand);
        Assert.Equal("", question.UnitPath);
        Assert.Equal(["services/api", "services/worker"], question.Candidates);
    }

    [Fact]
    public void Fixture16_AUvWorkspace_DeploysItsFastApiApp_AndTheLibrariesWidenOnlyWhatReferencesThem()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pyproject.toml", """
                [tool.uv.workspace]
                members = ["packages/*"]

                [tool.uv.sources]
                core = { workspace = true }
                utils = { workspace = true }
                """)
            .Path("uv.lock", 300_000)
            .File("packages/api/pyproject.toml", """
                [project]
                name = "api"
                dependencies = ["fastapi", "core"]
                """)
            .Path("packages/api/app/main.py")
            .File("packages/core/pyproject.toml", "[project]\nname = \"core\"\ndependencies = [\"pydantic>=2\"]\n")
            .File("packages/utils/pyproject.toml", "[project]\nname = \"utils\"\n"));

        var workspace = Assert.Single(result.Workspaces);
        Assert.Equal("", workspace.Path);
        Assert.Equal(Ecosystem.Python, workspace.Ecosystem);
        AssertValue(workspace.Manager, PackageManagerNames.Uv, DetectionStatus.Detected);
        Assert.Equal("uv.lock", workspace.LockfilePath);

        Assert.Equal(UnitKind.Tooling, Assert.Single(result.Units, u => u.AppRoot == "").Kind);
        var apiUnit = Assert.Single(result.Units, u => u.AppRoot == "packages/api");
        Assert.Equal(["packages/core"], apiUnit.DependsOn);

        var api = Assert.Single(result.Deployables);
        Assert.Equal("packages/api", api.AppRoot);
        Assert.Equal(UnitRole.Server, api.Role);
        AssertValue(api.Framework, "fastapi", DetectionStatus.Detected);
        AssertValue(api.Build.InstallCommand, "uv sync --frozen", DetectionStatus.Detected);
        AssertValue(api.Run.StartCommand, "uvicorn app.main:app --host 0.0.0.0 --port $PORT", DetectionStatus.Defaulted);
        AssertEvidenceOn(api.Run.StartCommand, "packages/api/app/main.py");

        // uv installs a workspace member from the workspace root, which holds the lockfile.
        Assert.Equal("", api.Build.BuildContext.Value);
        Assert.Equal("packages/api", api.Build.WorkingDirectory.Value);

        foreach (var library in new[] { "packages/core", "packages/utils" })
            Assert.Contains("library", Assert.Single(result.Units, u => u.AppRoot == library).NotDeployedReason);
        AssertSettled(result);
    }

    /// <summary>
    /// The FastAPI test app (2026-12-15) failed to build on Coolify with "pip: command not found": DeployAt's
    /// install, a bare <c>pip install -r requirements.txt</c>, replaced Nixpacks' own, and in Nixpacks' Python
    /// image pip lives only in the virtual environment its own install creates. The install has to create and
    /// enter that environment the way Nixpacks does, at the path Nixpacks puts on the start's PATH.
    /// </summary>
    [Theory]
    [InlineData("requirements.txt", "fastapi==0.115.6\nuvicorn==0.34.0\n", "pip install -r requirements.txt")]
    [InlineData("pyproject.toml", "[project]\nname = \"api\"\ndependencies = [\"fastapi\", \"uvicorn\"]\n", "pip install .")]
    public void APipInstall_RunsInsideTheVirtualEnvironmentNixpacksStartsFrom(string manifest, string content, string pip)
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File(manifest, content)
            .File("main.py", "from fastapi import FastAPI\napp = FastAPI()\n"));

        var api = Assert.Single(result.Deployables);
        Assert.Equal($"python -m venv --copies /opt/venv && . /opt/venv/bin/activate && {pip}", api.Build.InstallCommand.Value);
    }

    [Fact]
    public void Fixture17_DjangoWithManagePyInSrc_DeploysFromSrc_WithGunicornOnTheSettingsPackage()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Path("README.md")
            .File("src/requirements.txt", "Django==5.0.4\ngunicorn==22.0.0\npsycopg[binary]\n")
            .File("src/manage.py", """
                #!/usr/bin/env python
                import os, sys

                def main():
                    os.environ.setdefault('DJANGO_SETTINGS_MODULE', 'mysite.settings')
                    from django.core.management import execute_from_command_line
                    execute_from_command_line(sys.argv)
                """)
            .Path("src/mysite/settings.py")
            .Path("src/mysite/wsgi.py")
            .File("src/.python-version", "3.12\n"));

        var site = Assert.Single(result.Deployables);
        Assert.Equal("src", site.AppRoot);
        Assert.Equal(UnitRole.Server, site.Role);
        AssertValue(site.Framework, "django", DetectionStatus.Detected);
        AssertValue(site.Run.StartCommand, "gunicorn mysite.wsgi --bind 0.0.0.0:$PORT", DetectionStatus.Detected);
        AssertEvidenceOn(site.Run.StartCommand, "src/manage.py");
        AssertValue(site.Build.InstallCommand, "python -m venv --copies /opt/venv && . /opt/venv/bin/activate && pip install -r requirements.txt", DetectionStatus.Detected);
        AssertValue(site.RuntimeVersion, "3.12", DetectionStatus.Detected);
        AssertValue(site.Run.Port, 8000, DetectionStatus.Defaulted);
        Assert.Contains("PORT", site.Run.Port.Reason);
        Assert.Equal(DetectionStatus.NotApplicable, site.Build.BuildCommand.Status);
        Assert.Equal(DetectionStatus.NotApplicable, site.Run.HealthPath.Status);
        AssertValue(site.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        Assert.All(site.Framework.Evidence!, e => Assert.Equal("python-detector", e.Detector));
        AssertSettled(result);
    }

    private const string ManagePyForMysite = """
        #!/usr/bin/env python
        import os, sys

        def main():
            os.environ.setdefault('DJANGO_SETTINGS_MODULE', 'mysite.settings')
            from django.core.management import execute_from_command_line
            execute_from_command_line(sys.argv)
        """;

    [Fact]
    public void Fixture17_DjangoWithManifestsAtTheRoot_AndManagePyInSrc_StartsGunicornInSrc()
    {
        // The common layout: requirements.txt at the root, the Django project under src/. The unit is
        // the root, where pip installs from; gunicorn changes into src/, where manage.py and the
        // settings package are. Before this, the start read "there is no manage.py" with src/manage.py
        // in the index.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("requirements.txt", "Django==5.0.4\ngunicorn==22.0.0\n")
            .File("src/manage.py", ManagePyForMysite)
            .Path("src/mysite/settings.py")
            .Path("src/mysite/wsgi.py"));

        var site = Assert.Single(result.Deployables);
        Assert.Equal("", site.AppRoot);
        AssertValue(site.Framework, "django", DetectionStatus.Detected);
        AssertValue(site.Run.StartCommand, "gunicorn --chdir src mysite.wsgi --bind 0.0.0.0:$PORT", DetectionStatus.Detected);
        AssertEvidenceOn(site.Run.StartCommand, "src/manage.py");
        AssertValue(site.Build.InstallCommand, "python -m venv --copies /opt/venv && . /opt/venv/bin/activate && pip install -r requirements.txt", DetectionStatus.Detected);
        AssertSettled(result);
    }

    [Fact]
    public void Django_WithTwoManagePysOneLevelDown_HasAnInconclusiveStart_NamingBoth()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("requirements.txt", "django\n")
            .File("src/manage.py", ManagePyForMysite)
            .File("legacy/manage.py", ManagePyForMysite));

        var site = Assert.Single(result.Deployables);
        Assert.Equal(DetectionStatus.Inconclusive, site.Run.StartCommand.Status);
        Assert.Contains("src/manage.py", site.Run.StartCommand.Reason);
        Assert.Contains("legacy/manage.py", site.Run.StartCommand.Reason);
        Assert.DoesNotContain("there is no", site.Run.StartCommand.Reason);
    }

    // ---- Could not look is never found nothing -----------------------------------------------------

    [Fact]
    public void APyprojectThatCannotBeParsed_IsInconclusive_NamingIt_NeverSilent()
    {
        // ManifestFallback only asks whether the text was read, so the map calls this file readable.
        // Before this check the unit was Unknown with no reason anywhere: not deployed, not undetectable,
        // not inconclusive — a repository whose app vanished without a word.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pyproject.toml", "[project\nname = \"api\"\ndependencies = [\"fastapi\"]\n")
            .Path("main.py"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("pyproject.toml", StringComparison.Ordinal)
                                                         && r.Contains("could not be parsed", StringComparison.Ordinal));
        var unit = Assert.Single(result.Units);
        Assert.Null(unit.NotDeployedReason);
        Assert.DoesNotContain(unit.Kind, new[] { UnitKind.Library, UnitKind.Tooling });
    }

    [Fact]
    public void APyprojectThatCannotBeParsed_BesideARequirementsFile_IsNotCalledALibrary()
    {
        // The main manifest was never read, so "no web framework" is not known: the requests in
        // requirements.txt are not the whole dependency list.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pyproject.toml", "[project\nname = \"api\"\ndependencies = [\"fastapi\"]\n")
            .File("requirements.txt", "requests\n")
            .Path("main.py"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("pyproject.toml", StringComparison.Ordinal)
                                                         && r.Contains("could not be parsed", StringComparison.Ordinal));
        var unit = Assert.Single(result.Units);
        Assert.Null(unit.NotDeployedReason);
        Assert.DoesNotContain(unit.Kind, new[] { UnitKind.Library, UnitKind.Tooling });
    }

    // ---- Frameworks and managers ------------------------------------------------------------------

    [Fact]
    public void Flask_IsAServer_StartedByGunicorn_OnTheFirstModuleFound()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("requirements.txt", "# web\nFlask>=3.0 ; python_version >= '3.9'\n-r extra.txt\n")
            .Path("app.py"));

        var api = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, api.Role);
        AssertValue(api.Framework, "flask", DetectionStatus.Detected);
        AssertEvidenceOn(api.Framework, "requirements.txt");
        AssertValue(api.Run.StartCommand, "gunicorn app:app --bind 0.0.0.0:$PORT", DetectionStatus.Defaulted);
        AssertEvidenceOn(api.Run.StartCommand, "app.py");
        Assert.Equal(DetectionStatus.NotApplicable, api.RuntimeVersion.Status);
    }

    [Fact]
    public void FastApi_WithNoModuleToStart_HasAnInconclusiveStart_NotAGuess()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pyproject.toml", "[project]\nname = \"api\"\ndependencies = [\"fastapi\"]\n")
            .Path("server/entry.py"));

        var api = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal(DetectionStatus.Inconclusive, api.Run.StartCommand.Status);
        Assert.Contains("main.py", api.Run.StartCommand.Reason);
    }

    [Fact]
    public void Django_WithAManagePyThatCouldNotBeRead_HasAnInconclusiveStartNamingIt()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("requirements.txt", "django\n")
            .Path("manage.py")
            .Unreadable("manage.py", UnreadableReason.ReadFailed, "502"));

        var site = Assert.Single(result.Deployables);
        AssertValue(site.Framework, "django", DetectionStatus.Detected);
        Assert.Equal(DetectionStatus.Inconclusive, site.Run.StartCommand.Status);
        Assert.Contains("manage.py", site.Run.StartCommand.Reason);
    }

    [Fact]
    public void AnUnreadPyprojectToml_IsInconclusive_NamingThePath_NeverALibrary()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Path("pyproject.toml")
            .Unreadable("pyproject.toml", UnreadableReason.ReadFailed, "timeout")
            .Path("main.py"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("pyproject.toml", StringComparison.Ordinal));
        var unit = Assert.Single(result.Units);
        Assert.Null(unit.NotDeployedReason);
    }

    [Fact]
    public void APipfile_InstallsWithPipenv()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Pipfile", """
                [[source]]
                url = "https://pypi.org/simple"
                name = "pypi"

                [packages]
                fastapi = "*"
                uvicorn = {extras = ["standard"], version = "*"}

                [dev-packages]
                pytest = "*"
                """)
            .Path("Pipfile.lock")
            .Path("main.py"));

        var api = Assert.Single(result.Deployables);
        AssertValue(api.Framework, "fastapi", DetectionStatus.Detected);
        AssertEvidenceOn(api.Framework, "Pipfile");
        AssertValue(api.Build.InstallCommand, "pipenv install --deploy", DetectionStatus.Detected);
        AssertValue(api.Run.StartCommand, "uvicorn main:app --host 0.0.0.0 --port $PORT", DetectionStatus.Defaulted);
    }

    [Fact]
    public void APoetryLock_InstallsWithPoetry_ReadingPoetrysOwnDependencyTable()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pyproject.toml", """
                [tool.poetry]
                name = "svc"

                [tool.poetry.dependencies]
                python = "^3.11"
                Flask = "^3.0"
                """)
            .Path("poetry.lock")
            .Path("src/main.py"));

        var api = Assert.Single(result.Deployables);
        AssertValue(api.Framework, "flask", DetectionStatus.Detected);
        AssertEvidenceOn(api.Framework, "pyproject.toml");
        AssertValue(api.Build.InstallCommand, "poetry install --no-root", DetectionStatus.Detected);
        AssertValue(api.Run.StartCommand, "gunicorn src.main:app --bind 0.0.0.0:$PORT", DetectionStatus.Defaulted);
    }

    [Fact]
    public void ACeleryApp_WithNoWebFramework_IsAWorker_WithAnInconclusiveStart()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("requirements.txt", "celery[redis]==5.3.6\n")
            .Path("tasks.py"));

        var worker = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Worker, worker.Role);
        AssertValue(worker.Framework, "celery", DetectionStatus.Detected);
        Assert.Equal(DetectionStatus.Inconclusive, worker.Run.StartCommand.Status);
        Assert.Equal(DetectionStatus.NotApplicable, worker.Run.Port.Status);
    }

    [Fact]
    public void APackageWithOnlyScripts_IsALibraryOrCli_NotADeployable_AndSaysSo()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pyproject.toml", """
                [project]
                name = "acme-cli"
                dependencies = ["click>=8"]

                [project.scripts]
                acme = "acme.cli:main"
                """));

        Assert.Empty(result.Deployables);
        var unit = Assert.Single(result.Units);
        Assert.Equal(UnitKind.Library, unit.Kind);
        Assert.Contains("a Python package with no web framework or Procfile reads as a library or CLI", unit.NotDeployedReason);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));
    }

    // ---- Release command: Django and Alembic migrations (plan item 2.4) -----------------------------

    [Fact]
    public void Django_InSrc_WithAMigrationsPackage_ReleasesManagePyMigrate_FromTheWorkingDirectory()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("requirements.txt", "Django==5.0.4\ngunicorn==22.0.0\n")
            .File("src/manage.py", ManagePyForMysite)
            .Path("src/mysite/settings.py")
            .Path("src/blog/models.py")
            .Path("src/blog/migrations/__init__.py")
            .Path("src/blog/migrations/0001_initial.py"));

        var site = Assert.Single(result.Deployables);
        Assert.Equal("", site.Build.WorkingDirectory.Value);
        Assert.NotNull(site.Run.ReleaseCommand);
        AssertValue(site.Run.ReleaseCommand!, "python src/manage.py migrate --noinput", DetectionStatus.Detected);
        AssertEvidenceOn(site.Run.ReleaseCommand!, "src/manage.py");
        AssertEvidenceOn(site.Run.ReleaseCommand!, "src/blog/migrations/__init__.py");
        AssertSettled(result);
    }

    [Fact]
    public void Fixture17_DjangoUnitInSrc_ReleasesManagePyMigrate_ItsOwnDirectory()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("src/requirements.txt", "Django==5.0.4\ngunicorn==22.0.0\n")
            .File("src/manage.py", ManagePyForMysite)
            .Path("src/mysite/settings.py")
            .Path("src/polls/migrations/0001_initial.py"));

        var site = Assert.Single(result.Deployables);
        Assert.Equal("src", site.Build.WorkingDirectory.Value);
        AssertValue(site.Run.ReleaseCommand!, "python manage.py migrate --noinput", DetectionStatus.Detected);
        AssertEvidenceOn(site.Run.ReleaseCommand!, "src/polls/migrations/0001_initial.py");
    }

    [Fact]
    public void Django_WithNoMigrations_HasNothingToRelease_AndSaysWhy()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("requirements.txt", "Django==5.0.4\ngunicorn==22.0.0\n")
            .File("manage.py", ManagePyForMysite)
            .Path("mysite/settings.py"));

        var site = Assert.Single(result.Deployables);
        Assert.NotNull(site.Run.ReleaseCommand);
        Assert.Equal(DetectionStatus.NotApplicable, site.Run.ReleaseCommand!.Status);
        Assert.Contains("migrations", site.Run.ReleaseCommand.Reason);
        Assert.NotEqual("nothing in the repository declares a release command", site.Run.ReleaseCommand.Reason);
    }

    [Fact]
    public void Alembic_WithAnIniAndTheDependency_ReleasesUpgradeHead()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pyproject.toml", """
                [project]
                name = "api"
                dependencies = ["fastapi>=0.110", "uvicorn>=0.29", "alembic>=1.13", "sqlalchemy>=2"]
                """)
            .Path("main.py")
            .Path("alembic.ini")
            .Path("alembic/env.py"));

        var api = Assert.Single(result.Deployables);
        AssertValue(api.Framework, "fastapi", DetectionStatus.Detected);
        AssertValue(api.Run.ReleaseCommand!, "alembic upgrade head", DetectionStatus.Detected);
        AssertEvidenceOn(api.Run.ReleaseCommand!, "alembic.ini");
        AssertEvidenceOn(api.Run.ReleaseCommand!, "pyproject.toml");
    }

    [Fact]
    public void DjangoAndAlembicTogether_DjangoWins()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("requirements.txt", "Django==5.0.4\ngunicorn==22.0.0\nalembic==1.13.1\n")
            .File("manage.py", ManagePyForMysite)
            .Path("mysite/settings.py")
            .Path("alembic.ini")
            .Path("shop/migrations/__init__.py"));

        var site = Assert.Single(result.Deployables);
        AssertValue(site.Run.ReleaseCommand!, "python manage.py migrate --noinput", DetectionStatus.Detected);
    }
}
