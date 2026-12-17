# Operator credentials

**Status:** open. DeployAI delivers "nothing pasted" for the credentials its *users* bring, and
not at all for the credentials DeployAI itself runs on.

## The rule is delivered outward and not inward

"Never require a credential to be typed or pasted" is a standing rule, and for user-facing
credentials it is now real: GitHub, Railway and Vercel access arrives through OAuth, and the
Porkbun DNS work closed its own gap by making approval the offered path — requested, approved,
retrieved, validated and stored, nothing pasted.

None of that applies to the credentials DeployAI needs in order to *be* DeployAI. Those live in
`appsettings.Development.json` — gitignored, plaintext, hand-edited — and there is no flow that
acquires them, no check that they are still valid, and no path that rotates them. The rule is
satisfied at the product's edge and unenforced at its centre.

Two kinds sit in that file and they do not have the same fix:

- **OAuth *registration* secrets** (`GitHub__ClientSecret`, `Railway__ClientSecret`,
  `Vercel__ClientSecret`). It is tempting to say "DeployAI already runs OAuth, so rotation could
  be a re-auth" — that is wrong, and worth writing down so it is not proposed again. The OAuth
  flow exchanges these for *user* tokens; the client secret itself is issued by the provider's
  developer dashboard and identifies the application, not a user. No flow DeployAI runs can ever
  mint one. The reachable fix is to read them from a secret store rather than a file, not to
  acquire them interactively.
- **Plain API keys** (`Anthropic__ApiKey`). No OAuth exists at all. Today this is a paste, and
  the only question is which store it is pasted into, once.

## Nothing notices a credential is wrong

`GitHubOptions`, `RailwayOptions` and `VercelOptions` are plain classes whose secrets default to
`string.Empty`, and `Program.cs` binds them with no `ValidateOnStart` and no data annotations.
A missing, blank, expired or revoked secret therefore fails at first use, inside whichever
feature happened to need it, rather than at boot where it would be one obvious line.

The consequence is that an operator cannot answer "which of my credentials are stale?" without
exercising every provider by hand. There is no inventory and no health answer — which is the
same shape as a gap this project already closed for deployed apps: the hourly sweep now asks
whether required settings are still set and records the answer per check. DeployAI asks that
question about the apps it deploys and not about itself.

**The pattern to copy already exists.** `StorageController` recognises a rejected key and says
so in the one language that helps — "they may have been rotated" — instead of surfacing a raw
401. That is credential-staleness detection, already written, for exactly one credential.

## Worked example — this session

A routine config change (moving a local Postgres connection string out of the tracked
`appsettings.json` and into the gitignored override, where the project's own documented
mechanism says it belongs) required reading the override file to see whether a
`ConnectionStrings` key already existed. Reading it disclosed four live secrets into a chat
transcript: a GitHub App client secret, both halves of a Railway OAuth client, and a working
Anthropic API key. By the standing rule all four are now compromised and must be rotated, and
rotating them means visiting three provider dashboards and hand-editing a file — the exact
motion the rule exists to abolish.

Two things are worth separating here. The disclosure itself was avoidable: `grep -n
ConnectionStrings` answers the question without printing anything else, and a whole-file read
was the wrong instrument. But the reason a careless read was *expensive* is structural — an
unencrypted file that co-locates every provider secret means any read of it, by a person or an
agent, is a full compromise rather than a partial one. Guidance to "be careful what you cat" is
a design smell by this project's own standard.

## The first production sign-in answered a bare 500 (2026-12-17)

The first sign-in on app.deployat.com, minutes after DeployAt was published to itself, answered
`500 internal_error` on `/api/auth/github/callback`. Read from the deployed commit (`218027e`), the
failure sat between the state check (passed) and the database save (`users` was still 0): GitHub
refused the code exchange. GitHub says so with HTTP 200 and an `error` field, and
`GitHubService.ExchangeCodeForTokenAsync` discarded it and threw "GitHub did not return an access
token". Nothing could tell a wrong client secret from a spent code — and the API container's log was
out of reach anyway, because `runtime_logs` reads only a compose app's first container (`web`).

Production uses its own OAuth app (client id `Ov23li79b…`, not the local one). GitHub accepted the
`redirect_uri` and returned a code, which leaves the client secret the likeliest cause: one secret
copied between two apps is exactly the mistake a store would refuse. Not confirmed.

