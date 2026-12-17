# Coolify v4 API and capabilities: research for DeployAt

Researched 2026-12-08 against **Coolify v4.7.10** (released 2026-11-28). Sources: `coollabsio/coolify` `main` at
`41fe331` (2026-12-07), its `openapi.yaml`, `routes/api.php`, the API controllers, the `Application` model and
`ApplicationDeploymentJob`, and `coollabsio/coolify-docs` `main` at `eea04c3` (2026-12-04). Where a feature is new I
give the first release whose `openapi.yaml` contains it. I checked this by diffing the spec at tags v4.0.0
(2026-04-27), v4.1.0 (05-18), v4.2.0 (07-19), v4.3.0 (08-12), v4.4.0 (10-06), v4.5.0 (10-23), v4.6.0 (11-02) and
v4.7.10. `CHANGELOG.md` in the repo only goes back to v4.6.0.

Confidence markers used throughout:
- **[src]**: read in controller, model or job source. Highest confidence.
- **[spec]**: present in `openapi.yaml`, but I did not trace it through the code.
- **[docs]**: stated in coolify-docs.
- **[unverified]**: inference, or something no source settled.

> **Check the instance version first.** Many of the endpoints below are recent: rollback in v4.3, previews in v4.4,
> scoped tokens in v4.6, `cancel_previous` in v4.7. DeployAt should call `GET /api/v1/version` and feature-gate on it,
> not assume the newest API. All paths below are relative to `/api/v1`.

---

## 1. Resource model

- **Team** owns everything: servers, private keys, sources (GitHub Apps), projects, notification settings and shared
  variables. Every API token is bound to one team (`api.token.team` middleware) **[src]**. Teams cannot be created over
  the API; there is only `GET /teams`, `GET /team` and `PATCH /team` **[src routes]**.
- **Project** → **Environment** (for example `production`) → **Resources**. The resources are an `Application`, a
  `Service` (a one-click template or a raw compose stack, with child `ServiceApplication` and `ServiceDatabase`), or a
  standalone database (`StandalonePostgresql`, `StandaloneMysql`, `StandaloneMariadb`, `StandaloneMongodb`,
  `StandaloneRedis` (also Valkey), `StandaloneKeydb`, `StandaloneDragonfly`, `StandaloneClickhouse`, and
  `StandaloneSqlite`, which is new on main).
- **Server** is a host reached over SSH with a **PrivateKey**. Each server has `ServerSetting`: `server_role`
  (`deployment|build|both`), `concurrent_builds` (default 2), `deployment_queue_limit` (default 25),
  `dynamic_timeout` (default 3600 s), `wildcard_domain`, and settings for Sentinel, log drains and Docker cleanup
  **[src migrations, spec]**.
- **Destination** (`StandaloneDocker`, or the deprecated `SwarmDocker`) is *one Docker network on one server*. Every
  server gets a default destination named `coolify` whose network is also `coolify` (`Server::defaultStandaloneDockerAttributes`)
  **[src]**. A resource belongs to exactly one destination. An application can additionally be attached to other
  servers' destinations ("additional servers").
- **Source**: a GitHub App (`github_apps`), GitLab App, Gitea App, or a deploy key, which is a PrivateKey.
- **EnvironmentVariable** is polymorphic over application, service and database. It carries `is_preview`,
  `is_buildtime`, `is_runtime`, `is_literal`, `is_multiline` and `is_shown_once`. Shared variables live at four
  levels (team, project, environment and server) and are referenced as `{{team.KEY}}` and so on.
- **LocalPersistentVolume** (`type: persistent`, a named Docker volume) and **LocalFileVolume** (`type: file`, a
  file or directory bind mount). Both are exposed as "storages".
- **ScheduledTask** is a cron command `docker exec`'d into a running container of an application or service.
- **ApplicationDeploymentQueue** is one deployment row. It holds `deployment_uuid`, `commit`, `status`
  (`queued|in_progress|finished|failed|cancelled-by-user|skipped`), `pull_request_id`, `rollback`, `force_rebuild`,
  `is_api`, `is_webhook`, `logs`, `configuration_diff` and `commit_message` **[src enum, spec]**.
- **ApplicationPreview** is one pull-request preview: `pull_request_id`, `fqdn`, `docker_compose_domains` and status.

```mermaid
classDiagram
    Team "1" --> "*" Project
    Team "1" --> "*" Server
    Team "1" --> "*" PrivateKey
    Team "1" --> "*" GithubApp
    Team "1" --> "*" ApiToken : scoped to team, project, environment or resource (v4.6+)
    Project "1" --> "*" Environment
    Environment "1" --> "*" Application
    Environment "1" --> "*" Service
    Environment "1" --> "*" StandaloneDatabase
    Server "1" --> "*" Destination : Docker network (default coolify)
    Server --> PrivateKey : SSH
    Server --> ServerSetting : role, queue limit, concurrent_builds
    Application --> Destination : primary
    Application --> "*" Destination : additional servers
    Service --> Destination
    StandaloneDatabase --> Destination
    Application --> GithubApp : source (or deploy key or public)
    Application "1" --> "*" EnvironmentVariable : production and is_preview rows
    Application "1" --> "*" LocalPersistentVolume
    Application "1" --> "*" LocalFileVolume
    Application "1" --> "*" ScheduledTask
    Application "1" --> "*" ApplicationPreview : one per PR
    Application "1" --> "*" ApplicationDeploymentQueue : deployments
    Service "1" --> "*" ServiceApplication
    Service "1" --> "*" ServiceDatabase
    Service "1" --> "*" ScheduledTask
    class Application {
      uuid
      build_pack: nixpacks|railpack|static|dockerfile|dockercompose|dockerimage
      git_repository
      git_branch
      git_commit_sha = HEAD
      ports_exposes
      fqdn
      health_check_*
      limits_*
    }
    class ApplicationDeploymentQueue {
      deployment_uuid
      commit
      status
      pull_request_id
      rollback
    }
```

---

## 2. Endpoint catalogue

"DeployAt" means DeployAt calls the endpoint today, per `src/DeployAI.Providers/Coolify/*.cs`. "since" is the first
tagged spec containing the endpoint; v4.0.0 means it already existed at the first stable release.

### 2.1 Applications: create

| Method / path | Required | Status |
|---|---|---|
| `POST /applications/public` | `project_uuid, server_uuid, git_repository, git_branch, build_pack` (+ `environment_name` or `environment_uuid`) | **DeployAt** |
| `POST /applications/private-github-app` | the above + `github_app_uuid` | **DeployAt** |
| `POST /applications/private-deploy-key` | the above + `private_key_uuid` | unused |
| `POST /applications/private-gitea-app` | + `gitea_app_uuid` | unused (v4.7) |
| `POST /applications/dockerfile` | `project_uuid, server_uuid, dockerfile` (base64, no git) | unused |
| `POST /applications/dockerimage` | `project_uuid, server_uuid, docker_registry_image_name` (+ `docker_registry_image_tag`) | unused |
| ~~`POST /applications/dockercompose`~~ | **Removed after v4.0.0** **[spec diff]**. Use `build_pack=dockercompose` on a git create, or `POST /services` with `docker_compose_raw` | n/a |

`build_pack` enum: `nixpacks, railpack, static, dockerfile, dockercompose`. `railpack` was added in v4.1.0, and
`dockerimage` is only set by the dockerimage endpoint **[spec]**.

**Important create/update fields** **[spec + `$allowedFields` in `ApplicationsController.php` ~L1621 and L3675]**:

