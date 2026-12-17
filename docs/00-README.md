# DeployHub / DeployAI — Project Documentation

> **Note:** The implementation uses the product name **DeployAI** (`DeployAI.*` projects, Angular app). These planning docs originally used the name DeployHub.

A unified deployment platform that lets non-technical users deploy their apps to multiple hosting providers (Vercel, Railway, Render, and more) from a single web interface.

## What this is

DeployHub is a web app where a user connects their GitHub account once, picks a repository, selects one or more hosting providers, and deploys with a single click — then watches live logs and reviews deployment history, all without touching a terminal.

The core design goal is **extensibility**: adding a new hosting provider should require writing one class and registering it, with no changes anywhere else in the system.

## Document index

| File | Contents |
|------|----------|
| `00-README.md` | This file — overview and index |
| `01-requirements.md` | Functional and non-functional requirements, user stories, scope |
| `02-architecture.md` | System architecture, provider plugin design, data flow |
| `03-data-model.md` | Database schema, entities, relationships, migrations |
| `04-api-spec.md` | REST/WebSocket API endpoints, request/response contracts |
| `05-implementation-plan.md` | Phased roadmap, timeline, milestones, testing strategy |
| `06-ui-ux-plan.md` | Design philosophy for a non-technical audience |
| `07-non-technical-standardization.md` | Standards keeping every screen feeling like a consumer app, not a dev tool |
| `10-redesign-intelligent-entry-point.md` | Reframes the product from a provider picker into a system that decides where code runs |
| `11-frontend-design-plan.md` | Angular 18 frontend blueprint: architecture, components, state, styling, routing |
| `12-repository-scanning.md` | **Done.** One resolver for "where does this app live in the repo", replacing seven independent guesses |
| `13-hosting-parity-plan.md` | How Vercel/Railway/Render host apps, what Coolify already offers, and the phased plan to deploy any kind of app on our own Coolify + Hetzner |
| `14-hosting-platform-design.md` | Outcomes of the Vercel/Railway/Render/Coolify study, design decisions, UML (class, sequence, state, ER), and the phased plan that supersedes 13's |
| `research/` | The six studies behind 14: Vercel, Railway, Render, detection and root resolution, Coolify's API, and DeployAt's current detection |
| `gaps/README.md` | Index of `CLAUDE.md`'s Known Gaps — full narrative per gap, one doc per theme |
| `DEPLOYMENT.md` | Split-origin (Vercel + Railway) frontend/backend env-var wiring |
| `coolify-smoke-test.md` | Manual smoke-test checklist for validating against a real Coolify instance |
| `platform-operator-setup.md` | Platform mode (DeployAt's own servers): every `Platform__*` variable and the one manual step, registering DeployAt's GitHub App in Coolify |
| `deploy-failure-fix.md` | The automated Claude-generated fix flow for a failed publish |
| `railway-graphql-schema.md` | Maintaining the generated typed Railway GraphQL client |
| `split-origin-playbook.md` | Split-origin deployment playbook (Angular + Vercel + Railway) |
| `url-alignment-audit.md` | Dated URL/proxy alignment audit; superseded in part by the split-origin playbook |
| `mcp/README.md` | Architecture and tool reference for the DeployAI MCP server |
| `stitch/README.md` | Stitch (Google) design-screen-to-Angular-route mapping and regeneration instructions |

## Tech stack at a glance

- **Frontend:** Angular 18 (standalone components, signals, RxJS)
- **Backend:** .NET 8 (ASP.NET Core Web API, minimal + controller hybrid)
- **Database:** PostgreSQL 16 (Entity Framework Core 8)
- **Background jobs:** Hangfire
- **Real-time:** SignalR (WebSocket log streaming)
- **Auth:** GitHub OAuth 2.0 + JWT session tokens

## Guiding principles

1. **Provider-agnostic core** — the deployment engine never contains provider-specific logic. All of that lives behind a single interface.
2. **Non-technical first** — every screen assumes the user does not know what a CLI, environment variable, or build command is unless they choose to look.
3. **Ship narrow, extend wide** — launch with two providers done well, then add the rest through the plugin system.
4. **Secure by default** — tokens encrypted at rest, scoped per user, never logged.

## Status

Planning phase. This documentation set defines the target before implementation begins.
