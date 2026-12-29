# Repository Structure & Conventions

## Directory layout

Root (workspace-level config and tooling):

- `nx.json`, `package.json`, `package-lock.json` - Nx workspace (wrapping the
  .NET build via `@nx/dotnet`) and its pinned dependencies.
- `.prettierrc`, `.prettierignore` - Prettier config.
- `.editorconfig` - editor/indentation rules.
- `docker-compose.yml`, `.env.example` - local PostgreSQL database and its
  environment template.
- `scripts/` - helper scripts (`check.sh` local gate, `seed-db.sh` dev-data
  seeding).
- `.github/` - CI workflow, issue/PR templates, CODEOWNERS, Dependabot config.
- `.kiro/` - steering docs and hooks.
- `.config/dotnet-tools.json` - local .NET tool manifest.
- `README.md`, `LICENSE` (Apache-2.0).

There are no TypeScript projects in this repo; the Angular/Ionic dashboard was
removed and moved to a separate private repository.

Backend - `core/csharp` holds `MicroZen.Core.sln` with these projects:

- `MicroZen.Api` - the gRPC API, with subfolders:
  - `Context/` - EF Core `DbContext` and related.
  - `Migrations/` - EF Core migrations.
  - `Protos/` - `.proto` gRPC service and message contracts.
  - `Entities/` - EF Core entity types.
  - `Services/` - gRPC service implementations. The service classes are
    `[Authorize]`-protected (auth middleware wired in `Program.cs`), so every
    service endpoint requires authentication. Per-organization isolation (#79): the
    caller's Guid `sub` maps to an `OrganizationUser`, and every user-facing read
    goes through `ITenantAccessService` (`Security/Tenancy`). A by-id call on a
    row in another organization is `PermissionDenied`; an id that exists nowhere is
    `NotFound`. Membership is full access until roles land (#145). The two
    `X-API-Key` RPCs are scoped to the key's own client instead (#146).
  - `Security/Identity` - `ICallerIdentityResolver` (token `sub` -> user Guid; claims
    overridable with `MicroZen:UserIdClaims`).
  - `Security/Tenancy` - the tenant boundary (BLL) and `TenantDenial`.
  - `Security/APIKeys` - API key generation, validation, and the auth handler.
  - `Security/Encryption` - column encryption for sensitive data.
- `MicroZen.Core` - provider-independent auth core (`Config/`, `State/`,
  `Definitions/`, the `IMicroZenAuthProvider` contract, `AddMicroZenAuth`).
- `MicroZen.Auth.Cognito` - AWS Cognito provider package (`CognitoAuthProvider`,
  `Flows/`). One `MicroZen.Auth.<Provider>` project per provider.
- `MicroZen.Auth.Supabase` - Supabase provider package (`SupabaseAuthProvider`,
  `SupabaseOptions`, `Flows/`). The API picks one provider with `MicroZen:Provider` (`cognito`, `supabase`, `auth0` or `google`).
- `MicroZen.Auth.Entra` - Microsoft Entra provider package (`EntraAuthProvider`,
  `EntraOptions`, `Flows/`). Reads `MicroZen:Entra:Tenants` and `MicroZen:Entra:Audiences`.
- `MicroZen.Auth.Auth0` - Auth0 provider package (`Auth0AuthProvider`, `Auth0Options`,
  `Flows/`). Reads `Auth0:Domain` and `Auth0:Audience`.
- `MicroZen.Auth.Google` - Google provider package (`GoogleAuthProvider`, `Flows/`); validates Google ID tokens.
  The API references the Auth0 and Google packages but not the Entra package.
- `MicroZen.Api.Test` - xUnit tests.

## Workspace conventions

- **Prettier** with `singleQuote: true` (`.prettierrc`).
- **Nx** is used only through the official `@nx/dotnet` plugin (`nx.json`),
  which infers a project (named after the `.csproj`) and its `build`/`test`/
  `clean`/`pack`/`publish`/`run`/`watch` targets from each `.csproj`. The
  `lint` target (`dotnet format --verify-no-changes`) is defined once in
  `nx.json` `targetDefaults`; each project's `project.json` next to its
  `.csproj` only opts into it. There are no TypeScript projects.

## C# conventions

- `Nullable` and `ImplicitUsings` are enabled in the csproj files.
- **Central package management**: versions are declared centrally in
  `core/csharp/Directory.Packages.props` (`ManagePackageVersionsCentrally` is
  true). When adding a dependency, add the `PackageVersion` there and a
  version-less `PackageReference` in the csproj; do not pin versions in csproj.
- **gRPC contracts** live in `MicroZen.Api/Protos/*.proto`; services are
  implemented under `Services/` and mapped in `MicroZen.Api/Program.cs`.
- **EF Core migrations** live in `MicroZen.Api/Migrations`.
- **Sensitive DB columns** are encrypted via the `EncryptColumnAttribute`; only
  columns carrying that attribute are encrypted. Encryption is AES-256 with a
  per-operation random IV (prepended to the ciphertext) and a key derived from
  the configured `EncryptionKey` via SHA-256, so the key may be any non-empty
  string (no fixed 16/24/32-byte length requirement).

## Formatting / `.editorconfig`

`.editorconfig` applies these rules:

- Default (`[*]`): UTF-8 charset, space indentation with `indent_size = 2`,
  insert a final newline, trim trailing whitespace.
- `[*.cs]`: **tab** indentation with `indent_size = 4`.
- `[*.md]`: trailing whitespace is **not** trimmed (`trim_trailing_whitespace =
false`), and `max_line_length` is off.

## Toolchain caveat

The .NET stack targets `net10.0` (see all three csproj and
`core/csharp/Directory.Packages.props`), so a **.NET 10 SDK** is required to
build or test the C# projects (the `README.md` Prerequisites list the .NET 10
SDK accordingly). Treat the net10.0 target as authoritative and do not edit the
csproj `TargetFramework` values here.