| Group | Fields |
|---|---|
| Placement | `project_uuid, environment_name / environment_uuid, server_uuid, destination_uuid` (required when the server has more than one destination) |
| Git | `git_repository, git_branch, git_commit_sha` (default `HEAD`), `git_https_username/password` (v4.6), `is_git_submodules_enabled, is_git_lfs_enabled, is_git_shallow_clone_enabled`, `watch_paths` (glob list; webhook pushes outside it do not deploy) |
| Build | `build_pack, base_directory, publish_directory, dockerfile_location, dockerfile_target_build` (v4.6), `docker_compose_location, docker_compose_custom_build_command, docker_compose_custom_start_command, docker_compose_raw` (create only, base64), `install_command, build_command, start_command, is_static, is_spa, static_image` (`nginx:alpine`), `custom_nginx_configuration` (base64, accepted by the controller but missing from the spec), `disable_build_cache, inject_build_args_to_dockerfile, include_source_commit_in_build, include_network_hosts_in_build` (v4.7), `use_build_server, use_build_secrets, docker_registry_image_name/tag` |
| Network / routing | `ports_exposes` (comma-separated numbers; the first one is the proxy target), `ports_mappings` (host:container; **disables rolling updates**), `domains` (comma-separated URLs, e.g. `https://a.com:3000`), `docker_compose_domains` (array of `{name, domain}`), `autogenerate_domain`, `force_domain_override`, `redirect` (`www|non-www|both`), `is_force_https_enabled, is_gzip_enabled, is_stripprefix_enabled, is_permanent_redirect_enabled, traefik_certificate_resolver`, `custom_labels`, `is_container_label_readonly_enabled` (v4.6, default true: Coolify regenerates labels from the domains), `is_container_label_escape_enabled, custom_network_aliases` (controller only), `connect_to_docker_network` (compose: join the destination network), `noindex_domains`, `is_http_basic_auth_enabled` + `http_basic_auth_*` |
| Health | `health_check_enabled` (**default false** since migration `2024_07_19 disable_healtcheck_by_default`. Since v4.5.1 an enabled Coolify check *replaces* a Dockerfile `HEALTHCHECK`; before that the Dockerfile one won), `health_check_type` (`http|cmd`; in the controller and model, not the spec), `health_check_command, health_check_path, _port, _host, _method, _scheme, _return_code, _response_text, _interval` (default 5), `_timeout, _retries` (default 10), `_start_period` (default 5) |
| Release | `pre_deployment_command(+_container), post_deployment_command(+_container), stop_grace_period` (default 30 s), `rolling_update_drain_seconds` (v4.6, default 5, max 300), `is_consistent_container_name_enabled` (**disables rolling updates**), `custom_internal_name, custom_container_name_prefix, max_restart_count` (crash-loop limit) |
| Limits | `limits_memory, limits_memory_swap, limits_memory_swappiness, limits_memory_reservation, limits_cpus, limits_cpuset, limits_cpu_shares` (all default `"0"`, which means unlimited), `is_gpu_enabled, gpu_*`, `custom_docker_run_options` (parsed into compose: `--cap-add`, `--device`, `--privileged`, `--security-opt`, `--sysctl`, `--ulimit`, `--tmpfs`, `--shm-size`, `--gpus`, …) |
| Lifecycle | `instant_deploy, is_auto_deploy_enabled, is_preview_deployments_enabled, is_pr_deployments_public_enabled, preview_url_template, is_auto_cancel_queued_deployments_enabled / _building_` (v4.7), `docker_images_to_keep` (default 2, the rollback depth), `is_preserve_repository_enabled, is_raw_compose_deployment_enabled, is_image_scan_enabled` (v4.7), `redact_all_env_values_in_logs, include_coolify_default_variables, is_log_drain_enabled` |

### 2.2 Applications: other

| Method / path | Key params | Status |
|---|---|---|
| `GET /applications` | list (with `tag` filter) | **DeployAt** |
| `GET /applications/{uuid}` | | **DeployAt** |
| `PATCH /applications/{uuid}` | any field above except create-only ones | **DeployAt** |
| `DELETE /applications/{uuid}` | `delete_configurations, delete_volumes, docker_cleanup, delete_connected_networks, delete_backups` | **DeployAt** (all true) |
| `POST /applications/{uuid}/start` | `force, instant_deploy`. **This is a deploy, not a docker start** (`action_deploy`) | **DeployAt** (start/stop/restart) |
| `POST /applications/{uuid}/stop`, `/restart` | | **DeployAt** |
| `GET /applications/{uuid}/logs` | `lines` (≤10000 or `all`), `show_timestamps` (v4.2), `service_name` (v4.4, compose service) | **DeployAt** (`lines` only) |
| `GET /applications/{uuid}/previews/{pr}/logs` | same | unused (v4.4) |
| `GET /applications/{uuid}/rollback-images` | returns `{current, images:[{tag, created_at, is_current, source: local|registry}]}` | `CoolifyProvider.ListRetainedImagesAsync` (v4.3, plan 4.3; unverified live) |
| `POST /applications/{uuid}/rollback` | body `{commit}` only | `CoolifyProvider.RollbackToCommitAsync` (v4.3, plan 4.3; 422 = Rejected; whether the answer carries a `deployment_uuid` is unverified live) |
| `POST /applications/{uuid}/move` | `environment_uuid` | unused (v4.2) |
| `POST /applications/{uuid}/migrate` | `destination_uuid, migrate_volumes` (cross-server) | unused (v4.3) |
| `POST /applications/{uuid}/clone` | `destination_uuid, name, clone_volumes` | unused (v4.3) |
| `GET/POST/DELETE /applications/{uuid}/destinations[/{dest}]` | additional servers | unused (v4.3) |
| `GET/POST/DELETE /applications/{uuid}/tags` | tags are what `POST /deploy?tag=` targets | unused |
| `GET/POST/DELETE /applications/{uuid}/dns[/replace\|/{hostname}]` | Cloudflare DNS record management via an integration token | unused (v4.6) |
| `GET /applications/{uuid}/vulnerabilities` | image scan results | unused (v4.7) |
| `GET/PATCH/DELETE /{applications\|services\|databases}/{uuid}/secret-manager...` | Doppler, Infisical or Vault references | unused (v4.6+) |

### 2.3 Deploy and deployments

| Method / path | Key params | Status |
|---|---|---|
| `POST /deploy` | `uuid` (CSV) **or** `tag` (CSV), `force` (no cache, and never reuse an image), `pr` / `pull_request_id`, `docker_tag` (dockerimage previews only), `cancel_previous` = `none|queued|building` (v4.7). Query string or JSON body. `cancel_previous` is declared `in: query`; present in `DeployController.php` at tag v4.7.0, absent at v4.6.0; an unknown value is a 400; it cancels only older webhook/API/MCP deployments, never manual, restart or rollback ones | **DeployAt** (`uuid`, sometimes `force`; `?cancel_previous=queued` on pipeline deploys to v4.7+, plan 4.32, never on restore or rollback) |
| `GET /deployments` | **only currently running** (queued/in-progress) deployments | unused |
| `GET /deployments/{uuid}` | status, logs (a JSON string), commit, … | **DeployAt** |
| `GET /deployments/applications/{uuid}` | `skip, take` (default 10): history | unused |
| `POST /deployments/{uuid}/cancel` | returns `cancelled-by-user`. A deployment that is already replacing containers cannot be cancelled | unused |

