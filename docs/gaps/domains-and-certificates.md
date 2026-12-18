# Domains and certificates — a name a user owns, proven before a certificate is asked for

**Status:** as of 2026-08-17, the lifecycle exists end to end and is covered by tests, and buying a
domain now works — exercised against Porkbun's sandbox through the UI, from search to a written A
record. Everything past the DNS check remains unproven against a real domain, and the gaps below
are open.

## The problem, stated once

Every app DeployAI deployed came up on `http://{uuid}.{server-ip}.sslip.io` — plain HTTP, no
certificate, unreadable, and derived only when the Coolify instance happened to be addressed by a
raw IPv4. The product's promise is that a non-technical user never touches a terminal or a
provider dashboard, and yet the only thing it could say about domains was, in its own UI copy:
*"Point this name at your server first."*

This is not a hypothetical. Four separate things were wrong at once:

| # | What silently did nothing | Because |
|---|---|---|
| 1 | A custom domain typed into the wizard | `CreateProviderProjectRequest.CustomDomain` was passed at create time and never persisted; `DeployTargetConfig` stored `DomainServiceName` but not the domain |
| 2 | Domain assignment for a compose app | `CoolifyProvider.Management.cs:292` skipped it when `isCompose`, correctly — Coolify rejects `docker_compose_domains` before the first deploy — but nothing came back afterwards |
| 3 | The post-deploy retry that should have | `DeploymentOrchestrator.cs:847` hard-coded `domain: null`, because there was nothing persisted to pass |
| 4 | The wizard's domain field itself | Shown **only** on single-origin compose plans — the exact case guaranteed to discard it |

The result: the one place the product asked for a domain was the one place it could not keep one,
and the user got sslip.io with no error.

## The rule the design rests on

**An `https://` FQDN is never written to a provider until DNS resolves to the server.**

Coolify/Traefik begin an ACME HTTP-01 challenge the moment an `https://` FQDN is attached. Against
a domain that does not resolve there yet, three things go wrong together: one of Let's Encrypt's
five failed validations per hour is spent, Traefik installs its own self-signed fallback
certificate, and nothing reports a problem because the deploy itself succeeded.

This nearly shipped as a regression. Fixing the persistence bug alone would have sent every
user-typed domain through `CoolifyProvider.NormalizeUrl`, which upgrades any scheme-less value to
`https://` — converting a silently-ignored domain into an ungated certificate request. The
persistence fix therefore ships with the scheme stated explicitly (`http://`) and the upgrade to
`https://` gated behind `DomainTransitions.MayRequestCertificate`.

Two corollaries, both learned the same way:

- **Records DeployAI writes are DNS-only, never proxied.** A Cloudflare-proxied record resolves to
  Cloudflare's own addresses, so HTTP-01 reaches the CDN and 404s at the origin. When DeployAI
  *finds* a proxied record it says so specifically — `DnsCheckResult.IsProxiedByCdn` — because
  "this does not point at your server" would send the user to change an address that is correct.
- **A domain change reaches the proxy one deploy late.** Deploy N attaches it, deploy N+1 routes
  it. `Assigned` and `CertificatePending` are separate states with a deploy between them for this
  reason, and the certificate probe never runs before that deploy.

## Absence has to say which absence it is

Four terminal states, in two pairs, and the split within each pair is the point:

| Conclusive | Inconclusive |
|---|---|
| `DnsFailed` — checked, and the record is wrong | `DnsUnverifiable` — no resolver ever answered |
| `CertificateFailed` — the proxy is serving its own fallback | `CertificateUnverifiable` — the handshake never completed |

`ProjectDomain.LastConclusiveStatus` is stored separately from the most recent check precisely so
a run of inconclusive checks cannot terminate as a failure. NXDOMAIN from a resolver *is* an
answer and is conclusive; a timeout is not. The UI carries the distinction to the pixel — a fourth
tone, `unknown`, that is neither green nor red.

This is also why `DnsClient.NET` was necessary rather than `System.Net.Dns`, which cannot target a
specific resolver (Coolify validates against 1.1.1.1, and disagreeing with it green-lights an
assignment Coolify then refuses), cannot distinguish NXDOMAIN from a timeout, cannot see that a
name is a CNAME where Coolify requires an A, and has no concept of CAA — the one record that makes
issuance fail every single time.

## What was built

