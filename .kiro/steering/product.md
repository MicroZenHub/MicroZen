# Product & Architecture Overview

> Cross-repo intent, the provider model, and the roadmap live in
> [`ecosystem.md`](./ecosystem.md) (shared with `MicroZen.Web`). This file
> covers the backend's product and architecture. Two auth concerns are kept
> distinct there: **dashboard user auth** (Supabase, in `MicroZen.Web`) vs.
> **catalogued client auth** (the `MicroZen.Core` + `MicroZen.Auth.<Provider>` packages: Cognito, Supabase, Entra, Auth0, Google).

## What MicroZen is

MicroZen is a microservice and micro-frontend management tool. It gives
developers and architects a graphical catalogue of their services and front-end
apps, plus visibility and control over how those pieces interact. Core
capabilities (grounded in `README.md` and the source):

- A graphical catalogue of microservices and micro-frontend apps (served by
  the dashboard client described below).
- Application and API mapping to visualize interactions between apps and APIs.
- Health checks tracking for services (gRPC health checks on the API).
- OAuth2 / OpenID Connect support for authentication, managing client IDs and
  secrets across multiple OAuth2 flows. Provider packages (on top of
  `MicroZen.Core`) exist for Cognito, Supabase, Entra, Auth0 and Google; the API
  host itself can run `cognito`, `supabase`, `auth0` or `google`. Grant types per provider and the
  known gaps are in [`ecosystem.md`](./ecosystem.md) sections 3-4.
- API-key based authorization alongside JWT bearer authentication. All gRPC
  service endpoints require authentication: the service classes carry
  `[Authorize]` and `Program.cs` wires in the OAuth2/JWT auth middleware
  (`UseMicroZenCognito`) that enforces it. Per-organization tenant
  isolation is enforced (#79): members get full access to their organizations'
  data; roles are tracked in #145.
- AES-256 encryption of sensitive data stored in the database. Only columns
  marked with `EncryptColumnAttribute` are encrypted. Each encrypt operation
  uses a fresh random IV (prepended to the ciphertext), and the AES-256 key is
  derived from the configured `EncryptionKey` via a SHA-256 KDF, so the
  configured value can be any non-empty string (no fixed 16/24/32-byte length
  requirement).

For a runtime view of how the API, auth, and data layers fit together (with a
request-flow diagram), see [`docs/architecture.md`](../../docs/architecture.md).

## Monorepo shape

This repository holds the .NET backend under `core/csharp`. It is a .NET-only Nx
workspace: the official `@nx/dotnet` plugin (configured in `nx.json`) infers a Nx project per
`.csproj` so the build, test, and format (`lint`) tasks run through the Nx
project graph.
There are no TypeScript projects and no in-repo front-end.

### Dashboard client (separate repository)

The graphical dashboard UI is **not** part of this repository. It lives in a
separate private repo and consumes the MicroZen API as an external client.
Earlier revisions of this workspace carried an Angular 17 + Ionic/Capacitor app
under `core/ts/dashboard` (with `core/ts/dashboard-e2e` for Cypress e2e); that
code has been removed from this repo and moved to the private dashboard repo.

### Backend: `core/csharp`

The .NET solution is `core/csharp/MicroZen.Core.sln` and contains three
projects:

- **MicroZen.Api** - the gRPC API. gRPC services are generated from the
  `.proto` contracts in `MicroZen.Api/Protos/` and mapped in `Program.cs`. It
  uses EF Core with PostgreSQL via Npgsql, exposes gRPC-JSON transcoding plus a
  Swagger UI, and secures endpoints with API keys (`Security/APIKeys`) and
  OAuth2 / JWT bearer auth. All gRPC services are `[Authorize]`-protected and
  the auth middleware is wired in `Program.cs`, so every service endpoint
  requires authentication; per-organization tenant isolation is enforced
  (#79; roles in #145). Sensitive database columns marked with
  `EncryptColumnAttribute` are encrypted (`Security/Encryption`) using AES-256
  with a per-operation random IV and a SHA-256-derived key.
- **MicroZen.Core** and the **MicroZen.Auth.<Provider>** packages (Cognito,
  Supabase, Entra, Auth0, Google) - the reusable OAuth2 / OpenID Connect client
  library, split into a provider-independent core and one package per provider
  (not yet published to NuGet, #156). The API references the Cognito and Supabase
  packages; Entra, Auth0 and Google are for consumer services.
- **MicroZen.Api.Test** - the xUnit test project (assembly name
  `MicroZen.Core.Api.Test`).

## Toolchain caveat

The .NET projects target `net10.0` (the `TargetFramework` in all three csproj
files, with .NET 10 package versions in `core/csharp/Directory.Packages.props`),
so building or testing the C# stack requires a matching **.NET 10 SDK** (as the
`README.md` Prerequisites state). Do not change the csproj `TargetFramework`
values.