**There is no `commit` parameter on `/deploy`** **[src `DeployController::deploy`]**. `queue_application_deployment()`
uses `$commit ?: ($application->git_commit_sha ?: 'HEAD')` **[src `bootstrap/helpers/applications.php:27`]**. Ways to
deploy an exact commit:

1. **`PATCH /applications/{uuid} {git_commit_sha: "<sha>"}`, then `POST /deploy?uuid=`**. This works for any
   fetchable SHA. The clone does `fetch --depth=1 origin <sha>`, then falls back to `--unshallow` if the commit is
   not a branch tip **[src `Application::setGitImportSettings`]**. Caveats:
   - `git_commit_sha` is **persistent app state**, so every later API, UI or restart deploy builds the same SHA until
     it is reset to `HEAD`.
   - Two concurrent "deploy SHA X" and "deploy SHA Y" calls race on one column. Serialize them per app.
   - Webhook auto-deploys pass the pushed SHA explicitly, so a pinned SHA does not block them.
   - Dedup: an identical `(app, commit, pr)` that is already queued or in progress returns `skipped` along with the
     *existing* `deployment_uuid` (fixed in v4.7.10: before that it returned a uuid that did not exist).
2. **`POST /applications/{uuid}/rollback {commit}`**. This queues `rollback=true` with an explicit commit, so app
   state is not mutated. But it is accepted only if the commit is in `rollback-images` or is a previously
   **successful, non-preview, non-rollback** deployment's commit (`GetRollbackImages::allowsRollbackTo`). New SHAs are
   rejected with 422.
3. Previews: `POST /applications/{uuid}/previews {pull_request_id, commit}` deploys a specific SHA for a PR.

**Image tagging and build skipping** **[src `ApplicationDeploymentJob::generate_image_names`, `should_skip_build`]**:
- Production git builds are tagged `{docker_registry_image_name or app uuid}:{commit}` (build stage
  `:{commit}-build`). When `commit` is `HEAD`, the job first resolves the branch head with `git ls-remote`
  (`check_git_if_build_needed`), so the tag is a real SHA.
- Previews are tagged `:pr-{id}-…`. Applications with an inline Dockerfile (`/applications/dockerfile`) are always
  `:latest`, so there is no per-commit history. Compose builds tag each built service `{uuid}_{service}:{commit}`.
- Unless `force` (or `disable_build_cache`) is set, the job runs `docker images -q <tag>`, pulling from the registry
  when one is configured. If the image exists **and** `pendingDeploymentConfigurationDiff()->requiresBuild()` is false,
  it logs *"No build configuration changed & image found … Build step skipped."* and goes straight to the rolling
  update. Build-time secret references force a rebuild.
- **Consequence for DeployAt:** `CoolifyProvider.TriggerDeploymentAsync` sends `force=true` for frameworks that inline
  env vars at build time. That defeats image reuse for those apps. It is correct while their env changes, but it
  makes rollback rebuild from source.
- Retention: `docker_images_to_keep` (default 2) commit images are kept by Docker cleanup, so rollback depth on the
  server is about 2 unless a registry is configured. With `docker_registry_image_name` set, each successful deploy
  pushes `<image>:<commit>`, and the last 10 registry deployments are listed as rollback targets.

### 2.4 Environment variables

| Method / path | Fields | Status |
|---|---|---|
| `GET /applications/{uuid}/envs` | returns production **and** preview rows | **DeployAt** |
| `POST /applications/{uuid}/envs` | `key, value, is_preview, is_literal, is_multiline, is_shown_once`. The controller also accepts `is_runtime, is_buildtime, comment` (missing from the spec) | unused |
| `PATCH /applications/{uuid}/envs` | update by key | unused |
| `PATCH /applications/{uuid}/envs/bulk` | `data: [{key, value, is_preview, is_literal, is_multiline, is_shown_once, is_runtime, is_buildtime, comment}]`. Upsert: the find is scoped to `is_preview` | **DeployAt** |
| `DELETE /applications/{uuid}/envs/{env_uuid}` | | **DeployAt** |
| same set under `/services/{uuid}/envs`, `/databases/{uuid}/envs` | | unused |
| `/team/envs`, `/projects/{uuid}/envs`, `/projects/{uuid}/environments/{env}/envs`, `/servers/{uuid}/envs` | shared variables (v4.3) | unused |

- The build-time flag is **`is_buildtime`**, not `is_build_time`. `is_runtime` and `is_buildtime` both default to
  true when omitted **[src ~L4538]**.
