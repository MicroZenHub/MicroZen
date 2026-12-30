# Build, Test, Lint & Run Commands

This is the authoritative command reference for the .NET stack. The .NET side is
driven through the `dotnet` CLI against `core/csharp/MicroZen.Core.sln`. Nx is
used only via the official `@nx/dotnet` plugin to wrap that build; there are no
TypeScript projects in this repo. The only npm script is `prepare`
(`dotnet restore core/csharp/MicroZen.Core.sln`); there is no `npm run build`
or `npm run test`.

## JavaScript / Nx workspace

- Install JS dependencies (repo root): `npm ci`
  - This runs the `prepare` script, which runs `dotnet restore` on the solution.
    `@nx/dotnet` builds with `--no-restore` and keeps `restore` out of the task
    chain, so re-run `dotnet restore` after changing package references.
- Format check / write: `npx nx format:check` / `npx nx format:write`
- Affected lint/test/build: `npx nx affected -t lint test build`
  - Because there are no TypeScript projects, these targets resolve to the .NET
    build through `@nx/dotnet`:
    - `build`: `dotnet build --no-restore --no-dependencies` (per project, using
      the configuration the `.csproj` sets; `build:release` forces Release).
    - `test`: `dotnet test --no-build --no-restore` (`MicroZen.Api.Test` only).
    - `lint`: `dotnet format --verify-no-changes` (from `nx.json`
      `targetDefaults`, opted into by each `project.json`).
- Run the API through Nx: `npx nx run MicroZen.Api:run` or
  `npx nx run MicroZen.Api:watch` (`dotnet watch`). The old `serve` target is gone.

## .NET (dotnet CLI, solution `core/csharp/MicroZen.Core.sln`)

- Restore: `dotnet restore core/csharp/MicroZen.Core.sln`
- Build: `dotnet build core/csharp/MicroZen.Core.sln`
- Test (xUnit): `dotnet test core/csharp/MicroZen.Core.sln`
- Run the API: `dotnet run --project core/csharp/MicroZen.Api`
  - `http` profile: `http://localhost:5187`
  - `https` profile: `https://localhost:7070` (per
    `MicroZen.Api/Properties/launchSettings.json`).
  - The API needs a PostgreSQL connection named `MicroZenDb`, typically run via
    Docker. On startup it applies EF Core migrations and seeds development data
    (`app.MigrateAndSeedDevDataOnStart()` in `Program.cs`).

### Local database (Docker Compose)

A `docker-compose.yml` at the repo root runs PostgreSQL (pinned
`postgres:16`, named volume, healthcheck) for the `MicroZenDb` database. Copy
the example environment file and start the database before running the API:

- `cp .env.example .env` (then adjust the placeholder values; `.env` is
  gitignored and must never contain committed secrets)
- `docker compose up -d`
- `dotnet run --project core/csharp/MicroZen.Api`

`.env.example` lists every variable needed to start the API: the `POSTGRES_*`
values consumed by Compose, the `ConnectionStrings__MicroZenDb` connection
string (the connection string name is `MicroZenDb`, matching
`static MicroZen.Data.Context.Variables.MicroZenConnectionString`), and the
`MicroZen__*` OAuth2 settings read in `Program.cs`
(`MicroZen__Provider` selects `cognito`, `supabase`, `auth0` or `google`)
(`AuthorityUrl`, `APIKey`, and optional `Interval`).

### Development data seeding

`app.MigrateAndSeedDevDataOnStart()`
(`core/csharp/MicroZen.Api/Context/Functions.cs`, called from `Program.cs`) runs
on every API startup. It always applies any pending EF Core migrations. It then
seeds development data **only** when all three conditions hold:

- the hosting environment is `Development` (`ASPNETCORE_ENVIRONMENT=Development`),
- the `SeedDevData` configuration flag is `true`, and
- the `Organizations` table is empty (the idempotency guard).

When it seeds, it inserts one placeholder `Organization` and its child rows (all
values are non-sensitive placeholders). The seeded graph is:

- `Organization` "MicroZen": `Id 1`, description "The Zen of Microservices",
  avatar and website URLs.
- `Client` "MicroZen API" (under that Organization): `Id 1`, `Type` `Api`,
  GitHub repo URLs.
