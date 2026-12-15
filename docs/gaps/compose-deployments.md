# Compose deployments

**Status:** the shape that keeps recurring — a compose target standing for two roles (website +
server) in one persisted record, and Coolify's own compose-specific behavior being different
enough from a single-app deploy that code written for one silently mishandles the other. Two
instances closed 2026-07-31/08-01 while deploying Mirqab end to end; four still open (the fourth, container limits on DeployAt's servers, opened by plan item 6.3).

## Coolify's proxy labels are managed by Coolify; DeployAI corrects only their port

Writing `custom_labels` wholesale is what left two apps unroutable: an empty set to make Coolify
regenerate them stripped every router label. The config sync still never sends the field.

**Since 2026-12-15 DeployAI corrects the port, and only the port** (`IProviderProxyPortRepair`,
`CoolifyProvider.ProxyPort.cs`). Before every non-compose Coolify deploy it reads the saved labels and,
where a `loadbalancer.server.port` or Caddy `{{upstreams N}}` differs from the app's single
`ports_exposes`, rewrites that number and keeps every other line byte for byte. The deploy log says
when it corrected one and when it could not check. A site is also now created on the port DeployAt's
generated Dockerfile serves on, when its build inlines its settings, so a new app has no stale port to
keep. The incident: the notes test app's Vite site was created on the static pack's 80, its first deploy
moved it onto the generated Dockerfile on 3000, Coolify kept the labels for 80, and the site ran healthy
while answering 502 to every visitor. **Verified live 2026-12-15** on that app (deploy 945f5a2b): the
labels were corrected (Traefik and Caddy's `handle_path` form), the deploy log said so, the rebuilt
site answered 200, and a note added in the browser survived a reload. The first live try found two more
bugs, both fixed in f1dd75e: the Caddy `handle_path` form was missed, and the corrected release was then
skipped as unchanged (plan 4.36), so the running container kept its old labels. A release whose port was
corrected is never skipped now. One preflight to the API answered 502 for a few seconds while the site's
new container came up, then 204 on every retry; not investigated further. Compose apps are not touched (their labels come from the
compose file).

The older history follows.
The stale-label problem is still open and has a worked example. Mirqab's app carried a *custom*
label set pinned to `loadbalancer.server.port=80` from the day it was created. Every later
correction — build pack, Node version, port — reached Coolify and none reached the proxy, so the
container ran, the deploy reported success, and every request got 502 from Traefik while nginx
logged no requests at all.

**An empty Labels box is the healthy state**: Coolify regenerates labels from `ports_exposes` on
each deploy, and the app that works has nothing in that box. A custom set is what freezes the
port. Recovery took Coolify's own "Reset Labels to Defaults" *and* a redeploy — one deploy after
the reset was not enough, and the labels stayed empty until the deploy after that.

That recovery is what the port correction above now does on every deploy, without the reset.

## A compose deploy is announced, then quietly reduced to its frontend — closed for the silence, open for the automation

A single-origin compose plan has a website part and a server part that deploy as one Coolify
application, so only one target is created — and nothing recorded that the target *was* a
compose deployment. Every later reader re-derived the shape from a lone Angular website:
`PlanUsesSingleOriginCompose` needs both halves so it answered false, readiness therefore
skipped the compose rules and reported a repository with no `docker-compose.coolify.yml` as
ready, and `SsrWebsiteBuildProvisioner` matched on the website role and switched the application
off Docker Compose onto a Dockerfile build of `client/`. The wizard said "site, API and
database"; what deployed was an Angular bundle, and nothing named the difference.

The target now carries `composeFileLocation`, `composeServerDirectory` and
`composeServerFramework`; the provisioner refuses to touch a compose target; and
`DeployTargetPlanParts` expands the one target back into the two parts it stands for, so every
existing compose check works unchanged.

**The shape, again: decided correctly, persisted incompletely, re-derived from worse information
by the last writer** — the same one behind the stale ConfigJson and the port that fell back to
8080.

**What remains**: the compose file is still produced only by the user pressing "Set up
deployment files", which opens a PR they must merge. That is now *reported* — the plan card
lists the missing file and the deploy refuses with its name — but a plan DeployAI proposed still
cannot be published without a manual step, which by the core rule is a gap and not a workflow.

## Two unfinished implementations of compose generation exist side by side

The one that runs is template-based (`DeploymentTemplates/single-origin-compose/angular-dotnet-coolify`,
six `.tpl` files) and is keyed to exactly one stack: `SingleOriginComposeShape` hardcodes Angular
+ .NET on Coolify. The other is a capability graph — `DeploymentGraph`, `ServiceNode`,
`SingleOriginTransform`, `ResourceWiringTransform`, `ComposeGenerator`, `CoolifyComposePlanner`,
~750 lines — written explicitly to replace that hardcoded gate ("this class contains no
framework names") and referenced by nothing outside its own tests.

Neither is wrong; having both is. The graph is the better answer and the missing link is small —
nothing builds a `DeploymentGraph` from a classification — but until one of them is chosen, a
React + Express repo gets no compose plan at all while the code that would have handled it sits
complete and unreachable.

## Connection-string keys declared only in a compose environment block were never read — closed

`DatabaseRequirementDetector` read `docker-compose.yml` for the postgres/redis *image* (to decide
whether a database is needed at all), but never for the *key name* the app actually asks for. A
compose environment line like `ConnectionStrings__Postgres: "Host=postgres;..."` — the standard
double-underscore env-var form of the config path `ConnectionStrings:Postgres` — was invisible to
detection, so provisioning wired only the generic defaults (`ConnectionStrings__Default`,
`DATABASE_URL`) and the app's own container kept crash-looping on
`ConnectionStrings:Postgres is not configured`, even after the database existed and was reachable.

Found deploying Mirqab, whose `appsettings.json` declares no `ConnectionStrings` section at all —
`Program.cs` reads `Configuration.GetConnectionString("Postgres")` purely from code, with the key
name declared nowhere DeployAI previously looked except the compose file it was already reading
for the image check.

Fixed by teaching `DatabaseRequirementDetector.DetectConnectionStringsFromComposeEnvironment` to
read the same compose content for `ConnectionStrings__X` keys, merging them into the same
`ConnectionStringKeys` list `appsettings.json` scanning already produced. Verified live: re-running
detection against Mirqab returned `connectionStringKeys: ["Postgres"]`, provisioning wired
`ConnectionStrings__Postgres` onto the running app, and the next deploy's log read "This app
logged no errors of its own while starting" where it had previously crash-looped on that exact
line. (`e6e181e`)

## A compose app never received a domain, so its proxy route never existed — closed

Distinct from the stale-labels gap above: this is not a label freeze, it is the domain never
being assigned in the first place. `CoolifyProvider.CreateApplicationAsync` skips domain
assignment entirely for a compose app (`!isCompose` guard) because Coolify rejects
`docker_compose_domains` before the first deploy has parsed the compose file — but nothing ever
came back afterward to assign one. The app's top-level `fqdn` stayed `null` forever, and
Traefik routes a compose app off `docker_compose_domains`, never `fqdn`, so the site returned a
flat `404 page not found` — Traefik's own not-found response — even though both containers had
started cleanly.

The URL DeployAI showed in its own UI (`{uuid}.{server-ip}.sslip.io`) was not proof otherwise: it
came from a `TryResolveApplicationUrlAsync` call that reads `application.Fqdn`, which was empty —
so the value shown had actually resolved to `null` and gone unnoticed downstream.

Fixed with `IComposeDomainAssignment.AssignComposeDomainAsync`, called after every successful
compose deploy of the website role. Passing `domain: null` lets `CoolifyProvider` derive
Coolify's own sslip.io convention (`{uuid}.{server-ip}.sslip.io`) from the connection's own
instance address, rather than depending on `fqdn` ever being populated — the chicken-and-egg that
made a first attempt at this fix silently never fire. Idempotent, so it runs on every deploy
rather than once.

**Two deploys, not one, to see it take effect** — the same lag documented in the stale-labels
gap above, and worth remembering as a general Coolify behavior, not a Mirqab quirk: deploy N
attaches `docker_compose_domains`, but that deploy's own Traefik labels were already generated
before the domain existed; deploy N+1 is the one that actually routes. Verified live against
Mirqab: deploy 1 attached the domain, deploy 2 came up with Traefik correctly serving the app —
the site went from a flat 404 to rendering its full Angular login page, all assets 200. (`5967a81`)

## A compose app on DeployAt's servers runs without the container limits

Plan item 6.3 (owner decision D-T) holds every container on DeployAt's shared servers to 1 CPU and
1 GB of memory, by default (`Platform__DefaultCpus`, `Platform__DefaultMemory`). Coolify writes an
application's `limits_cpus` and `limits_memory` straight into its container, on create and on
every deploy's config sync, and DeployAt sends them there and on every database it creates or
ensures. A compose application is the exception: Coolify takes a compose app's limits from the
compose file, not from the application (docs/research/coolify-api.md §5 item 5), so the same
fields on it would read as applied and change nothing. DeployAt therefore sends none for compose,
and the deploy log says plainly that this app's containers are not limited yet.

This matters only on the shared servers, where one compose stack can starve every other tenant on
the box. Closing it means DeployAt writes `deploy.resources.limits` (or `cpus` / `mem_limit`) onto
each built service of the compose file it generates, idempotently, on every deploy — the same
"DeployAI writes it" kind as the generated Dockerfile. Unverified: whether Coolify keeps a
compose file's own limits when it rewrites the file with its labels, and whether a user's own
compose file (which DeployAt does not regenerate) should be refused on the platform or patched
through a pull request.

## Non-goals

- **Not a fix for a hand-written compose file's own env-var conventions.** A `docker-compose.coolify.yml`
  that intentionally omits mapping flat provider-UI variable names onto the nested config keys an
  app reads (deferring entirely to "set the real keys directly in the provider's UI," as Mirqab's
  own file documented) is an app-level authoring choice, not a DeployAI detection gap — see the
  `diagnose-coolify-deploy` skill for how to recognize this shape when a container is unhealthy
  despite "correct-looking" environment variables.
