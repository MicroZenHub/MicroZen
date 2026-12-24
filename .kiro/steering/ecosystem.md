# MicroZen Ecosystem Steering

This is the shared, cross-repository steering document for MicroZen. The same
file is kept in both repositories so each one is self-describing:

- **`MicroZen`** (this repo) - the .NET backend: gRPC API, data layer, and the
  reusable auth client package(s). Public repo `MicroZenHub/MicroZen`.
- **`MicroZen.Web`** - the Angular dashboard that catalogues services and
  authorizes connections. Private repo `MicroZenHub/MicroZen.Web`.

Repo-specific build/run/test detail lives in each repo's own steering
(`product.md`, `structure.md`, `tech.md`). This document is the single source of
truth for **product intent, the provider model, and the roadmap**. When this
document and a repo-local doc disagree about intent or roadmap, this one wins;
when they disagree about a command or a path, the repo-local `tech.md`/
`structure.md` wins.

> Accuracy note: every "current state" claim below was checked against the code
> on the `docs/steering-ecosystem` branch of both repos. "Roadmap" and "gap"
> items are **not** implemented yet - do not describe them as working.

## 1. What MicroZen is

MicroZen helps teams manage microservice-to-microservice authentication. It has
two halves that are easy to confuse, so keep them distinct:

1. **Drop-in auth packages** (the backend's `MicroZen.Core` plus one `MicroZen.Auth.<Provider>` package each for Cognito, Supabase, Entra, Auth0 and Google).
   A service installs the package, points it at its MicroZen authority, and the
   package dynamically fetches the client IDs/secrets that are allowed to call
   it and wires up token validation. The goal: **add a new allowed client or
   auth flow without changing or redeploying the service's code.**
2. **A dashboard** (`MicroZen.Web`) to catalogue services and micro-frontends,
   visualize how they connect, and authorize connections between them.

The product intent is to be **provider-agnostic**: the same drop-in experience
across multiple identity providers, offered as **per-provider packages** so a
consumer pulls in only the provider they use.

## 2. Two separate auth concerns (read this before touching auth)

These are different and must not be conflated in code or docs:

| Concern                    | What it authenticates                       | Where it lives today                                                                 | Provider today                                                     |
| -------------------------- | ------------------------------------------- | ------------------------------------------------------------------------------------ | ------------------------------------------------------------------ |
| **Dashboard user auth**    | A human logging into the MicroZen dashboard | `MicroZen.Web` -> `SupabaseAuthService`                                              | **Supabase** (email/password + Google, GitHub social login)        |
| **Catalogued client auth** | A microservice calling another microservice | `MicroZen` -> `MicroZen.Core` + `MicroZen.Auth.<Provider>` package + API `X-API-Key` | **AWS Cognito, Supabase, Entra, Auth0, Google** (one package each) |

So the dashboard's own login runs on Supabase; the auth _flows MicroZen manages
for its users' services_ run (today) against AWS Cognito. The business has moved
from Cognito to Supabase, so **Supabase is a first-class MicroZen provider**, not
a temporary dashboard-only choice. The provider model and roadmap below treat
Supabase as a peer of Cognito, Entra, Auth0, and Google.

## 3. Provider model

### Current state

- The backend is split into `MicroZen.Core` (provider-independent: state,
  config, authority gRPC client, grant-type definitions, JWT plumbing, the
  `IMicroZenAuthProvider` contract and `AddMicroZenAuth`) and one package per
  provider: `MicroZen.Auth.Cognito`, `.Supabase`, `.Entra`, `.Auth0` and `.Google`
  (for example `core/csharp/MicroZen.Auth.Cognito/CognitoAuthProvider.cs`). A provider
  package implements `IMicroZenAuthProvider` and exposes one entry point
  (`AddMicroZenCognito(...)` / `UseMicroZenCognito()`, and the same for each provider) that calls into Core.
- The gRPC `Provider` enum (`MicroZen.Api/Protos/client.proto`) has AWS (0),
  Azure (1), Google (2), Supabase (3) and Auth0 (4). Okta is not covered (#155).
  The dashboard's `MicroZenProvider` enum still lists only AWS, Azure and Google;
  adding Supabase and Auth0 there is MicroZen.Web #23.
- The **API host** (`MicroZen.Api/Program.cs`) can select only **cognito** (the
  default) or **supabase**, through `MicroZen:Provider`. Any other value stops
  startup. The Entra, Auth0 and Google packages are for consumer services and are
  not wired into the API host. A host that accepts several providers is #158.
- Each provider package copies its own JWT plumbing today (#157). The packages are
  not published to NuGet yet (#156).

### Target state (roadmap)

The core/Cognito split is done (#69). The remaining providers follow the same
pattern; consumers import only the provider package they need:

- **`MicroZen.Core`** - shared, provider-independent code (state, config, gRPC
  client to the MicroZen authority, grant-type definitions, JWT plumbing).
- **`MicroZen.Auth.Cognito`** - AWS Cognito provider (done).
- **`MicroZen.Auth.Supabase`** - Supabase provider (done, #70). First-class, given
  the business move to Supabase. It validates Supabase access tokens (`RS256` and
  `ES256` only) against the project JWKS, and takes authorization code with PKCE
  and refresh token.
- **`MicroZen.Auth.Entra`** - Microsoft Azure Entra (done, #71). Needs `MicroZen:Entra:Tenants` and `MicroZen:Entra:Audiences`.
- **`MicroZen.Auth.Auth0`** - Auth0 (done, #72; Okta is a separate provider, #155).
- **`MicroZen.Auth.Google`** - Google Auth (done, #73: validates Google ID tokens).
- Further providers follow the same `MicroZen.Auth.<Provider>` pattern.

Do not add new providers to `MicroZen.Core`: each new provider is its own
`MicroZen.Auth.<Provider>` project implementing `IMicroZenAuthProvider`.

### Provider rollout order (intended)

1. AWS Cognito (done - the baseline).
2. Supabase (first-class; business priority) (done, #70).
3. Microsoft Azure Entra (done, #71).
4. Auth0 (done, #72). Okta follows in #155.
5. Google Auth (done, #73).
6. Others, same pattern.

## 4. Supported auth flows and gaps

Grant types are modeled in three places that currently **disagree**, which is
itself a gap to close:

- Package enum `OAuth2GrantType` (`MicroZen.Core/Definitions/OAuth2GrantType.cs`):
  AuthorizationCode, AuthorizationCodeWithPKCE, ClientCredentials, DeviceAuthorization,
  RefreshToken.
- gRPC/data enum `GrantType` (`MicroZen.Api/Protos/client.proto`) and the
  dashboard enum `MicroZenOAuth2GrantType`: AuthorizationCode,
  AuthorizationCodeWithPkce, ClientCredentials, DeviceAuthorization,
  RefreshToken. Implicit (4), Hybrid (5) and ResourceOwnerPassword (6) were
  formally dropped (OAuth2 security BCP / out of scope); the numbers and names
  are `reserved` in the proto.

### What actually works, per provider

Each package validates the access token (or, for Google, the ID token) that a
flow produces; the flow itself runs at the identity provider. A package maps
grant types to a handler in its `AddAuthentication`, and a grant type it cannot
map throws `NotImplementedException` at startup. The API host is wired with
**Authorization Code with PKCE** (`MicroZen.Api/Program.cs`).

| Provider | Grant types accepted                                                                     | Config                                               |
| -------- | ---------------------------------------------------------------------------------------- | ---------------------------------------------------- |
| Cognito  | Authorization Code, PKCE, Refresh Token, Client Credentials, Device Authorization        | `MicroZen:*` (see `MicroZen.Auth.Cognito/README.md`) |
| Supabase | PKCE and Refresh Token only (`RS256`/`ES256` against the project JWKS)                   | `MicroZen:Supabase` (`Issuers`, `Audience`)          |
| Entra    | User grants (Authorization Code, PKCE, Device, Refresh), or Client Credentials, not both | `MicroZen:Entra` (`Tenants`, `Audiences`)            |
| Auth0    | Authorization Code, PKCE, Refresh Token, Client Credentials, Device Authorization        | `Auth0:Domain`, `Auth0:Audience`                     |
| Google   | Authorization Code, PKCE, Device, Refresh Token (ID tokens only); no Client Credentials  | none                                                 |

In Cognito and Auth0 a host that lists several grant types uses the first handler
that matches (code grants, then client credentials, then device). Supabase accepts
only user tokens whose `role` is `authenticated`.

### What works (Google)

`MicroZen.Auth.Google` (`GoogleAuthProvider.cs`, `Flows/`) validates Google **ID tokens** only; Google access tokens are
opaque and are rejected with 401.

- **Authorization Code**, **Authorization Code with PKCE**, **Device Authorization** and **Refresh Token** (one handler).
- **Client Credentials** is not supported (Google OAuth clients have no such grant): it throws `NotImplementedException`.
- The `aud` claim must be a client registered in MicroZen with provider Google. A Google `sub` is not a Guid, so it
  gets 403 on the MicroZen API's tenant-scoped RPCs until the identity link table (#154) exists.

### Documented gaps

Device Authorization and Refresh Token are accepted by the packages above (see the
table). Known gaps:

- **Grant-type enums are inconsistent** across the package, the proto, and the
  dashboard (DeviceCode vs DeviceAuthorization; RefreshToken only in the package;
  dashboard still lists the dropped Implicit/Hybrid/ResourceOwnerPassword). Reconcile them.
- **The dashboard offers flows the backend rejects.** The grant-type picker
  (`MicroZen.Web` `libs/clients/src/lib/models/grant-type.model.ts`) marks
  Authorization Code, PKCE, Client Credentials, Implicit, and Resource Owner
  Password (both now dropped from the backend) as "available in AWS Cognito", but the package only implements the
  first three. A user can save a credential whose flow the package cannot honor.
- **Auth0 and Google users get 403 on the MicroZen API's own user RPCs.** Their
  `sub` is not a Guid, so per-organization authorization (#79) cannot map it to a
  user until the identity link table exists (#154). The API-key RPCs are not
  affected (#144, #146).
- **Roles** are not built; organization membership is full access (#145).
- **Shared JWT plumbing** is copied into each provider package (#157), and the
  packages are **not on NuGet** yet (#156).
- **One provider per API host** (`cognito` or `supabase`); a multi-provider host is #158.
- **Okta** is not covered by any package or by the `Provider` enum (#155).
- **The dashboard** does not list Supabase or Auth0 as providers (MicroZen.Web #23).

## 5. Dependency auto-patching (roadmap, not built)

A planned capability, separate from auth: monitor dependencies and open PRs into
**GitHub or GitLab** to auto-patch packages, driven by configurable update
strategies, across these package ecosystems:

- **.NET** (NuGet)
- **Node** (npm)
- **Python** (pip/poetry)
- **Go** (Go modules)

None of this exists in either repo today. Document it as roadmap only.

## 6. Multi-language client packages (roadmap)

The product intent is a drop-in package "in multiple languages." Today only the
**.NET** packages exist (`MicroZen.Core` and the five `MicroZen.Auth.<Provider>` packages). Planned client packages, so
non-.NET services get the same drop-in experience:

- **Node** client package.
- **Python** client package.
- **Go** client package.

These are roadmap. (Note: the same four ecosystems appear in the auto-patching
feature above, but these are two distinct efforts - client SDKs vs. dependency
patching.)

## 7. How the two repos connect at runtime

- The dashboard (`MicroZen.Web`) calls the .NET API over HTTP/JSON for
  **clients** and **organizations** (`ClientHttpService`,
  `OrganizationHttpService`) at `environment.apiUrl`
  (`https://localhost:7070` in development).
- The .NET API exposes gRPC with JSON transcoding; the dashboard uses the
  transcoded JSON endpoints.
- Dashboard **user login** does not go through the .NET API - it goes to
  Supabase directly.
- See `MicroZen` `docs/architecture.md` for the backend request-flow diagram.
  (That diagram currently describes the dashboard as an external Cognito/PKCE
  client and labels it "Angular 17 + Ionic/Capacitor"; both are stale - the
  dashboard is Angular 21 with no Ionic and logs in via Supabase. Treat this
  ecosystem doc as authoritative on that point.)

## 8. Security posture (differences to be aware of)

- **Nx Cloud token.** The backend (`MicroZen`) deliberately keeps its Nx Cloud
  token out of `nx.json` and sources it from the `NX_CLOUD_ACCESS_TOKEN` secret.
  The frontend (`MicroZen.Web`) currently commits an `nxCloudAccessToken` in
  `nx.json`, and it decodes to a **read-write** token. This is a mismatch worth
  closing: a committed read-write token should be rotated and moved to a secret.
- **Supabase anon key.** `MicroZen.Web` commits the Supabase **anon** key in
  `libs/environment/src/environment.development.ts`. Anon keys are public by
  design, but Row-Level Security must be the real guard; do not rely on the key
  being secret.

## 9. Glossary

- **Authority** - the MicroZen API instance a package talks to (`AuthorityUrl`)
  to fetch allowed client credentials.
- **Client** - a catalogued service/app (API, Web, Desktop, Mobile) in MicroZen.
- **Provider** - an identity platform (Cognito, Supabase, Entra, Auth0, Google).
- **Catalogued client auth** vs **dashboard user auth** - see section 2.