- `OAuth2ClientCredentials` (under that Client): `ClientCredentials` grant,
  `Development` environment, placeholder client id/secret, scopes
  `scope1,scope2`, `RequirePkce` true, `Provider` `Aws`.
- `ClientAPIKey` (under that Client): fixed `Id`
  `0bbc9369-dc40-4952-baa5-6f1e6dde43cc`, placeholder `ApiKey`, expires 12 hours
  after seeding.

Enable it by setting the environment to `Development` and the `SeedDevData` flag
to `true`. The `launchSettings.json` `http`/`https` profiles already set
`ASPNETCORE_ENVIRONMENT=Development`, so `dotnet run --project
core/csharp/MicroZen.Api` only needs `SeedDevData=true`:

- Environment variable: `SeedDevData=true dotnet run --project core/csharp/MicroZen.Api`
- Or add `"SeedDevData": true` to `appsettings.Development.json`
- Or add `SeedDevData=true` to your `.env` (and export it to the API process)

Because the empty-table guard makes seeding a one-time, idempotent operation,
**re-seeding requires an empty database**. Reset the Compose Postgres by
dropping its named volume (`microzen-pgdata`) and starting fresh:

```bash
docker compose down -v   # drops the microzen-pgdata volume
docker compose up -d     # recreates an empty MicroZenDb
SeedDevData=true dotnet run --project core/csharp/MicroZen.Api
```

`scripts/seed-db.sh` wraps this: it runs the API with
`ASPNETCORE_ENVIRONMENT=Development` and `SeedDevData=true`, and with `--reset`
it first runs `docker compose down -v && docker compose up -d` so the data is
seeded fresh:

```bash
./scripts/seed-db.sh           # seed against the current database
./scripts/seed-db.sh --reset   # reset the Compose DB, then seed
```

## CI gate

CI (`.github/workflows/ci.yml`) runs on pushes to `main` and on pull requests
and is the authoritative full-gate verification. It has two jobs:

- `main` (Node 26 + .NET 10): checkout (fetch-depth 0), `setup-node`,
  `setup-dotnet` (needed by `@nx/dotnet` graph analysis and `prepare`), `npm ci`,
  `nrwl/nx-set-shas`, then `npx nx format:check` and
  `npx nx affected -t lint test build`.
- `dotnet` (.NET 10 via `actions/setup-dotnet`): `dotnet restore`,
  `dotnet build`, and `dotnet test core/csharp/MicroZen.Core.sln`.

## Local gate (run before opening a pull request)

Mirror the CI gate locally, in order, exiting on the first failure:

1. `npx nx format:check` (fix formatting with `npx nx format:write`)
2. `npx nx affected -t lint test build` (locally pass a base ref if needed,
   e.g. `--base=main`)
3. `dotnet test core/csharp/MicroZen.Core.sln`

`scripts/check.sh` runs all three steps in this order and exits non-zero on the
first failing step. After `npm ci` and with a .NET 10 SDK on `PATH`, run it from
a clean checkout with no additional manual setup:

```bash
./scripts/check.sh
```

### .NET tests are self-contained

`MicroZen.Api.Test` uses the EF Core **InMemory** provider
(`Microsoft.EntityFrameworkCore.InMemory`) and sets its own `EncryptionKey`
environment variable in the test fixtures, so `dotnet test` does **not** require
a live PostgreSQL database or any other external service. The CI `dotnet` job
therefore runs no Postgres service container.

## Nx Cloud authentication

The Nx Cloud access token is provided through the `NX_CLOUD_ACCESS_TOKEN`
environment variable; it is not committed to `nx.json`. The token is
**read-only**, so CI runs plain `npx nx format:check` rather than
`npx nx-cloud record -- nx format:check` (a read-only token cannot record a
run). The token is still supplied to the `npx nx affected` step so remote cache
**reads** work. In CI the value is sourced from a GitHub Actions secret of the
same name (`NX_CLOUD_ACCESS_TOKEN`). For local Nx Cloud usage, export that
variable in your shell. Never commit the token value to the repository.

## Toolchain caveat

The .NET projects target `net10.0` (`TargetFramework` in all three csproj, with
.NET 10 package versions in `core/csharp/Directory.Packages.props`), so building
and testing the C# stack requires a matching **.NET 10 SDK** (the `README.md`
Prerequisites list the .NET 10 SDK). Do not change the csproj `TargetFramework`
values.