| Piece | Where |
|---|---|
| `DnsCheckResult`, `CertificateInspection`, `DomainTransitions`, `DomainNameRules`, `PlatformSubdomain` | `src/DeployAI.Core/Domains/` — pure, no I/O |
| `DnsClientResolver`, `SslStreamCertificateInspector` | `src/DeployAI.Infrastructure/Dns/` |
| `CloudflareDnsProvider` | `src/DeployAI.Providers/Cloudflare/` |
| `IServerAddressProvider`, `IApplicationDomainAssignment` | `src/DeployAI.Core/Providers/`, implemented on `CoolifyProvider` |
| `ProjectDomain` + `AddProjectDomains` migration | `src/DeployAI.Data/` |
| `DomainService`, `DomainReconciliationJob`, `DomainsController` | `src/DeployAI.Api/` |
| `domain-panel` | `client/src/app/project/domains/` |

Two details worth knowing before touching it:

- **`SslStream`, not `HttpClient`.** The default HTTP path throws on exactly the certificate worth
  observing. It also sets `TargetHost` explicitly, because Traefik picks its router by SNI —
  connecting without it returns the default certificate for every domain.
- **`DomainReconciliationJob` carries `[AutomaticRetry(Attempts = 0)]`, and that is load-bearing.**
  Hangfire's default of ten retries on its own ladder, against a job that already reschedules
  itself, produces two ladders, two clocks, and duplicate provider writes.

## Three things only running it found

All three were invisible to a green suite, and each was caught within minutes of using the page.

**Coolify reports its localhost server's `ip` as `host.docker.internal`.** `TryGetServerAddressAsync`
read the field and trusted it, so the panel told the user to point an A record at a Docker
hostname — and the DNS check then compared real resolved addresses against a string no record
could ever match, meaning a perfectly configured domain would have waited out its deadline and
been reported as their mistake. The address is now validated as a public IPv4, falling back to the
instance URL's host, and null when neither qualifies. The original test asserted the `ip` field was
*read*; it never asked whether the value was usable.

**Nothing in this API configures enum-as-string, so a response enum crosses the wire as an
integer.** The TypeScript enums compare against names, so every comparison missed and the panel
rendered its default branch: a domain waiting on DNS was labelled *"Removed"*, with its setup
instructions hidden because the `source` comparison missed too. `DomainStatus` and `DomainSource`
now carry `[JsonConverter(typeof(JsonStringEnumConverter))]`. **This applies to any enum added to a
response DTO, not just these** — worth promoting into the code conventions.

**The DNS record was written once or never.** `TryWriteRecordAsync` was reachable only from
`ResolveTargetAddressAsync`, which runs only in `Pending`. A registrar's zone listing does not
include a registration that completed a second earlier, so buying a domain through the UI — where
purchase and attach are seconds apart — found no covering zone, gave up permanently, and left the
domain waiting out a sixty-minute deadline for a record DeployAI was supposed to write, then
reported it as the user's failure to point their domain. The race is the *normal* case on the
buy-a-domain path, not an unlucky one, and 1143 passing tests did not see it. The write is now
retried every `DnsPending` tick until it lands, and the deadline drops to the ten-minute managed
one when it does. Fixing it recovered a domain that was already stuck, which is the standard: a fix
that only reaches resources created after it leaves the reporter still broken.

Found alongside it: with two DNS accounts connected, the account that got the write was whichever
the database returned first, ordered by nothing. Candidates are now gathered across all accounts
and the most specific zone wins, with provider and id breaking genuine ties so the choice is at
least reproducible. Two accounts claiming the same zone is logged, because only one of them can be
the one actually answering queries.

## What remains

- **A domain DeployAI sold is not recorded as one it sold.** Buying works now, but
  `DomainSource.Registrar` is still assigned nowhere in production code — only inside a test mock.
  `AttachAsync` marks a just-bought domain `UserProvided`, and `TryWriteRecordAsync` then overwrites
  it to `ManagedZone`. So disconnecting hands it back as though the user had brought it, and nothing
  can distinguish "they own this elsewhere" from "we sold it to them and owe them a renewal."
- ~~A stored DNS connection that holds no zones renders blank.~~ **Closed 2026-12-18.** A valid
  credential on an empty account can be stored, which is what makes buying the first domain possible,
  but the Settings page showed a header and empty space; a working Porkbun connection was taken for a
  broken one. Nothing needed persisting: `GET /api/dns/connections/{id}/zones` re-asks the provider on
  every visit and already answered with the reason, and the page dropped it. It is now shown where the
  list is empty, and a read that failed says it could not check.