- **Every production variable created on an Application auto-creates an `is_preview=true` copy with the same key and
  value** (`EnvironmentVariable::created` hook) **[src `app/Models/EnvironmentVariable.php:152`]**. This is a
  **probable explanation for the CLAUDE.md gap "a brand-new app is born with duplicate variables (14)".** The rows are
  not duplicates. They are the preview twins of 7 production keys, so any reader of `GET /envs` that ignores
  `is_preview` sees each key twice **[unverified against DeployAt's data]**. It also means previews inherit production
  secrets unless DeployAt overwrites the preview rows.

### 2.5 Storages, scheduled tasks and backups

| Method / path | Fields | Status |
|---|---|---|
| `GET/POST/PATCH /applications/{uuid}/storages`, `DELETE …/{storage_uuid}` | `type` (`persistent|file`), `name` (volume name), `mount_path`, `content` (file), `is_directory`, `fs_path` (host path; an absolute path outside the resource directory needs the deploy ability). PATCH: `uuid/id, type, is_preview_suffix_enabled, name, mount_path, content` | unused |
| same for `/databases/…/storages`, `/services/…/storages` | | unused |
| `PUT/DELETE …/storages/{id}/backups`, `POST …/backups/run` | volume backup schedule to S3 (v4.3) | unused |
| `GET/POST /applications/{uuid}/scheduled-tasks`, `PATCH/DELETE …/{task_uuid}`, `GET …/executions`, `POST …/execute` (v4.3) | `name, command, frequency` (cron or `every_minute|hourly|daily|weekly|monthly|yearly|@…`), `container` (compose service), `timeout` (default 300), `use_shell`, `enabled` | unused |
| same under `/services/{uuid}/scheduled-tasks` | | unused |

Scheduled tasks are `docker exec <container> <command>` into the **running** app container. They do not start a fresh
one-off container, so a task fails while the app is down. They are tracked with `consecutive_failures`,
`failing_since` and `disabled_reason` **[src `ScheduledTaskJob.php:207`]**.

### 2.6 Databases

| Method / path | Notes | Status |
|---|---|---|
| `POST /databases/postgresql` | `server_uuid, project_uuid, environment_*, destination_uuid, postgres_user/password/db, postgres_initdb_args, postgres_host_auth_method, postgres_conf, image, is_public, public_port, public_port_timeout, limits_*, instant_deploy, tags` | **DeployAt** |
| `POST /databases/redis` | `redis_password, redis_conf, …` (Redis or Valkey image) | **DeployAt** |
| `POST /databases/{mysql,mariadb,mongodb}` | placement as postgresql + `name, image, instant_deploy`; mysql: `mysql_database, mysql_user, mysql_password, mysql_root_password, mysql_conf`; mariadb: `mariadb_database, mariadb_user, mariadb_password, mariadb_root_password, mariadb_conf`; mongodb: `mongo_initdb_database, mongo_initdb_root_username, mongo_initdb_root_password, mongo_conf` (no app-user field) | **DeployAt** (plan 3.27: sends database/user names, leaves passwords to Coolify; field names from the spec, unverified live) |
| `POST /databases/{keydb,dragonfly,clickhouse,sqlite}` | engine-specific credential and conf fields | unused (sqlite is new on main) |
| `GET /databases`, `GET /databases/{uuid}` | | **DeployAt** |
| `PATCH /databases/{uuid}` | all engine fields + `is_public, public_port, public_port_timeout, health_check_*` (databases gained health checks in 2026-05), `limits_*` | **DeployAt** (plan 6.3: `limits_cpus`/`limits_memory` on DeployAt's own servers, every ensure that finds an existing database; unverified live, and assumed to apply only at the next container start) |
| `DELETE /databases/{uuid}` | same cleanup flags as applications | **DeployAt** |
| `POST /databases/{uuid}/{start,stop,restart}`, `GET …/logs` (v4.2) | | unused |
| `GET/POST /databases/{uuid}/backups`, `PATCH/DELETE …/{backup_uuid}`, `GET …/executions` | scheduled `pg_dump` and similar to local disk or S3 | unused |
| `POST /databases/{uuid}/imports/uploads`, `POST …/imports`, `GET …/imports/{id}` | restore from upload | unused |
| `POST /databases/{uuid}/{move,migrate,clone}` | | unused |

**Public port:** `is_public=true` + `public_port` starts a sidecar `{uuid}-proxy` nginx stream container that publishes
the port on the host. It listens on IPv6 as well when the network has it **[src `StartDatabaseProxy.php`]**.
`public_port_timeout` sets the idle timeout. Otherwise the database is reachable only by its container name (its
`uuid`) on its destination network.

### 2.7 Services (one-click and raw compose)

| Method / path | Notes | Status |
|---|---|---|
| `POST /services` | `type` (template slug, e.g. `plausible`) **or** `docker_compose_raw` (base64), `server_uuid, project_uuid, environment_*, destination_uuid, instant_deploy, connect_to_docker_network, urls[]` (per-container domains), `force_domain_override, tags` | unused |
| `GET /services`, `GET/PATCH/DELETE /services/{uuid}` | PATCH: `name, description, instant_deploy, connect_to_docker_network, docker_compose_raw, urls, …`. Since v4.7, `docker_compose_raw` is validated with `docker compose config` on the server and rejected with 422 | unused |
| `POST /services/{uuid}/{start,stop,restart}`; `GET /services/{uuid}/logs?sub_service_name=` | | unused |
| `GET/PATCH /services/{uuid}/applications/{app_uuid}`, `/databases/{db_uuid}` + `…/logs`, `…/start\|stop\|restart` (v4.2) | per-container control inside a stack | unused |

Deploying a service through `/deploy?uuid=` calls `StartService` with pulled images. **No build and no rolling update
happen.**

### 2.8 Servers, keys, destinations, cloud providers

| Method / path | Fields | Status |
|---|---|---|
| `GET /servers`, `GET /servers/{uuid}` | | **DeployAt** (list) |
| `POST /servers` | `name, description, ip, port, user, private_key_uuid, server_role` (`deployment|build|both`), `is_build_server` (deprecated), `instant_validate, proxy_type` (`traefik|caddy|none`), `ssh_host_key` | unused |
| `PATCH /servers/{uuid}` | + `concurrent_builds, dynamic_timeout, deployment_queue_limit, wildcard_domain, public_ipv4/6, connection_timeout, server_timezone, disk thresholds` | unused |
| `POST /servers/{uuid}/validate` | `install=true` dispatches `ValidateAndInstallServerJob` (installs Docker and starts the proxy; needs the deploy ability). Asynchronous: returns 201 | unused (v4.2) |
| `GET /servers/{uuid}/resources`, `GET /servers/{uuid}/domains` | | unused |
| `GET/PATCH /servers/{uuid}/proxy`, `PUT …/proxy/configuration`, `POST …/proxy/restart` (v4.3) | Traefik/Caddy config | unused |
| `GET/PATCH /servers/{uuid}/{docker-cleanup,sentinel,log-drains,cloudflare-tunnel,image-scanning}` | | unused |
| `GET/POST /servers/{uuid}/registries`, `…/{registry}/check`, `DELETE` (v4.4) | `docker login` on a server | unused |
| `POST /servers/{uuid}/migrate`, `/servers/import`, `GET …/transfer` | move a server between Coolify instances | unused |
| `GET/POST /security/keys`, `GET/PATCH/DELETE /security/keys/{uuid}` | `private_key` (PEM), `name, description` | unused |
| `GET /destinations`, `GET/PATCH/DELETE /destinations/{uuid}`, `GET/POST /servers/{uuid}/destinations` (v4.2) | create: `network` (new network name; must not exist), `name, type` (`standalone|swarm`) | unused |
| `GET/POST /cloud-tokens`, `…/{uuid}`, `POST …/validate` | `provider` (`hetzner|digitalocean|vultr|hostinger`), `token, name` | unused |
| `GET /hetzner/{locations,server-types,images,ssh-keys,firewalls,networks}` | proxied Hetzner catalogue | unused (v4.0; firewalls and networks v4.2) |
| `POST /servers/hetzner` | `cloud_provider_token_uuid, location, server_type, image` (int id), `private_key_uuid, name, enable_ipv4/6, enable_backups, hetzner_ssh_key_ids, hetzner_firewall_ids, hetzner_network_ids, cloud_init_script, instant_validate` (default true with the deploy ability) | unused |
| `POST /servers/{digitalocean,vultr,hostinger}` | analogous | unused |

### 2.9 Sources, projects, teams, tokens, misc

| Method / path | Notes | Status |
|---|---|---|
| `GET /github-apps` | | **DeployAt** |
| `POST /github-apps` | **Registers an *existing* GitHub App**. Required: `name, html_url, app_id, installation_id, client_id, client_secret, private_key_uuid` (+ `api_url, organization, webhook_secret, custom_user, custom_port, is_system_wide`). The app itself must already exist on GitHub. DeployAt could run GitHub's manifest flow itself, then POST the result. `PATCH/DELETE /github-apps/{id}` | unused |
| `GET /github-apps/{id}/repositories`, `…/repositories/{owner}/{repo}/branches` | | unused |
| `GET/POST /gitlab-apps`, `GET /gitea-apps` | | unused |
| `GET /projects`, `POST /projects` (`name, description`) | **DeployAt uses both.** CLAUDE.md's gap "can't create a Coolify project" is out of date: `CreateCoolifyProjectAsync` POSTs `/projects` | **DeployAt** |
| `GET/PATCH/DELETE /projects/{uuid}`, `GET /projects/{uuid}/{env}` | | partly |
| `GET /projects/{uuid}/environments` (DeployAt), `POST` (`name`), `PATCH/DELETE …/{env}` | | **DeployAt** (GET) |
| `GET /resources` | every resource of the team | unused |
| `GET /teams`, `/teams/{id}`, `/teams/{id}/members`, `GET/PATCH /team`, `/team/members` | read only; **no team or token creation API** | unused |
| `GET/PATCH /notifications/{email,discord,slack,telegram,pushover,webhook}` | outgoing team webhook: `webhook_url` + per-event booleans (`deployment_success/failure, status_change, restart_limit_reached, backup_*, scheduled_task_*, server_*`, …). The payload carries `event, application_uuid, deployment_uuid, …`. **It is not signed** (`SendWebhookJob` posts plain JSON) | unused |
| `GET /version`, `GET /health` | | **DeployAt** (health) |
| `POST /mcp/enable\|disable` | built-in MCP server toggle | unused |
| `GET /audit-events`, `GET /vulnerabilities` | | unused |

**Inbound webhooks** (`routes/webhooks.php`, outside `/api`): `POST /webhooks/source/github/events` (GitHub App),
`…/github/events/manual` (repo webhook + `manual_webhook_secret_github`), and the GitLab, Gitea and Bitbucket
equivalents. The deploy webhook URL `GET|POST /api/v1/deploy?uuid=…` with a Bearer token is the generic CI hook.

**Rate limits** **[src `RouteServiceProvider`, `config/api.php`]**: `throttle:api` is **200 requests per minute keyed
by user id** (env `API_RATE_LIMIT`). All tokens of one Coolify user share one bucket. `/api/health` has its own
1000 per minute. There is also a **failed-request limit** **[docs `api/rate-limits.mdx`]**: 30 failed requests per
minute *per token* answers everything with 429 for 1 minute, escalating to 5 and then 15 minutes within an hour, and
notifies the team. It counts 401 and 403, plus 404 only *without* a Bearer token. A read-only token that keeps hitting
403 on writes (the CLAUDE.md "read-only token validates green" gap) would lock itself out. The deployment queue
returns **429** with `Retry-After: 60` when a server's `deployment_queue_limit` (default 25 queued) is reached.

**Token abilities** **[src `ApiTokens.php`]**: `read, read:sensitive, write, write:sensitive, deploy, delete, root`. Since
**v4.6.0** a token can also be scoped to selected projects, environments or resources, and can expire. A token never
has more access than its owner. Tokens are created **only in the UI** (Keys & Tokens → API Tokens).

---

## 3. Preview deployments

**[docs `applications/deployments/preview-deployments.mdx`, src `ApplicationPreviewsController`, `DeployController`]**

- **Trigger:** a PR opened, reopened or pushed sends a GitHub App or repo webhook. Coolify then queues a deploy of
  `pull/{id}/head` (GitLab: `merge-requests/{id}/head`). The preview is removed when the PR closes or merges, along
  with its containers, networks and the volumes Coolify created for it. With a GitHub App source, Coolify posts and
  updates a PR comment containing the URL.
- **Access:** `is_pr_deployments_public_enabled=false` (default, "Repository members only") blocks forks unless the
  author is an owner, member or collaborator. Public previews get no preview variable whose value equals production
  (v4.7.7+).
- **URL template:** `preview_url_template`, default `{{pr_id}}.{{domain}}`. Placeholders are `{{pr_id}}`,
  `{{random}}` and `{{domain}}`. Wildcard DNS (`*.preview.example.com`) is needed. Per-preview domains are set with
  `PATCH /applications/{uuid}/previews/{pr} {domains | docker_compose_domains, force_domain_override}`.
- **What is cloned:** only the application. A non-compose preview is a container named `<uuid>-pr-<id>` with image
  `:pr-<id>`, files under `/data/coolify/applications/<uuid>-pr-<id>`. **Rolling updates are disabled for previews**:
  stop, then start. A compose preview runs as its own compose project and network, so its `db` service is a separate
  container with its own volumes. That changes with `connect_to_docker_network` or `external` networks, where `db`
  resolves to *production*; use `${SERVICE_NAME_DB}` there. A preview's compose file comes from the PR branch only
  for members-only, same-repo, webhook-received PRs. API-created previews use the base branch's file.
- **Databases:** standalone databases are **not** cloned or branched. A non-compose preview talks to whatever its
  preview env vars say. Because production variables auto-create preview twins (§2.4), **by default a preview points
  at the production database**. Members-only previews also fall back to production runtime values for missing preview
  keys. A per-PR database is DeployAt's job: create a DB via `POST /databases/...`, write preview env rows, and delete
  the DB on close.
- **API controls (v4.4+):** `GET/POST /applications/{uuid}/previews` (`pull_request_id`, `pull_request_html_url`,
  `git_type` (`github|gitlab|gitea|bitbucket`), `commit`, `docker_tag`, `force`, `instant_deploy=false` to create
  without deploying), `GET/PATCH/DELETE …/previews/{pr}`, `GET …/previews/{pr}/logs`, and
  `POST /deploy?uuid=…&pr=<id>`, which **requires the preview row to already exist** ("Pull request N not found").
  Preview env vars are the `is_preview=true` rows. Opening a preview through `/deploy` needs the write ability as well
  as deploy.

---

## 4. Health checks and rolling updates

**[src `ApplicationDeploymentJob::rolling_update`, `health_check`, `stop_running_container`; docs
`rolling-updates.mdx`, `health-checks.mdx`]**

Sequence for an eligible application (nixpacks, railpack, static, dockerfile or dockerimage, on a non-swarm server):

1. `docker compose up` starts the new container next to the old one. Container names carry a deploy timestamp.
2. If a health check exists (Coolify `health_check_enabled`, or a Dockerfile `HEALTHCHECK` when the Coolify one is
   disabled), wait `health_check_start_period`, then poll `docker inspect .State.Health.Status` up to
   `health_check_retries` times, every `health_check_interval` seconds. `healthy` succeeds. `unhealthy`, or still
   `starting` after the retries run out, fails.
3. On healthy, wait `rolling_update_drain_seconds` (default 5), so Traefik routes the new container. This is skipped
   when the proxy labels changed. Then stop the old containers with `stop_grace_period` and remove them.
4. On unhealthy: *"New container is not healthy, rolling back to the old container"*. The new container is stopped
   **and removed**, the old one keeps serving, and the deploy is marked failed. Its last 100 log lines go into the
   **deployment log** (`query_logs`), not into anything `/logs` can read afterwards.

Exact semantics and when downtime happens:

| Situation | Behaviour |
|---|---|
| **No health check** (the default: `health_check_enabled=false` and no Dockerfile HEALTHCHECK) | The new container counts as healthy as soon as it starts (`markNewVersionHealthy(true)`). The old one stops after the drain time. **No health gating**: a container that crashes 2 s after start replaces a working one. |
| HTTP check | Runs **inside** the container with curl or wget. If neither exists, the container is unhealthy and the deploy fails. 2xx and 3xx pass, `health_check_return_code` can whitelist another code, `health_check_response_text` must be contained (enforced only since v4.7.7). |
| CMD check (`health_check_type=cmd`) | `health_check_command`, with a restricted charset (no shell operators). |
| `ports_mappings` set (host port published) | **Stop first, then start: downtime.** |
| `is_consistent_container_name_enabled` / `custom_internal_name` | Stop first: downtime. |
| `--ip/--ip6` in `custom_docker_run_options` | Stop first: downtime. |
| PR preview | Stop first: downtime, for the preview only. |
| **Docker Compose build pack** | `stop_running_container(force: true)`, then `docker compose up`: **always downtime**. The Coolify health-check UI does not apply; per-service compose `healthcheck` is used for status only, and `exclude_from_hc: true` exempts one-shot services. |
| Services (`/services`) | `StartService`: pull and `compose up`, which recreates changed containers: downtime. |
| Docker Swarm | `docker stack deploy` start-first. Swarm is **deprecated** (removed in v5; no new Swarm setups). |
| Build skipped (image for the commit exists) | Still a full rolling update of the reused image. |

Traefik also drops unhealthy containers from routing when a health check exists, which can produce
"No available server" or 404 **[docs]**.

**Migration step:** `pre_deployment_command` runs **in the currently running (old) container**, during the prepare
phase and *before* the build. It is skipped on the first deploy, when no container exists, and its failure fails the
deploy. `post_deployment_command` runs in the new container *after* the old one has been removed, and its failure is
only logged **[src L3795, L7140, L781]**. Neither one is a "run migrations on the new image before it takes traffic"
step. The reliable pattern is an entrypoint migration in the image, gated by the health check, which matches what
DeployAt already generates for .NET.

### 4.1 Container failure signals

**[src v4.7.10, commit `f55221789d`: `GetContainersStatus`, `ComplexStatus`, the `Application` model and
`ApplicationDeploymentJob`]**

What `GET /api/v1/applications/{uuid}` says about the app's containers after a deploy, and what it does not.
DeployAt reads these once a deploy Coolify called finished, to produce the `crash_loop` and `early_exit`
release failure reasons (plan item 4.35, `ContainerFailureCheck`).

| Field | Shape | Since | Notes |
|---|---|---|---|
| `status` | `state:health`, or a bare `exited` | v4 | States seen: `running`, `starting`, `restarting`, `degraded`, `paused`, `exited`. Health: `healthy`, `unhealthy`, `starting`, `unknown`. Mixed running and exited containers, or any dead one, aggregate to `degraded:unhealthy`; a compose app in a restart gets `restarting:unknown`. The **state before the colon** decides. |
| `restart_count` | int | v4.0.0-beta.443 | The highest Docker `RestartCount` across the app's containers. |
| `last_restart_at` | ISO 8601 or null | v4.0.0-beta.443 | |
| `last_restart_type` | `"crash"` or null | v4.0.0-beta.443 | |
| `max_restart_count` | int, 0 = no limit | v4.2.0 | |
| `restart_limit_reached` | bool | v4.4.0 | Coolify stops the app once the limit is hit. |

- When the app goes fully `exited`, Coolify resets `restart_count`, `last_restart_at` and `last_restart_type` to
  0 / null. Evidence read after the container is gone is lost; only `restart_limit_reached` survives.
- Status and restart fields are refreshed by Coolify's own status job, on its own schedule, so a read right after a
  deploy can still describe the moment before the new container started. DeployAt confirms a bad reading with a
  second one after a short wait (`DeploymentJobRunner.ContainerSettleDelay`, 30 s, unverified against a live
  instance).
- **Exit code and OOMKilled are not exposed** by any API endpoint or deploy log line, on any version. DeployAt does
  not infer them and says so in the deploy log.
- Deploy log lines (`GET /api/v1/deployments/{uuid}`, `logs`) from the health gate: `New container is unhealthy.`,
  `New container is not healthy, rolling back to the old container.`, and a `Container logs:` block with the new
  container's last 100 lines. After that rollback the application `status` describes the **old** container, so
  it says nothing about why the new one failed; DeployAt keeps calling that case `never_healthy`.
- DeployAt used to match `status` as whole strings, so `restarting:unknown` and `degraded:unhealthy` fell to a
  default that read as running whenever the app had a domain: a crash-looping app reported as up.

---

## 5. Multi-tenancy and isolation

**Short answer: on one server Coolify gives no network isolation between projects or environments by default.
Project, Environment and Team are organisational and RBAC concepts only. Isolation is a Docker network, and almost
everything shares one.**

What the source shows:

1. **One shared network per server by default.** Every server is created with destination `coolify` = Docker network
   `coolify` **[src `Server::defaultStandaloneDockerAttributes`]**. Applications and standalone databases join their
   destination network with the alias `container_name` (applications: `uuid` or `uuid-<timestamp>`, plus
   `custom_network_aliases`; databases: `uuid`) **[src `generate_compose_file` L5216-5245, `StartPostgresql.php`]**.
   The networks are created `--attachable` and **not** `internal`.
   ⇒ **Any application of any project, environment or team that uses the default destination on that server can
   resolve and connect to any other application or database on it by container name or uuid, on any port.** A
   database's only protection is its password, and DeployAt generates those. The docs say this outright: "Resources
   on the same Docker network can communicate through container or service names … Resources on separate networks
   remain isolated unless you connect them to a shared network" **[docs `core/networking/destinations/overview.mdx`]**.
2. **Docker Compose apps and services are the exception.** Each gets a resource-specific network (the app `uuid`, or
   `uuid-<pr>` for previews), so a compose stack is isolated from the `coolify` network unless
   `connect_to_docker_network=true` or the file declares `external:` or `name:` networks.
3. **The proxy joins every network.** Creating a destination runs `docker network connect <net> coolify-proxy`
   **[src `StandaloneDocker::boot`, `dockerProxyNetworkConnectCommand`]**. Traefik therefore reaches every tenant
   network. It is a shared routing plane but not an L3 bridge between containers: containers on different user
   networks cannot route through it.
4. **Per-tenant network isolation is possible: one destination per tenant.** Use
   `POST /servers/{uuid}/destinations {network: "t-<id>"}`, then pass `destination_uuid` on every create (app and DB).
   Apps on `t-a` cannot resolve or reach containers on `t-b`, while Traefik routes both. Limits:
   - Containers still share the host kernel and have **unrestricted egress**: the host's public IP, published DB
     ports (`is_public`), Hetzner's metadata service and the internet.
   - **Builds run `docker build --network host`** **[src L4979, L5678, L5779]**. A tenant's Dockerfile `RUN` steps
     can reach host-loopback services and anything the host can reach. The builder also gets `--add-host` entries for
     every container on the destination network (`include_network_hosts_in_build`, default true; turn it off per
     app). DeployAt turns it off on every platform app, at create and before every deploy, on v4.7+ only (plan
     6.4). [unverified] that "off" drops every such entry and that a compose build honours it too; either way it
     removes the list of neighbours, not the host-network route to them. The helper container mounts `/var/run/docker.sock`, but user code runs inside BuildKit, not the helper.
   - `custom_docker_run_options` can add `--cap-add`, `--device`, `--privileged` and `--security-opt`. DeployAt must
     never pass user input into it.
   - `fs_path` storages can bind-mount absolute host paths (needs the deploy ability). DeployAt must never expose this.
   - Domain-conflict checks are team-scoped (`checkDomainUsage`). One Coolify team for all DeployAt users means
     DeployAt must police domain ownership itself.
   - [unverified] I found no per-destination firewall rules, so inter-network blocking relies on Docker's default
     bridge isolation (iptables `DOCKER-ISOLATION`), which is standard for separate user-defined bridge networks.
5. **Resource limits** are per container via `limits_memory`, `limits_cpus`, `limits_cpu_shares`, `limits_cpuset`,
   `limits_memory_reservation` and `limits_memory_swap`, written straight into compose `mem_limit`, `cpus` and so on
   **[src L5230]**. **The default is "0" = unlimited**, so one tenant can starve a box. There is no per-project or
   per-team quota, no disk quota (volumes share the host filesystem), and no build-resource limit. Only
   `concurrent_builds` (default 2) and the queue limit apply per server. Compose apps take limits from the compose file.
6. **API tokens are team-scoped**, and since v4.6.0 optionally project-, environment- or resource-scoped with
   expiry. DeployAt can hold one root or team token, or one token per tenant project if it wants blast-radius
   reduction, but **it cannot mint tokens via the API**, so per-tenant tokens would be a manual UI step. The docs call
   multi-team "not fully polished for production use" **[docs `concepts.mdx`]**.
7. **Strongest isolation** is one server per tenant, or per tier, through `POST /servers/hetzner`. Coolify provisions
   it, and its default `coolify` network then holds one tenant.

---

## 6. Capacity: adding servers

**Bring your own box (all API, no UI):**
1. `POST /security/keys {name, private_key}` → `uuid`. DeployAt must generate the keypair and put the public key in
   `authorized_keys` (for example through Hetzner cloud-init).
2. `POST /servers {name, ip, port:22, user:"root", private_key_uuid, server_role:"deployment"|"both", proxy_type:"traefik", ssh_host_key, instant_validate:true}`.
3. `POST /servers/{uuid}/validate {install:true}` installs Docker and starts the proxy. This is **asynchronous**, so
   poll `GET /servers/{uuid}` for `settings.is_reachable` and `is_usable` **[spec ServerSetting]**.
4. New resources target it with `server_uuid` (+ `destination_uuid`).

**Hetzner integration: confirmed, built in, API-driven (since v4.0.0; firewalls and networks since v4.2.0).**
`POST /cloud-tokens {provider:"hetzner", token, name}` → `GET /hetzner/locations|server-types|images|ssh-keys|firewalls|networks` →
`POST /servers/hetzner {cloud_provider_token_uuid, location, server_type, image, private_key_uuid, hetzner_firewall_ids, hetzner_network_ids, cloud_init_script, enable_backups, instant_validate}`.
Coolify uploads the public key, creates the VM (root, port 22) and validates it. This creates a **billable** server.
DigitalOcean, Vultr and Hostinger are equivalent.

**Build servers** **[docs `build-servers.mdx`]**: `server_role=build` builds for other servers and cannot host
resources. It needs `docker_registry_image_name` on the app plus a registry login on both servers
(`POST /servers/{uuid}/registries`), and the same CPU architecture. A team-level "build server fallback" controls
whether builds may fall back to deployment servers. `use_build_server=true` per app.

**Multi-server apps:** `POST /applications/{uuid}/destinations` attaches more servers. The image is built once,
pushed to the registry and pulled elsewhere. **Not available for compose apps, or for apps with persistent storage**
**[docs `scaling/overview.mdx`]**. Load balancing across them is external (for example a Hetzner LB). Coolify does
not manage it.

**Docker Swarm:** experimental, **deprecated**, to be removed in Coolify v5, and new teams cannot enable it **[docs
`docker-swarm.mdx`]**. Do not build on it. (v5, in progress in `docs/v5/` on main, moves to a Podman-based `coold`
host agent. Plan for API churn.)

**Moving between servers:** `POST /applications|databases|services/{uuid}/migrate {destination_uuid, migrate_volumes}`
(v4.3), and `/clone`.

---

## 7. Gaps and limitations a platform on top must work around

1. **No `commit` on `/deploy`.** Exact-commit deploys mutate `git_commit_sha` (§2.3). Serialize per app and reset to
   `HEAD` when you mean "latest".
2. **Health checks are off by default**, and the default deploy is "start new, kill old" with no gate. DeployAt should
   always set `health_check_enabled=true` with a real readiness path, and make sure the image has curl or wget, or use
   `health_check_type=cmd`.
3. **Compose = downtime on every deploy**, and no Coolify health check. Compose apps also cannot use additional
   servers.
4. **The pre-deployment command runs in the old container.** Migrations belong in the new image's entrypoint, behind
   the health check.
5. **Logs:** `GET /applications/{uuid}/logs` lists containers with `docker ps -a`, so it *does* read a stopped or
   exited container, and since v4.4.0 `service_name` selects a compose service (stopped ones included). That narrows
   both "Runtime diagnostics" gaps in CLAUDE.md on v4.4+ instances. What remains is that a container that **failed
   its health check during deploy is removed**, so its output exists only in the deployment's `logs` field
   (`GET /deployments/{uuid}`, last 100 lines). Returns 400 "Application is not running" when no container exists at
   all.
6. **Traefik labels:** with `is_container_label_readonly_enabled=true` (default, v4.6+) Coolify regenerates labels
   from `domains` and `ports_exposes` on every save. Writing `custom_labels` and turning that off freezes them, which
   is the "stale port" trap in CLAUDE.md. Raw compose mode (`is_raw_compose_deployment_enabled`) requires
   hand-written labels. Avoid it.
7. **Env-var preview twins** (§2.4): the probable "duplicate variables", and a path for production secrets to leak
   into previews.
8. **Rate limit** of 200 per minute per user across all tokens, plus a 30-per-minute failed-request (401/403)
   lockout per token. The deploy queue returns 429 at 25 queued per
   server. Status polling for many apps should use `GET /deployments` (running only) rather than per-deployment GETs.
9. **Outbound notification webhook is team-wide and unsigned.** For deploy events, DeployAt should keep polling, or
   put a secret in the URL path.
10. **Railpack is Beta** **[docs `railpack.mdx`]**. Nixpacks is still supported. DeployAt's generated Dockerfiles are
    the safer path.
11. **No API for creating teams or tokens**, or for running the GitHub App *registration* (manifest) flow.
12. **Rollback depth is about 2 images per server** (`docker_images_to_keep`) without a registry. Rollback beyond
    that rebuilds from source, and is allowed only for previously successful commits.
13. **Field drift between spec and controller:** `is_runtime`, `is_buildtime`, `health_check_type`,
    `health_check_command`, `custom_network_aliases` and `custom_nginx_configuration` are accepted but missing from
    parts of `openapi.yaml`. Unknown fields are rejected with 422 ("This field is not allowed"), so a typo fails loudly.
14. **Teams "not fully polished"** per the docs. For multi-tenant use, isolate with destinations or servers, not
    teams.
15. Inline-Dockerfile apps (`/applications/dockerfile`) always tag `:latest`, so they have no commit images and no
    rollback.
16. **A build pack switch leaves the old build pack's fields behind, and only some of them are harmless.** Read from
    `ApplicationDeploymentJob.php` and `Models/Application.php` on the `v4.x` branch (2026-12-08, source only, not yet
    observed on a live instance). `build_command`, `install_command` and `start_command` are read only by the
    Nixpacks plan (`generate_nixpacks_confs`) and the Railpack paths, so stale values are **ignored** for
    `build_pack=dockerfile`. DeployAt's config sync now omits all four of these fields for a Dockerfile build (plan
    item 1.18) and does not need to clear them. `publish_directory` is different: `build_image()` reads it whenever
    `settings.is_static` is true, **whatever the build pack**. It then wraps the built image in an nginx stage
    (`COPY --from=<image> /app{publish_directory}`), and `Application` reports port 80 instead of `ports_exposes`.
    The model's `build_pack` switch cleanup clears only compose fields (leaving compose) and Dockerfile fields
    (leaving dockerfile). It never clears `is_static`, and the API's PATCH does not either. So an application
    created with `is_static=true` (DeployAt sets it at creation for the static build pack) and later moved to a
    Dockerfile still has its Dockerfile image served as static files on port 80. **Not yet handled:** the config
    sync does not send `is_static: false` for a Dockerfile build.

---

## 8. Mapping table

| Concept (Vercel / Railway / Render) | Coolify mechanism | Endpoint(s) | Confidence |
|---|---|---|---|
| Deploy exact commit | `git_commit_sha` on the app, then a deploy. The image is tagged `:<sha>` and the build is skipped when it exists and config is unchanged | `PATCH /applications/{uuid}` + `POST /deploy?uuid=`; or `POST …/rollback {commit}` for previously deployed SHAs | High [src] |
| Instant rollback | Re-deploy the existing `:<sha>` image with no build, through a rolling update | `GET …/rollback-images`, `POST …/rollback {commit}` (v4.3+) | High [src] |
| Preview per PR | ApplicationPreview, PR webhook or API, URL template | `POST/GET/PATCH/DELETE …/previews[/{pr}]` (v4.4+), `POST /deploy?pr=` | High [src+docs] |
| Preview database | None. DeployAt creates a DB and writes `is_preview` env rows | `POST /databases/postgresql`, `PATCH …/envs/bulk` (`is_preview:true`) | High (absence) |
| Worker / background process | A second application from the same repo with a different `start_command`, no domain, `ports_exposes` set to a dummy value or a health-check CMD; or a compose service | `POST /applications/*` | Medium [unverified pattern] |
| Cron | ScheduledTask, `docker exec` in the running container | `POST /applications/{uuid}/scheduled-tasks` | High [src] |
| Private service (internal only) | An app with no `domains`; reachable by container name on its destination network | create with `domains` empty | High [src] |
| Volume / persistent disk | LocalPersistentVolume (named volume) or a file mount. Blocks multi-server | `POST /applications/{uuid}/storages {type:"persistent", name, mount_path}` | High [spec] |
| Health-gated release | `health_check_*` + rolling update. Off by default. Not for compose | `PATCH /applications/{uuid}` | High [src] |
| Migration step before release | No true pre-release hook (pre runs in the old container, post after the swap) | entrypoint in the image; `post_deployment_command` for idempotent tasks | High [src] |
| Resource limits | Per-container `limits_*`, default unlimited | `PATCH /applications/{uuid}`, `PATCH /databases/{uuid}` | High [src] |
| Per-tenant isolation | One destination (Docker network) per tenant, or one server per tenant. Builds still use the host network | `POST /servers/{uuid}/destinations`, `destination_uuid` on create; `POST /servers/hetzner` | High for the network behaviour [src]; Medium for the iptables guarantee |
| Add a server | Private key, server create, validate+install; or one-shot Hetzner provisioning | `POST /security/keys`, `POST /servers`, `POST /servers/{uuid}/validate {install:true}`; `POST /cloud-tokens` + `POST /servers/hetzner` | High [spec+src] |
| Horizontal scale | Additional servers + an external LB (not compose, not with volumes) | `POST /applications/{uuid}/destinations` | Medium [docs] |
| Build offload | `server_role=build` + a registry | `POST /servers`, `POST /servers/{uuid}/registries`, `use_build_server` | High [docs+spec] |
| Cancel a superseded deploy | `cancel_previous=queued|building` (v4.7); or `is_auto_cancel_*` per app | `POST /deploy`, `POST /deployments/{uuid}/cancel` | High [src] |
| Deploy events to DeployAt | Team webhook notification (unsigned) or polling | `PATCH /notifications/webhook` | High [src] |
| Custom domain + TLS | `domains` with `https://`; Traefik plus Let's Encrypt; optional Cloudflare DNS automation | `PATCH /applications/{uuid}`, `POST /applications/{uuid}/dns` | High [spec] |
| DB public access | `is_public` + `public_port` (nginx stream sidecar) | `PATCH /databases/{uuid}` | High [src] |
| DB backups | Scheduled backup to S3 | `POST /databases/{uuid}/backups`, `POST /s3-storages` | High [spec] |

---

## 9. Sources

Repository `github.com/coollabsio/coolify`, `main` @ `41fe331fe8cfd26540eb6aaa0d3128458974380c1` (2026-12-07; v4.7.10):
- `openapi.yaml`; compared with `openapi.yaml` at tags `v4.0.0 … v4.6.0` from `raw.githubusercontent.com/coollabsio/coolify/<tag>/openapi.yaml`
- `routes/api.php` (all routes and abilities), `routes/webhooks.php`
- `app/Http/Controllers/Api/DeployController.php` (`deploy`, `deploy_resource`, `cancel_deployment`, `get_application_deployments`)
- `app/Http/Controllers/Api/ApplicationsController.php` (`$allowedFields` ~L1621/L3675, `rollback_images`, `rollback_by_uuid`, `logs_by_uuid`, `create_bulk_envs` ~L4490-4560)
- `app/Http/Controllers/Api/ApplicationPreviewsController.php`, `ScheduledTasksController.php`, `ServersController.php` (`validate_server`), `NotificationsController.php`, `TeamController.php`
- `app/Actions/Application/GetRollbackImages.php`
- `app/Jobs/ApplicationDeploymentJob.php`: `generate_image_names` ~L1793, `should_skip_build` ~L1881, `check_image_locally_or_remotely` ~L2042, `rolling_update` L3363, `health_check` ~L3486, `stop_running_container` L6108, `run_pre_deployment_command` L7140, compose generation ~L5216, `--network host` builds L4979/L5678/L5779
- `bootstrap/helpers/applications.php` (`queue_application_deployment` L27), `bootstrap/helpers/proxy.php` (`dockerProxyNetworkEnsureCommand` L342, `dockerProxyNetworkConnectCommand` L364), `bootstrap/helpers/parsers.php` ~L2056 (`connect_to_docker_network`), `bootstrap/helpers/docker.php` (`dockerPsByOwnerCommands`, `convertDockerRunToCompose` L1775), `bootstrap/helpers/domains.php` (`checkDomainUsage`), `bootstrap/helpers/constants.php`
- `app/Models/Application.php` (`setGitImportSettings` ~L2031, `isHealthcheckDisabled`), `app/Models/EnvironmentVariable.php` L152 (preview twin), `app/Models/StandaloneDocker.php`, `app/Models/Server.php` (`defaultStandaloneDockerAttributes` ~L2258), `app/Models/ApplicationSetting.php`
- `app/Actions/Database/StartPostgresql.php`, `app/Actions/Database/StartDatabaseProxy.php`, `app/Jobs/ScheduledTaskJob.php` L207, `app/Jobs/SendWebhookJob.php`, `app/Livewire/Security/ApiTokens.php` L273
- `app/Providers/RouteServiceProvider.php` L52, `config/api.php`, `database/migrations/2024_07_19_132617_disable_healtcheck_by_default.php`, `…2024_01_24_095449_add_concurrent_number_of_builds_per_server.php`, `…2025_12_04_134435_add_deployment_queue_limit_to_server_settings.php`
- `CHANGELOG.md` (v4.6.0 to v4.7.10), `docs/v5/architecture/adr/0001-control-plane-flux-coold-split.md`
- Release dates from tag commits: v4.0.0 2026-04-27, v4.1.0 05-18, v4.2.0 07-19, v4.3.0 08-12, v4.4.0 10-06, v4.5.0 10-23, v4.6.0 11-02, v4.7.10 11-28

Repository `github.com/coollabsio/coolify-docs`, `main` @ `eea04c3` (2026-12-04), `content/docs/` (published at `https://coolify.io/docs/...`):
- `concepts.mdx`; `api/rate-limits.mdx`; `applications/deployments/{preview-deployments,rolling-updates,rollbacks}.mdx`; `applications/configuration/health-checks.mdx`
- `applications/builds/{docker-compose,railpack}.mdx`, `applications/builds/nixpacks/overview.mdx`
- `core/networking/destinations/overview.mdx`; `core/infrastructure/scaling/{overview,docker-swarm}.mdx`; `core/infrastructure/servers/{build-servers,provision-cloud-server}.mdx`
- API reference: `https://coolify.io/docs/api-reference` (generated from the same `openapi.yaml`)

DeployAt side: `src/DeployAI.Providers/Coolify/CoolifyProvider*.cs` and `CoolifyApiSupport.cs` (endpoint usage audited via
`CreateRequest(HttpMethod.*, session, …)` call sites).
