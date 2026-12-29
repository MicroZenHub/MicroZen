# MicroZen Architecture

This document maps the runtime architecture of the MicroZen backend so that a
change touching the API, auth, or the data layer can be reasoned about without
re-reading the whole codebase. It is intentionally concise: one request-flow
diagram plus short prose per layer.

> Scope: this repository is the **MicroZen backend** (API + OAuth2 library +
> data). The graphical dashboard (Angular 21, `MicroZenHub/MicroZen.Web`) lives
> in a **separate private repository** and is deployed independently. It is an
> **external consumer** of this API and is described here only as such. Any
> other gRPC client (another service, a CLI) consumes the API the same way.
>
> Two auth concerns are distinct (see the steering `ecosystem.md`): the
> dashboard authenticates its **human users** against **Supabase**, which is
> separate from the **catalogued-client** OAuth2 auth this backend manages via
> `MicroZen.Core` + a `MicroZen.Auth.<Provider>` package (the API host selects Cognito or Supabase). This document covers the backend; it does not describe the
> dashboard's Supabase login.

## Components

### External front-end (separate repo)

The MicroZen dashboard is a client hosted outside this repository. It talks to
`MicroZen.Api` over HTTP/JSON through the API's gRPC-JSON transcoding (native
gRPC is also available to other consumers). Requests to this API are
authenticated by a JWT bearer token. Service-to-service polling from
`MicroZen.Core` authenticates with the `X-API-Key` header instead (see **Auth** below). The dashboard's own **user** login is a separate
concern handled by Supabase and does not involve this API. Because the dashboard
is external, nothing in this repo builds, serves, or tests it.

### API: `MicroZen.Api`

`MicroZen.Api` is the gRPC service host. Everything below is wired in
`core/csharp/MicroZen.Api/Program.cs`:

- **gRPC with JSON transcoding and Swagger.** The host registers gRPC with JSON
  transcoding (`AddGrpc().AddJsonTranscoding()`), generates an OpenAPI document
  from the gRPC contracts (`AddGrpcSwagger()` + `AddSwaggerGen(...)`), and serves
  Swagger UI (`UseSwagger()` / `UseSwaggerUI(...)` at `/swagger/v1/swagger.json`).
  Transcoding means the same service methods are reachable both as native gRPC
  calls and as HTTP/JSON requests, which is how the external front-end and other
  JSON clients call the API.
- **gRPC services.** Four services are mapped:

  - `ClientsGrpcService` (`MapGrpcService<ClientsGrpcService>()`)
  - `OrganizationsService` (`MapGrpcService<OrganizationsService>()`)
  - `OrganizationUsersService` (`MapGrpcService<OrganizationUsersService>()`)
  - `ClientApiKeysService` (`MapGrpcService<ClientApiKeysService>()`)

  Each service derives from a generated gRPC base type (for example
  `ClientsGrpcService : ClientsGrpcService.ClientsGrpcServiceBase`) and takes a
  `MicroZenContext` for data access. The `.proto` contracts live in
  `MicroZen.Api/Protos/`.

- **gRPC health checks and reflection.** The host registers and maps gRPC health
  checks (`AddGrpcHealthChecks()` + `MapGrpcHealthChecksService()`) and gRPC
  reflection (`AddGrpcReflection()` + `MapGrpcReflectionService()`).
- **CORS / HTTPS.** A permissive default CORS policy is added, HTTPS redirection
  is enabled, and HSTS is applied outside Development.

### Auth: `MicroZen.Core` / `MicroZen.Auth.<Provider>` + API-key policy

