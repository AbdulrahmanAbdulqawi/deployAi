# Running DeployAt's own servers (platform mode) — operator setup

Platform mode is DeployAt offering its own Coolify to users who have not connected one
(docs/14-hosting-platform-design.md, Phase 6). It is configured by the operator, once, through
environment variables. Users never see any of it; they see "DeployAt's servers" in the wizard, or
nothing at all while the platform is unavailable.

Everything here is a step a human does. By the core rule in `CLAUDE.md`, each one is a gap, and the
ones DeployAt could take over are recorded in [gaps/operator-credentials.md](gaps/operator-credentials.md).

## Environment variables

| Variable | Required | What it is |
|---|---|---|
| `Platform__CoolifyUrl` | with the next two | The operator Coolify's base URL (`https://coolify.example.com`). http or https only. |
| `Platform__CoolifyToken` | with the other two | A Coolify API token **with the write ability**. Startup proves it by creating and deleting a `deployat-write-check-*` project; a read-only token is reported as `ReadOnly`, not connected. |
| `Platform__ServerUuid` | with the other two | The Coolify server every platform app is placed on (trusted tier, D-Q). Users never pick a server. |
| `Platform__GithubAppUuid` | for the platform to be offered | The Coolify uuid of DeployAt's one GitHub App (plan item 6.7). Every platform app builds through it, whatever a client sends. Unset, the platform is reported `GithubAppNotConfigured` and is not offered; startup does not fail, so the rest of DeployAt keeps serving. |
| `Platform__GithubAppInstallUrl` | optional, recommended | Where users install that app, e.g. `https://github.com/apps/deployat/installations/new`. Unset, it is derived from the name Coolify lists (`{html_url}/apps/{slug}/installations/new`), which is right only when that name is exactly the app's name on GitHub. |
| `Platform__Domain` | optional | The platform domain (default `deployat.com`, D-R). Each platform app gets `<slug>[-api]-<suffix>.<domain>` (plan 6.6). |
| `Platform__DnsProvider` | with the credentials below | The DNS provider hosting that zone: `cloudflare` or `porkbun`. Unset with no credentials, apps keep their server address and the deploy log says why. |
| `Platform__DnsCredentials__<field>` | with the provider | That provider's own fields: `token` for Cloudflare; `apiKey` and `secretApiKey` for Porkbun. Only presence is checked at boot, not that they can write. |
| `Platform__DefaultCpus`, `Platform__DefaultMemory` | optional | Limits for every platform container (default `1` and `1g`, D-T, plan 6.3), in Docker notation; an unreadable value fails startup. |
| `Platform__OperatorEmail` | optional, recommended | Where the isolation check (plan 6.8) reports a breach. Unset, it is logged and recorded only. |
| `Platform__OperatorUserIds` | for dedicated servers | Comma-separated DeployAt user ids allowed to switch a dedicated server on (plan 6.5); there is no admin role yet. |
| `Platform__HetznerCloudTokenUuid`, `Platform__PrivateKeyUuid`, `Platform__DedicatedServerType`, `Platform__DedicatedLocation`, `Platform__DedicatedImageId` | all or none | Coolify objects and Hetzner choices a dedicated server is bought with (plan 6.5). The image is Hetzner's numeric id. |
| `Platform__DedicatedFirewallIds` | optional | Comma-separated Hetzner firewall ids for dedicated servers. |
| `FleetVerification__IsolationProbeIntervalHours` | optional | How often each platform app is probed for isolation (default 24). |

The first three are all-or-none: set some and not all, and startup fails naming the missing ones.
None set means platform mode is off. The values are read from the environment at the moment of use
and are never stored in DeployAt's database or returned by any endpoint.

## The one manual step: register DeployAt's GitHub App in Coolify

Coolify builds a repository through a *source*, which for private code is a GitHub App. On DeployAt's
servers there is exactly one, DeployAt's, so a user installs it on their repositories instead of
setting anything up in Coolify. Coolify can register a GitHub App only from its own UI, because
creating the app on GitHub runs GitHub's manifest flow, a redirect a signed-in GitHub user has to
click through (see "Why this is not automated" below).