- ~~Two DNS connections can be labelled identically.~~ **Closed** (2026-12-18). Both defaulted to `Default`,
  so the settings page showed two `Remove Default` buttons, and removing the wrong one hands a live domain's
  DNS back to the user. An account now goes by its company's name, in the list and in the question before
  it is removed; a label is shown only when someone gave one.
- ~~The approval flow has no UI, and its round trip is unproven.~~ **Closed.** Approval is offered
  wherever a provider declares `supportsApproval`, with the key form behind "enter keys instead",
  and the picker opens on an approvable provider so the one-button path is not the one behind a tab.
  `GET /api/dns/providers` carries the flag for the same reason it carries `fields` — a client
  holding its own list of approvable providers means registering a flow silently leaves that
  provider on the paste form. Completed against the live provider on 2026-08-17: `apikey/request`,
  repeated `apikey/retrieve` returning PENDING while the account holder approved, then a 200 whose
  keys were validated with `ping` and `domain/listAll` and stored in the same pass — no key was
  created, copied or pasted at any point.
- **Nothing re-checks a domain that is `Active`.** Traefik renews on its own, but nothing notices
  when a renewal fails, and nothing notices if the DNS record is later changed or deleted.
  `ProjectHealthMonitorJob` already runs hourly and is the obvious home.
- **The platform wildcard serves one server.** `AppOptions.PlatformDomain` points a single
  wildcard A record at a single address; a second deployment server needs per-app records through
  a connected DNS account instead. **Closed for DeployAt's own servers (plan 6.6)** — see "Closed:
  per-app records on deployat.com" below. A user's own Coolify still only has the wildcard.
- **`DeploymentEndpointProbes.CheckReachableAsync` still misreports a TLS failure.** It catches
  every exception and suggests `redeploy_server`, which cannot fix a certificate that never
  issued. The certificate check belongs there as its own probe with its own remediation.
- **No real domain has been all the way through.** Exercised on 2026-08-16 against the live
  instance up to `DnsPending`: the migration applied, the panel rendered, the server address was
  read from Coolify, the A-record instruction showed the right IP, and the gate held — Coolify was
  never touched for a domain that did not resolve. What is still unproven is everything past that
  point: assignment, the routing deploy, and issuance. Only a padlock proves those.

## Closed: a live domain is re-checked (2026-08-17)

A domain was driven hard towards `Active` and then never looked at again, so a certificate that
failed to renew or a record someone deleted went unnoticed until a user hit the site and got a
browser warning. Everything needed to notice already existed — `ICertificateInspector` and
`IDnsResolver` — and simply stopped being called once the reconciler was satisfied.

The fleet sweep now re-runs both against every `Active` domain, hourly, reusing those same two
services rather than growing a second opinion about what a healthy domain looks like. A certificate
inside its last 14 days warns before it lapses, which is the case the reconciler could never catch
by construction: it only ever ran while a domain was still on its way up.

Deliberately scoped to `Active` only. Everything earlier in the lifecycle belongs to
`DomainReconciliationJob`, which is advancing it on its own backoff ladder, and two loops driving one
row would race each other through the state machine.

Certificate outcomes keep the split the four-state model already established: unreachable is
inconclusive, not a failed certificate. `CheckReachableAsync` reporting a TLS failure as
"redeploy_server" is unchanged and remains open above.

**Also closed: enum-as-string.** A global `JsonStringEnumConverter` is configured once in
`Program.cs`. The existing per-enum `[JsonConverter]` attributes stay — they also cover direct
`JsonSerializer.Serialize` calls that never pass through MVC, such as `ObservationsJson` — but they
are no longer what carries the guarantee over the wire. The guard is a test asserting the converter is
configured, rather than asserting one enum's output, so a new enum inherits the convention without
anyone remembering anything.

## Closed: per-app records on deployat.com (plan 6.6, 2026-12-11, unverified live)

Every website or server on DeployAt's own servers (a platform connection, plan 6.1) gets an address on the
platform domain (`Platform__Domain`, default `deployat.com`, D-R). It is an ordinary `ProjectDomain` with
`Source = PlatformSubdomain`, so it goes through the same state machine and the same gate as a user's
domain: the https:// FQDN is written only after a public resolver proves the name reaches the server.

- **The naming rule** (`PlatformAppLabel`): `{slug}[-api]-{suffix}`. `slug` is the project name reduced to a
  DNS label (at most 40 characters, `app` when nothing usable is left, as for an Arabic name), `-api` marks
  a server, and `suffix` is the first 6 characters of the lowercase base32 SHA-256 of the deploy target's
  id, lengthened two at a time (to 16) when that label is already held. The label is stored in
  `platform_dns_records` on first deploy and never derived again; `Label`, `Hostname` and `DeployTargetId`
  are unique indexes, so two apps can never hold one address, whatever the allocator or a race does.