Authentication and authorization are configured in `Program.cs` and implemented
in the reusable `MicroZen.Core` library and the `MicroZen.Auth.<Provider>` provider packages.
The host selects one with `MicroZen:Provider`: `cognito` (default), `supabase`, `auth0` or `google`. The Entra
package exists for consumer services and is not wired into this host (multi-provider host: #158).

- **OAuth2 / OpenID Connect.** `Program.cs` calls
  `AddMicroZenCognito(policies, OAuth2GrantType.AuthorizationCodeWithPKCE)` (or
  `AddMicroZenSupabase(...)` when `MicroZen:Provider=supabase`).
  The Cognito entry point (in `MicroZen.Auth.Cognito`) calls `AddMicroZenAuth` in
  `MicroZen.Core/Initialization.cs`, which registers the authority gRPC client and
  state, then asks the `IMicroZenAuthProvider` (`CognitoAuthProvider`) to add JWT
  bearer validation. The selected grant type
  is **Authorization Code with PKCE**.
- **API-key authentication and policy.** `Program.cs` registers an `APIKey`
  authentication scheme (`APIKeyAuthenticationHandler`) that reads the `X-API-Key`
  header and resolves the key to its owning client through `IAPIKeyClientResolver`
  (`MicroZen.Api/Security/APIKeys/APIKeyClientResolver.cs`). Missing, malformed,
  unknown, expired or deleted keys do not authenticate (401). The resulting
  principal carries the key's client id (`APIKeyIdentity.ClientIdClaim`).
  `Constants.APIKeyAuthPolicy` (`"APIKey"`) requires that scheme plus
  `APIKeyRequirement` (`APIKeyHandler`). It is attached only to the two RPCs that
  `MicroZen.Core` polls, `GetClientIdFromApiKey` and
  `GetAllowedOAuthClientCredentials`, and those RPCs let a key act only for its
  own client (403 otherwise). A key grants nothing on any other RPC. All other
  `ClientsGrpcService` RPCs keep the default JWT policy via a per-method
  `[Authorize]`; the class has no class-level attribute because class and method
  attributes are AND-ed.

### Data: EF Core + PostgreSQL

- **Context.** `MicroZenContext` (`MicroZen.Api/Context/MicroZenContext.cs`) is an
  EF Core `DbContext` registered against **PostgreSQL via Npgsql**
  (`options.UseNpgsql(...)` using the `MicroZenConnectionString` connection
  string). Its `DbSet`s are `Clients`, `ClientAPIKeys`, `OAuth2ClientCredentials`,
  `Organizations`, and `OrganizationUsers`.
- **Encryption.** Sensitive columns are encrypted at the model level
  (`modelBuilder.UseEncryption(...)` in `OnModelCreating`), so secrets such as
  OAuth2 client secrets are stored encrypted.
- **Migrations and dev seeding.** Migrations live in `MicroZen.Api/Migrations`. On
  startup `app.MigrateAndSeedDevDataOnStart()`
  (`MicroZen.Api/Context/Functions.cs`) applies any pending migrations and, in
  Development with `SeedDevData` enabled, seeds a sample `Organization` with a
  `Client`, an `OAuth2ClientCredentials` row, and a `ClientAPIKey` when the
  database is empty.

## Request flow

The diagram below shows a typical authorized request from a client (the dashboard
or any other gRPC/JSON client) through the API, auth, and data layers. The JWT
here is the **catalogued-client** token validated against the configured provider (AWS Cognito by default); it is not
the dashboard's Supabase user-login token, which does not reach this API unless `MicroZen:Provider=supabase` is set and the dashboard sends it. Auth0 and Google users are mapped to a MicroZen user through the identity link table (#154); the first organization they create makes the link, and other user RPCs before that are `PermissionDenied`.

```mermaid
flowchart TD
    FE["External client<br/>(dashboard / other gRPC client,<br/>separate repo)"]

    subgraph API["MicroZen.Api host (Program.cs)"]
        direction TB
        EDGE["gRPC + JSON transcoding<br/>(Swagger UI, CORS, HTTPS)"]
        AUTHN["JWT bearer authentication<br/>(OAuth2 Authorization Code + PKCE)"]
        AUTHZ["APIKey policy<br/>APIKeyRequirement + X-API-Key"]
        SVC["gRPC services:<br/>Clients / Organizations /<br/>OrganizationUsers / ClientApiKeys"]
        HEALTH["Health checks + reflection"]
    end

    OAUTH["MicroZen.Core + MicroZen.Auth.Cognito<br/>AddMicroZenCognito() (default)"]
    IDP["AWS Cognito<br/>(OpenID Connect provider)"]
    DB[("PostgreSQL via Npgsql<br/>MicroZenContext<br/>(encrypted columns)")]

    FE -->|"1. gRPC or HTTP/JSON request<br/>(Bearer JWT + X-API-Key)"| EDGE
    FE -. "Authorization Code + PKCE<br/>to obtain JWT" .-> IDP
    IDP -. "ID / access token" .-> FE

    EDGE --> AUTHN
    AUTHN -->|"2. validate token"| AUTHZ
    AUTHN -.->|"provider config"| OAUTH
    OAUTH -.-> IDP
    AUTHZ -->|"3. authorized"| SVC
    SVC -->|"4. EF Core query"| DB
    DB -->|"5. rows"| SVC
    SVC -->|"6. response"| FE
```

Flow summary:

1. The client sends a gRPC or transcoded HTTP/JSON request carrying a JWT bearer
   token (obtained from the OAuth2 Authorization Code + PKCE flow against the
   configured provider, AWS Cognito by default), or, for `MicroZen.Core` polling, only an `X-API-Key` header.
2. The host authenticates the JWT bearer token, or the API key for the two
   polling RPCs.
3. The default policy (or, for the polling RPCs, the `APIKey` policy) is enforced
   before the call reaches a service.
4. The target gRPC service (`ClientsService`, `OrganizationsService`,
   `OrganizationUsersService`, or `ClientApiKeysService`) uses `MicroZenContext`
   to read or write PostgreSQL through Npgsql.
5. Rows come back from the data layer (sensitive columns decrypted by the EF Core
   encryption provider).
6. The service returns the response to the client as gRPC or JSON.

## Source map

- **Host wiring** — `core/csharp/MicroZen.Api/Program.cs`
- **gRPC services** — `core/csharp/MicroZen.Api/Services/`
- **gRPC contracts** — `core/csharp/MicroZen.Api/Protos/`
- **OAuth2 / OpenID Connect** — `core/csharp/MicroZen.Core/` (`Initialization.cs`, `IMicroZenAuthProvider.cs`) and `core/csharp/MicroZen.Auth.*/` (one project per provider)
- **API-key auth** — `core/csharp/MicroZen.Api/Security/APIKeys/`
- **Data context** — `core/csharp/MicroZen.Api/Context/MicroZenContext.cs`
- **Migrations / seeding** — `core/csharp/MicroZen.Api/Migrations/`, `Context/Functions.cs`
