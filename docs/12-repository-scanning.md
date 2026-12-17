# Repository scanning — one way to find an app inside a repo

**Status:** superseded, and closed. Written 2026-07-29 after the fourth instance in one day; the
resolver landed the same day and the last caller moved onto it on 2026-07-30. The detection pipeline
(`docs/14-hosting-platform-design.md`, Phase 1) then replaced the resolver as the answer to "where is
the app": every caller moved onto `IDetectionService` (plan items 1.39, 1.41, 1.43), and plan item
1.45 (2026-12-09) deleted the resolver's resolving half, together with the classifier, both
build-profile discoveries and every other legacy layout answerer.

What remains of this document's design is the reading half: `IRepositoryReader`, now implemented by
`RepositoryFileReader`, reads named files along a layout — and the layout comes from the unit
detection bound (`BoundUnitLayoutSource`), or is explicitly unread when detection bound none. The
exception this document used to carry is gone too; see [What did not move](#what-did-not-move).
The sections below are the history of how the single answer came to exist.

## The problem, stated once

DeployAI answers the same question in at least six places: *given a repository and a deploy
target, where do this app's files live?* Every one of them answers it separately, and every one
of them answers it by assuming a layout.

When the assumption is wrong the scan returns nothing. Nothing is not an error — it is
indistinguishable from "this repo genuinely has no such file" — so the deploy proceeds, the
capability that depended on the scan quietly does not run, and the failure surfaces later
somewhere that points nowhere near the cause.

This is not a hypothetical. In a single day of deploying one monorepo:

| # | What silently did nothing | Because it read | The app's files are at |
|---|---|---|---|
| 1 | `env-schema` returned zero variables | repo root only | `backend/src/YemenHub.Api/appsettings.json` |
| 2 | Server Dockerfile never regenerated | `backend/src` (no csproj there) | `backend/src/YemenHub.Api/*.csproj` |
| 3 | Object storage never provisioned | `backend/src` (no appsettings there) | `backend/src/YemenHub.Api/appsettings.json` |
| 4 | Nothing checked config the merged code needed | — | `backend/src/YemenHub.Api/appsettings.json` |

Numbers 2 and 3 were each fixed by adding a bespoke "look one level down" to that one caller.
That is the third and fourth patch to the same bug. The fifth was already implied: nothing had
been done for number 1, and number 4 had not been built.

All four are closed now, by the shared resolver rather than by a fifth patch. Three more silent
answers turned up while moving the remaining callers onto it, none of which had been noticed: a
`docker-compose.yml` beside a backend was invisible to both the classifier and the deploy, a
Prisma schema was read at classification and not at deploy, and a website target pointed one
directory above its own app kept Nixpacks — the exact build pack the generated Dockerfile exists
to replace.

## What existed before

Seven independent scanners, each with its own idea of where to look. The **was** column is what
each one read before this work; every row now reads through the resolver instead.

| Caller | Reads | Depth (was) |
|---|---|---|
| `EnvVarDetector` via `env-schema` | `docker-compose.yml`, `.env.example`, `README.md`, `appsettings.json` | repo root, plus `appsettings.json` under an explicitly supplied `serverPath` |
| `RepositoryClassifier` | `docker-compose.y[a]ml`, `appsettings.json`, `prisma/schema.prisma` | repo root |
| `ServerBuildProfileDiscovery` | `package.json`, `requirements.txt`, `pyproject.toml`, `Cargo.toml` | supplied directory, read and nothing below it |
| `ServerDockerfileProvisioner` | `*.csproj` | service dir **+ one level** (patched) |
| `SsrWebsiteBuildProvisioner` | `package.json`, `package-lock.json` | app dir only |
| `ObjectStorageAutoProvisioner` | `appsettings.json`, manifests, compose | service dir **+ one level** (patched) |
| `RailwayDatabaseProvisioningService` | `docker-compose.y[a]ml`, `appsettings.json` | repo root, plus a bespoke two-level walk for `appsettings.json` |

Two of the seven knew about nesting, by two different hand-written descents. Five did not. None of
them shared a line of code, so fixing one taught the others nothing — which is exactly why this
kept recurring.

## Why patching each caller does not work

Each caller asks a slightly different question ("is there a csproj?", "is there a package.json?",
"what is in appsettings?") but they all depend on the same prior fact: **which directory is this
app**. That fact is derived independently, badly, seven times.

It is also the fact most likely to be wrong, because it is the one thing that varies between
repositories. Everything downstream — which framework, which port, which config keys — is
reliable once the directory is right.

## Proposed shape

One component resolves the app's directory, once, and every scanner reads through it.

```csharp
/// Where an app actually lives inside a repository, resolved once per deploy.
public sealed record RepositoryLayout(
    string RepoRoot,          // ""
    string BuildRoot,         // the Docker build context, e.g. "backend/src"
    string ProjectDirectory,  // where the app's own files are, e.g. "backend/src/YemenHub.Api"
    IReadOnlyList<string> SearchPath);  // ProjectDirectory, BuildRoot, RepoRoot — nearest first

public interface IRepositoryLayoutResolver
{
    /// Resolves by evidence, not assumption: the directory holding the entry project
    /// (Microsoft.NET.Sdk.Web csproj / package.json with a start script / manage.py / go.mod).
    Task<RepositoryLayout> ResolveAsync(
        string token, string owner, string repo, string branch,
        string? configuredDirectory, CancellationToken ct);
}

public interface IRepositoryReader
{
    /// The nearest match along the search path, with the path it came from.
    Task<RepositoryFile?> FindAsync(RepositoryLayout layout, string fileName, CancellationToken ct);

    /// Every match, for scanners that want them all (several csproj, several package.json).
    Task<IReadOnlyList<RepositoryFile>> FindAllAsync(RepositoryLayout layout, string glob, CancellationToken ct);
}

public sealed record RepositoryFile(string Path, string Content);
```

Two properties matter more than the shape:

**It reports what it read.** `EnvScanResult` already carries `SourcesRead` / `SourcesMissing` and an
`IsInconclusive` flag, for exactly the reason described above. That idea belongs here, at the
bottom, so every scanner inherits it instead of each one reinventing it. A caller must always be
able to distinguish "no bucket keys in this repo" from "I could not find this app's files."

**It resolves by evidence.** `ServerDockerfileProvisioner.FindWebProjectOneLevelDownAsync` already
does the right thing — it picks the `Microsoft.NET.Sdk.Web` project rather than the first csproj it
sees, because building `YemenHub.Modules` would produce an image with no entry point. That logic is
the seed of the resolver and should move into it.

## Order of work

1. **Resolver + reader, with tests, used by nothing.** Cover the layouts we have actually hit:
   root-level app; `client/` + `backend/src/<Project>`; a compose repo with several services.
2. **Move `ObjectStorageAutoProvisioner` and `ServerDockerfileProvisioner` onto it** and delete
   their bespoke descent. These two already pass — if the shared component cannot keep them
   passing, it is the wrong shape.
3. **Move `EnvVarDetector`'s inputs onto it.** This is the one with a live incident behind it: an
   API reached production and crash-looped on `Jwt configuration missing` because the scan read the
   root and the config was three levels down.
4. **Then build the pre-deploy config check** (see below), which is only worth building on top of a
   scanner that can find the files.

Steps 1–3 should not change behaviour for any repo that already works. Step 3 will change it for
nested repos — that is the point — so it wants a deliberate look at what the wizard then shows.

5. **Move the remaining four**, each with a test watched fail against the old read first:
   `RailwayDatabaseProvisioningService` (its bespoke walk deleted; compose and Prisma now read from
   the app's directory too), `SsrWebsiteBuildProvisioner`, `RepositoryClassifier`, and
   `ServerBuildProfileDiscovery`'s named-directory case.

## What did not move

Nothing, as of plan item 1.45 (2026-12-09).

The one deliberate exception this section used to record was the server build-profile discovery's
whole-repository case: asked "which of `client/`, `server/`, `docs/` is the server?", the resolver
took the first directory holding any application manifest and would have nominated the Angular
client, so the discovery kept a folder-name ranking of its own. That was a second answer to the same
question by construction, and it is gone. The detection pipeline answers both roles from the whole
snapshot — every unit, its ecosystem and its kind — without ranking folder names, and the shape that
justified the exception is pinned against it in
`RealAppShapeTests.ClientBeforeServer_TheServerIsTheDotnetFolder_AndTheClientIsTheWebsite`.

Deleted in 1.45, with their DI registrations: the scan-time classifier, the website and server
build-profile discoveries and their two folder-name rankers, the .NET project locator, the resolver's
`ResolveAsync`, the compose signals reader, the Dockerfile and csproj analysers, and the legacy
server build detector. The Dockerfile analyser's one rule still worth having — the entry assembly an
image runs, read from `dotnet X.dll` — moved into `DockerfileEvidenceReader`. The front-end build
detector stayed: `AngularAdapter` still builds the compose graph's web node from it, over files it is
handed, and it lists nothing.

**What keeps it that way.** `LayoutAnswerArchitectureTests` fails CI if any type in the Api or
Infrastructure assemblies is named after a deleted answerer or takes one as a constructor parameter
(the allowlist is empty — a ratchet at zero); if any file outside a named allowlist calls
`ListContentsAsync` or `ListAllContentsAsync` (the folder picker, Claude's own browsing, the GitHub
service itself, and `RepositoryFileReader.FindAllBySuffixAsync`, each with its call count and its
reason); and if a workspace mapper or a detector type lives outside `DeployAI.Infrastructure.Detection`
(content readers such as the env-var and database-requirement detectors are named exceptions). Its
failure message names the file and line, and says to put the layout question through
`IDetectionService`.

**A descent still needs evidence** — that lesson moved with the code. The website provisioner's old
rule (take a `package.json` outside the configured directory only when it declares the configured
framework) is now detection's: a unit is identified by its manifest and its framework records, never
by being the nearest manifest found.

## A deploy file DeployAt cannot place (open, 2026-12-17)

A Railway, Render or Procfile declaration in a directory that holds no app of its own is matched to
the app beneath it. When several apps are beneath it, DeployAt asks which one the file is for
(`DetectionPipeline.AskWhereItIsFor`).

**Closed for Railway's monorepo layout.** A root `railway.toml` whose `dockerfilePath` points inside one
app is that app's declaration, and the plan takes it as the repository's own answer to "which server?"
(`DeployableUnit.NamedByDeployConfig`). The iDaara repository had a root `railway.toml` naming
`iDaara.Server/Dockerfile` and three .NET web projects all detected at confidence 1, so it was asked
both questions, though the file answered both. Pinned in
`DetectionPipelineTests.ARootRailwayToml_WhoseDockerfilePathIsInsideOneServer_IsThatServersDeclaration_AndAsksNothing`.

**Closed for a Dockerfile path relative to Railway's service root.** Railway reads `dockerfilePath`
from the service's root directory, which is set in Railway's dashboard and not in the repository. The
YemeniCommunity repository (2026-12-17) has a root `railway.json` naming `YemeniCommunity.Api/Dockerfile`,
which exists only as `backend/YemeniCommunity.Api/Dockerfile`; it was asked which of `backend`,
`backend/YemeniCommunity.Api` and `frontend` the file was for. When the path is missing from the file's
folder but present under exactly one app folder below it, that folder is taken as the service root and the
image builds from there (`DetectionPipeline.RebaseToRailwayServiceRoot`). A path present under two folders
is still asked. Pinned in
`DetectionPipelineTests.ARootRailwayJson_WhoseDockerfilePathIsRelativeToOneFoldersRoot_IsReadFromThere_AndAsksNothingAboutIt`.

**Closed for a root render.yaml whose commands change into one app.** The same repository also has a
root `render.yaml` with no `rootDir`, whose commands are `cd backend/YemeniCommunity.Api && dotnet publish …`
and `cd backend/YemeniCommunity.Api/publish && dotnet YemeniCommunity.Api.dll`. It was matched the way a
root Procfile already was: the one app its start command changes into owns it, and its commands are
rewritten to run from that app's folder (`cd publish && dotnet YemeniCommunity.Api.dll`). A build,
install or release command that cannot be rewritten exactly is dropped with a reason rather than run
from the wrong folder. Version 19 — the version-18 result cached before the railway.json fix kept being
served, so the wizard still showed that question. Pinned in
`DetectionPipelineTests.TheYemeniCommunityRoot_WithBothRailwayJsonAndRenderYaml_AsksNeitherWhichAppItIsFor`.

**Closed for a Dockerfile above the app it builds.** DeployAt's own repository has a root `railway.toml`
naming `src/Dockerfile`, which builds `src/DeployAI.Api` from `src` — in no app's folder, so the deepest-app
rule found nothing and it was asked which of the client, the MCP server and the API the file was for. The
one app detection already builds with that Dockerfile now owns the file (`DetectionPipeline.BuiltFrom`),
version 20. Pinned in
`DetectionPipelineTests.ARootRailwayToml_NamingTheDockerfileThatAlreadyBuildsOneApp_IsThatAppsDeclaration`.

**A server that serves its own website is the app's website too.** The same repository's
`iDaara.Server` builds `../idaara.client` through `SpaRoot`, and the plan paired it with
`idaara.website.client`, a separate site that calls a different server. `Unit.BuiltByManifest` now
records which project builds an SPA folder, and `DetectionPlan.ServesOwnWebsite` keeps another website
out of that server's plan unless the user chose it. Pinned in
`DetectionPlanProjectorTests.AServerThatServesItsOwnSpa_IsNotPairedWithAnotherWebsite`.

**Still open: the question cannot be answered.** It is raised on the `startCommand` field of the
directory the file is in, with app folders as its candidates. So the wizard heads it "Which
startCommand should the repository root use?", and a picked folder is saved as a start command for a
directory with no app, which the next scan refuses ("no longer in the repository") and asks again.
Nothing links the declaration to the chosen app. It needs
a field of its own whose answer re-runs `ApplyDeclarations` with that app as the target.

## What this unlocked

The check that would have prevented the outage on 2026-07-28: **compare the configuration the
deployed ref requires against what the target actually has.** Merging the feed branch brought a
Media module needing `Storage:*`; nothing was set; `AmazonS3Client` threw before `builder.Build()`;
every route died and Coolify gave up after eleven restarts. The migration chain was validated and
the build was green — neither could have caught it.

That check needed two things DeployAI had separately: the ability to read an app's real
configuration files (this document), and the ability to read what a target actually has (the
environment listing, added 2026-07-29). `RequiredConfigurationCheck` is that check; it was a short
piece of work once the resolver existed, and it turns a class of silent production failure into a
line in the deploy log. It is advisory — see `CLAUDE.md` for what it still does not cover.

## Non-goals

- **Not a full repository crawl.** Depth is bounded and paid on every deploy. Nearest-first along a
  short search path, not a tree walk.
- **Not a replacement for explicit configuration.** When a user has told DeployAI the service
  directory, that wins. The resolver fills in what they did not say.
- **Not framework detection.** `RepositoryClassifier` and `ServerBuildProfileDiscovery` keep their
  jobs; they just stop guessing where to look.
- **Not directory ranking.** Deciding which of several sibling directories is the server needs an
  opinion about names that would be wrong for every other caller. See
  [What did not move](#what-did-not-move).
