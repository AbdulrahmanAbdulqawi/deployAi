# DeployAt

DeployAt takes a GitHub repository and puts it online. It reads the repository, works out what the app needs, writes any missing deployment files as a pull request, deploys the website and the server, and then checks that the result really works.

It is built for people who have an app but don't want to learn hosting.

> **Status:** in active development, not ready for production use.
> The project started as DeployAI, so the code, namespaces and MCP server still use that name.

## What it does

- **Reads the repository.** Finds the website and the server, the build settings, the environment variables, and whether the app needs a database or file storage. When it could not read something, it says so instead of reporting "nothing found".
- **Writes the missing files.** Generates Dockerfiles and Docker Compose files and opens a pull request. It can use Claude for this, and falls back to templates when no Anthropic key is set.
- **Deploys.** Runs each deployment as a background job and streams the logs live to the browser.
- **Checks the result.** Tests the deployed app, looks for errors in its runtime logs, and explains failed deployments. For failed builds, Claude can propose a fix as a pull request.
- **Keeps checking.** Re-checks every deployed app hourly and looks for configuration drift every six hours.
- **Handles domains safely.** Never asks for an HTTPS certificate before DNS points to the server.
- **Works with AI agents.** Includes an MCP server, so tools such as Claude Desktop and Cursor can start and inspect deployments.

## Supported services

| Purpose | Services |
|---|---|
| Hosting | Coolify (self-hosted), Vercel, Railway |
| DNS | Cloudflare, Porkbun |
| Domain registration | Porkbun |
| Object storage | Hetzner |

Dockerfiles can be generated for .NET, Node/Express, Angular and Vite apps.

## How it works

```mermaid
flowchart LR
  UI[Angular app] -->|REST| API[.NET 8 API]
  API -->|SignalR: live logs| UI
  MCP[MCP server] -->|REST| API
  API --> DB[(PostgreSQL)]
  API --> Jobs[Hangfire jobs]
  Jobs --> P{{Provider interface}}
  P --> Coolify
  P --> Vercel
  P --> Railway
```

### Design decisions

- **One interface for every hosting provider.** Provider code sits behind a shared interface, `IDeploymentProvider`, and `DeployAI.Core` contains only contracts. That makes it possible to add a provider or move an app to another one without rebuilding the rest.
- **DNS before certificates.** Requesting a certificate for a domain that does not point to the server yet wastes Let's Encrypt attempts and can leave a self-signed certificate in place without any error. DeployAt waits until DNS resolves.
- **"Could not check" is not "nothing wrong".** Scans and checks report an inconclusive result separately, so a failed check is never shown as a pass.
- **Setup and fixes go through pull requests**, so they can be reviewed first. One exception today: for apps on Coolify, a generated Dockerfile can be committed straight to the deployed branch.

## Tech stack

| Part | Technology |
|---|---|
| Frontend | Angular 18, SignalR client |
| Backend | .NET 8, ASP.NET Core, EF Core, Hangfire, SignalR |
| Database | PostgreSQL 16 |
| MCP server | TypeScript |
| AI | Anthropic API (optional) |
| Tests | xUnit, Angular unit tests, Vitest, Playwright |
| CI | GitHub Actions |

## Run it locally

**You need:** .NET 8 SDK, Node.js 20+, Docker, and a [GitHub OAuth app](https://github.com/settings/developers) with this callback URL:

```text
http://localhost:4200/api/auth/github/callback
```

**1. Start PostgreSQL**

```bash
docker compose up -d
```

**2. Set the configuration**

Use environment variables or .NET user secrets. Don't commit real values.

| Setting | Description |
|---|---|
| `GitHub__ClientId`, `GitHub__ClientSecret` | Your GitHub OAuth app |
| `Jwt__Secret` | Long random string that signs login tokens |
| `Encryption__Key` | Long random string that encrypts stored provider credentials |
| `App__FrontendUrl` | `http://localhost:4200` |
| `App__ApiUrl` | `http://localhost:4200` (the Angular dev server forwards API calls) |
| `ConnectionStrings__Default` | Only needed if you don't use the Docker database |
| `Anthropic__ApiKey` | Optional, turns on the Claude features |
| `Uploads__LocalPath` | Optional, a folder to keep uploaded projects in while developing |
| `Uploads__Endpoint`, `Uploads__Region`, `Uploads__AccessKey`, `Uploads__SecretKey`, `Uploads__Bucket` | Optional, all or none: DeployAt's own S3 bucket for uploaded projects. Without it, uploading a zip or folder is not offered. Coolify fetches uploads from `App__ApiUrl`, so that must be an address it can reach |

Vercel and Railway also support sign-in through OAuth (`Vercel__*` and `Railway__*` settings). Without it, you can paste an access token in the app.

**3. Start the API**

The Angular dev server expects the API on port 5080.

```bash
cd src/DeployAI.Api
dotnet run --urls http://localhost:5080
```

The API creates the database and applies migrations when it starts.

**4. Start the website**

```bash
cd client
npm install
npm start
```

Open <http://localhost:4200>.

## Tests

```bash
# Backend
dotnet test src/DeployAI.Tests/DeployAI.Tests.csproj

# Frontend
cd client
npm test -- --browsers=ChromeHeadless --watch=false
```

GitHub Actions builds and tests the backend and the frontend on every pull request to `main`. It also checks the Railway GraphQL operations against the schema.

## Project layout

```text
src/
  DeployAI.Api/                        REST API, SignalR hub, background jobs, file templates
  DeployAI.Core/                       Contracts and domain types, no I/O
  DeployAI.Infrastructure/             GitHub access, repository scanning, Dockerfile generation, security
  DeployAI.Providers/                  Coolify, Vercel, Railway, Cloudflare, Porkbun, Hetzner storage
  DeployAI.Providers.Railway.GraphQL/  Typed Railway client
  DeployAI.Data/                       EF Core entities and migrations
  DeployAI.Tests/                      Unit, contract and integration tests
client/                                Angular app
mcp/deployai-mcp/                      MCP server
docs/                                  Design documents and known gaps
```

## More documentation

- [Architecture](docs/02-architecture.md)
- [How repository scanning works](docs/12-repository-scanning.md)
- [Known gaps](docs/gaps/README.md)
- [MCP server](mcp/deployai-mcp/README.md)

## How it is built

I design and direct this project, and write much of the code with AI coding agents (Claude Code and Cursor). The working rules they follow are in [CLAUDE.md](CLAUDE.md).

Made by [Abdulrahman Abdulqawi](https://abdulrahmanabdulqawi.com).