1. In the operator Coolify, open **Sources → + Add → GitHub App**. Give it the name the app will have
   on GitHub (for example `DeployAt`), pick the organization that will own it, and choose
   **Register now**. GitHub opens; create the app there. Coolify receives the app id, client id,
   client secret, webhook secret and private key from the manifest flow and stores them itself.
2. Keep the permissions and webhook Coolify's manifest asks for. Narrowing them breaks builds or
   push-to-deploy in ways that show up only in a user's build log.
3. On GitHub, open the app's settings → **Advanced** → **Make public**, so users outside the owning
   organization can install it on their own repositories. A private GitHub App can only be installed
   by its owner, and every user's install link would 404.
4. Install the app where Coolify asks you to (Coolify needs one installation to finish the source).
5. Copy the source's uuid from its page in Coolify (the last segment of `/source/github/<uuid>`) into
   `Platform__GithubAppUuid`, and the install URL GitHub shows on the app's public page into
   `Platform__GithubAppInstallUrl`. Restart DeployAt's API.
6. Check `GET /api/platform` as any signed-in user. `available: true` and `status: "Healthy"` means
   the token can write and Coolify lists the app. Anything else carries a `reason`:

| `status` | Meaning | What to do |
|---|---|---|
| `NotConfigured` | No `Platform__*` settings are set. | Platform mode is off; set the variables above to turn it on. |
| `Unchecked` | Configured, not checked yet. | Wait a moment; the check runs in the background at startup. |
| `ReadOnly` | The token authenticates and cannot write. | Issue a token with the write ability. |
| `Rejected` | Coolify did not accept the token. | Check `Platform__CoolifyToken`. |
| `Unreachable` | Coolify could not be asked (or would not list its GitHub Apps). | Check the URL and that Coolify is up. Re-checked after 5 minutes. |
| `GithubAppNotConfigured` | `Platform__GithubAppUuid` is unset. | Do the step above. |
| `GithubAppNotListed` | Coolify lists no usable app with that uuid (mistyped, deleted, or it names Coolify's built-in **Public GitHub**, which has no installation). | Copy the uuid again from Coolify's Sources page. |

## What a user sees

The wizard never asks a platform user to pick a GitHub App. When it reaches the repository, DeployAt
asks Coolify whether DeployAt's app can read it (`GET /github-apps/{id}/repositories`). If not, the
wizard says "DeployAt's GitHub App isn't installed on owner/repo yet", links to the install URL, and
offers "check again"; nothing is created on Coolify until it can read the repository, and the create
endpoint refuses with `platform_github_app_not_installed` (409) if a client tries anyway. If Coolify
cannot say, the wizard shows the link as a note and creation goes ahead.

## Known limit: Coolify builds through one installation per source

A GitHub App has one installation per account it is installed on. Coolify's GitHub App source stores
a single `installation_id` (from Coolify's source; unverified against a live instance with a second
installation), and fetches code with that installation's token. So the one source named in
`Platform__GithubAppUuid` reads only the repositories its own installation covers — the one made in
step 4 — and **a user installing the app on their own account creates an installation Coolify does
not use**. Until that is closed, the install check above is honest (it asks Coolify, which is what
will clone) but a user outside the operator's installation cannot get past it.

The likely fix, not built: DeployAt registers one Coolify source per user installation through
`POST /github-apps` (it takes `app_id, installation_id, client_id, client_secret, private_key_uuid`;
docs/research/coolify-api.md §2.9), reusing the operator app's private key, and builds each user's apps
through theirs. That needs the app's client secret and private key available to DeployAt, and a
GitHub "installation created" webhook (or a "check again" that lists installations) to learn the
installation id. It is recorded as a gap and a product question.

## Why this is not automated

- Coolify's `POST /github-apps` registers an app that **already exists on GitHub**; it cannot create
  one. Creating one is GitHub's manifest flow: a browser POST by a signed-in GitHub user, then a
  redirect back with a one-time code. DeployAt could run that flow itself (an operator clicks once,
  DeployAt exchanges the code and calls `POST /security/keys` and `POST /github-apps`), which would
  shrink this step to one click and drop the uuid copy. Not built.
- Making the app public is a GitHub setting with no API.