- **Who writes it.** The operator's DNS account, configured only from environment variables
  (`Platform__DnsProvider` = `cloudflare` or `porkbun`; `Platform__DnsCredentials__<field>` = the provider's
  own credential fields: `token` for Cloudflare, `apiKey` and `secretApiKey` for Porkbun). A half or
  misspelt configuration fails startup naming the key, never a value. Provider-agnostic over
  `IDnsZoneProvider`, because which provider hosts deployat.com is not recorded anywhere (product question).
- **Where it points.** The address of the server the target runs on (`CoolifyServerUuid`, else
  `Platform__ServerUuid`), never a constant, so a dedicated server (plan 6.5) gets its own record.
- **When.** On every successful deploy (`EnsureOnDeployAsync`), on every DNS tick until the record stands at
  the address being checked (the buy-a-domain lesson), and by the hourly sweep when a live record resolves
  elsewhere — it is rewritten, not only reported. A domain whose check gave up, or whose app moved server,
  starts over on the next deploy.
- **Removal.** Teardown releases every target's record; a removed app (`SoftRemoveTargetAsync`) or a failed
  release is caught by the hourly sweep, which deletes the records of targets that no longer exist. The
  row has no foreign keys so it outlives the target until the record is gone.
- **A name under the platform domain cannot be attached by hand** (`domain_reserved`): on the shared server
  every record points at the same machine, so a hand-attached name would pass the DNS check and could be
  routed to the wrong user's app. The platform domain cannot be removed from the panel either
  (`domain_platform_managed`); it goes with the app. The old wildcard suggestion is no longer offered for
  that zone.
- **Found while building it:** the compose step after every deploy re-wrote the sslip.io default over any
  domain, including the routing deploy the reconciler triggers right after attaching https:// — so a compose
  app's certificate could never issue. That step now keeps a domain already past the DNS gate.

Open: nothing proves the operator's DNS credential can write (D-S asks validation to prove writes; only the
field presence and provider name are checked at boot); `DeployUrl` still shows the sslip.io address after
the platform domain goes live; the operator must delete the old wildcard record by hand once per-app records
exist; preview environments (5.8) still use sslip.io; vanity names without the suffix are a product question.

## Open: is a per-user network reachable from Coolify's proxy? (review of 6.2, unverified live)

Plan item 6.2 gives each platform user a Docker network of their own, made with
`POST /servers/{uuid}/destinations`, and every new app is created on it. Traefik routes to a container
only over a network the proxy container is attached to. Coolify attaches its proxy to `coolify` when it
installs a server and, from its UI, connects it to a destination's network when one is made there; whether
a destination created **through the API** gets that attachment too is not confirmed against a live
instance. If it does not, every app on a user's network deploys green and answers 502/404 through its
domain, while the container itself is healthy: exactly the shape `diagnose-coolify-deploy` would chase
through the app instead of the proxy.

What would settle it: one live create on the platform Coolify, then `docker network inspect
deployat-u<tag>` on the host (or Coolify's own proxy network list) to see whether `coolify-proxy` is a
member, and a request through the app's domain. If it is not attached, DeployAI has to attach it on every
deploy (CLAUDE.md, "a fix has to reach the resources that already exist"), not once at creation; until
someone looks, a platform app's routing failure should be read as this before anything in the app.

## Open: app.deployat.com serves Traefik's default certificate (2026-12-17)

Probing the production API while diagnosing the sign-in 500 found `CN=TRAEFIK DEFAULT CERT`,
self-signed, issued 20:27 the day DeployAt was published to itself — no Let's Encrypt certificate.
Every visitor gets a browser warning. This is DeployAt's own app, deployed as a compose app, whose
first deploy is already known to label containers before the domain exists. The sweep's
certificate check is per `Active` domain record, and this domain is not one, so nothing flagged it.

## Non-goals

- **Not a DNS host.** DeployAI writes records into an account the user already owns and can revoke.
- **Not a certificate authority.** Traefik issues and renews; DeployAI's job is to gate the request
  on DNS and then confirm what was actually served.
- **Not wildcard domains.** `DomainNameRules` refuses them: HTTP-01 cannot validate a wildcard, so
  accepting one would mean accepting a domain whose certificate could never issue.