**Closed for the silence:** the exchange now throws `GitHubOAuthException` with GitHub's code and
description and logs them; the callback redirects to `/auth/callback?error=github_<code>` (or to the
MCP's loopback, which now ends at once with that code instead of timing out); the screen says
whether it is DeployAt's credential or the user's spent link, and stays up with "Try again".
Tests seen red first. **Still open:** the credential itself — nothing checks at boot that
`GitHub__ClientSecret` belongs to `GitHub__ClientId`. A boot-time check cannot exchange a code, but
GitHub's `POST /applications/{client_id}/token` with basic auth answers 401 for a wrong secret and 404
for a made-up token with a right one, which is enough to fail boot naming the key.

## A read-only provider token validates green, then fails at the first write

Found live on 2026-09-22, on the first real use of the new Coolify-project flow. A Coolify API
token pasted into Settings → Connections was accepted, the card said **CONNECTED**, and the
instance name appeared. The first deploy then stopped at Coolify's own
`403 Missing required permissions: write`, on `POST /projects`.

`CoolifyProvider.ValidateCredentialsAsync` calls `GET /health` and `GET /applications`. Both are
reads, so a read-only token passes both. Every write DeployAI needs — create the project, create
the application, `PATCH /envs/bulk`, `POST /deploy` — is untested until the user is several
minutes into a deploy they believed was configured.

The connect form *warns about exactly this case* in prose ("a read-only token connects fine and
then fails at the first deploy"). The warning was right and still did not help: a sentence asking
the user to get the permission right is the design smell CLAUDE.md names, where a check would do.

**The reflected fix:** prove write access at connect time — Coolify's token-permission endpoint
if one exists, otherwise a harmless authenticated write that is immediately undone — and label
the connection *read-only* rather than *connected* when it cannot. The same question applies to
every provider: nothing anywhere checks that a stored credential can do what it will be asked to
do, only that it can authenticate.

**The shape to watch for:** a rule enforced at the product boundary and assumed at the
operator boundary. The people running DeployAI are technical, so their pasting feels acceptable
in a way a user's would not — which is precisely how it stays unexamined. The reflected fixes,
roughly in order of cost: bind the options with `ValidateOnStart` so a blank or malformed secret
fails at boot; give the credentials a health answer the way deployed apps have one; and move the
store off plaintext-on-disk so that reading one secret is not reading all of them.

## DeployAt's GitHub App is registered in Coolify by hand, and builds through one installation

Plan item 6.7 (`38520fd`) makes every app on DeployAt's servers build through one operator-owned
GitHub App, named by `Platform__GithubAppUuid`. Getting that uuid is a manual step, documented in
[platform-operator-setup.md](../platform-operator-setup.md): register the app from Coolify's Sources
page (GitHub's manifest flow, a click-through by a signed-in GitHub user), make it public on GitHub,
install it once, and copy the uuid and install URL into the environment. By the core rule that is a
gap, recorded rather than absorbed:

- **The registration itself.** Coolify's `POST /github-apps` registers an app that already exists on
  GitHub; nothing in Coolify's API creates one. DeployAt could run GitHub's manifest flow itself
  (one operator click, then `POST /security/keys` and `POST /github-apps`), which would remove the
  uuid copy and the install-URL copy. Not built. Making the app public has no GitHub API at all.
- **One installation per source.** Coolify's source holds a single `installation_id` (from Coolify's
  source, unverified live with a second installation), so the platform source reads only the
  repositories of the installation made at registration. A user who follows the wizard's install link
  creates an installation of their own that Coolify never uses, and the wizard's check (which asks
  Coolify) keeps saying "not installed". The fix is DeployAt registering a Coolify source per user
  installation through `POST /github-apps`, which needs the app's client secret and private key
  available to DeployAt and the installation id from GitHub's `installation` webhook. Until then the
  platform works only for repositories inside the operator's installation. Open product question:
  whether that per-installation registration is wanted, or users should instead be added to an
  operator-owned installation.
- **Apps made before 6.7 keep their old source.** The source is forced only at create
  (`POST /applications/private-github-app`). Coolify's `PATCH /applications/{uuid}` takes no
  `github_app_uuid` or source field (docs/research/coolify-api.md §2.1; unverified whether the
  controller accepts one anyway), so DeployAt cannot move an existing app. Since the review of 6.7
  (2026-12-11) every platform deploy reads the app's `source_type`/`source_id` (unverified live) and the
  deploy log names the old source ("still built from Coolify's Public GitHub source"), or says it could
  not check. Closing it needs either a live-verified PATCH field, or re-creating the app on the new source
  (a new uuid, so env, domains and storages would have to move with it).

What is no longer manual: whether the configured app exists. `GET /api/platform` reports
`GithubAppNotConfigured` or `GithubAppNotListed` with the setting to fix, and the platform is not
offered to users until Coolify lists the app.

## Platform settings (plan 6.1) — partly closed

DeployAt's own Coolify for platform mode is the first operator credential that follows the "nothing
pasted" rule end to end: `Platform__CoolifyUrl`, `Platform__CoolifyToken` and `Platform__ServerUuid`
come from environment variables, a partial set fails startup naming the missing key (never the value),
and a background check proves the token can write by creating and deleting a throwaway Coolify
project, reporting read-only, rejected and unreachable as different answers. The token is never stored
in DeployAt's database: each user's platform connection carries none, and `ProviderCredentialTokenService`
supplies it at use. Still open: the DNS credential for the platform domain (`Platform__DnsCredentials__*`,
plan 6.6) is checked for presence only, not writes; and the rest of DeployAt's own secrets are unchanged.
