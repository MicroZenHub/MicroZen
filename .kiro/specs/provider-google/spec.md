# Spec: #73 - Google provider package (`MicroZen.Auth.Google`)

Issue: MicroZenHub/MicroZen [#73](https://github.com/MicroZenHub/MicroZen/issues/73). Epic: [#77](https://github.com/MicroZenHub/MicroZen/issues/77).
Follows: #69 (merged: `MicroZen.Core` + `MicroZen.Auth.Cognito` split), #79 (merged: per-organization authorization, PR #147), #144 (merged: `X-API-Key` scheme, PR #146).
Siblings: #70 Supabase, #71 Entra, #72 Auth0. Section 11 lists every file or concept they also touch.
Reconciled with the conductor's decisions (section 15). **The #73 code PR depends on the foundation PR** (section 11): it must merge first.
Base checked: `origin/main` @ `0e6f2de`. Scope: `core/csharp` (new project, tests, solution), `.kiro/steering`, `core/csharp/MicroZen.Core/README.md`. .NET only. Dashboard changes are a follow-up (section 10), not part of the code PR.

> SPEC ONLY. This document contains no production code changes.

---

## 1. Problem

`Google` is already a value of the proto `Provider` enum and of the dashboard's `MicroZenProvider` enum, so a user can catalogue a Google client today. Nothing validates a Google token. Quoted from `core/csharp/MicroZen.Api/Protos/client.proto`:

```proto
enum Provider {
  // AWS Cognito
  AWS = 0;
  // Azure Entra
  Azure = 1;
  // Google Identity Platform
  Google = 2;
}
```

A service that wants "allow these Google OAuth clients, and add more without a redeploy" has no package. Cognito is the only provider (`MicroZen.Auth.Cognito`). This issue adds `MicroZen.Auth.Google`, an `IMicroZenAuthProvider` that validates Google-issued ID tokens against the Google OAuth clients registered in MicroZen.

What the package is: a consumer package. A service installs it, points it at its MicroZen authority, and calls `AddMicroZenGoogle(...)`. It is not wired into `MicroZen.Api` itself (section 7.3).

## 2. What Google really supports

Facts below come from Google's documentation (checked 2026-12-24):

- [OpenID Connect](https://developers.google.com/identity/openid-connect/openid-connect): discovery document at `https://accounts.google.com/.well-known/openid-configuration`; `issuer` is `https://accounts.google.com`, `jwks_uri` is `https://www.googleapis.com/oauth2/v3/certs`. ID tokens carry `iss` = `https://accounts.google.com` **or** `accounts.google.com`, `aud` = the OAuth client id, `sub` = "unique among all Google Accounts and never reused", max 255 ASCII characters (docs example: `10769150350006150715113082367`, 29 digits). ID tokens have no `scope` and no `token_use` claim. `email` and `hd` are not stable identifiers.
- Access tokens (`ya29....`) are opaque, not JWTs. They can only be checked by calling Google (tokeninfo/userinfo), not by local signature validation.
- [Limited-input device flow](https://developers.google.com/identity/protocols/oauth2/limited-input-device): `https://oauth2.googleapis.com/device/code`, supported only for the scopes `openid`, `email`, `profile` plus Drive `drive.appdata`/`drive.file` and YouTube. With `openid` the token response includes an ID token.
- Service accounts: [ID tokens for a service account](https://docs.cloud.google.com/docs/authentication/get-id-token) (metadata server, impersonation) are Google-signed JWTs whose `aud` is whatever audience the caller asked for. Google's token endpoint has no `client_credentials` grant for Google OAuth clients.

Per grant type, with what the package does:

| Grant type                  | Supported by Google?                                                                                  | Package v1                                          | What the API receives                                                                       |
| --------------------------- | ----------------------------------------------------------------------------------------------------- | --------------------------------------------------- | ------------------------------------------------------------------------------------------- |
| `AuthorizationCode`         | Yes (web server flow, returns an ID token with `openid`)                                              | **Supported**                                       | Google **ID token** (JWT, RS256) as the Bearer token                                        |
| `AuthorizationCodeWithPKCE` | Yes (Google documents PKCE for the code flow)                                                         | **Supported**                                       | Same ID token                                                                               |
| `DeviceAuthorization`       | Yes, only for `openid`/`email`/`profile` and a few product scopes                                     | **Supported**                                       | Same ID token (client must request `openid`)                                                |
| `RefreshToken`              | Yes (`grant_type=refresh_token` at `https://oauth2.googleapis.com/token`)                             | **Supported**                                       | A new ID token if the original grant included `openid` (confirm with a recorded sample, Q6) |
| `ClientCredentials`         | **No.** Google OAuth clients have no client-credentials grant. Machine identity is a service account. | **Not supported**: throws `NotImplementedException` | n/a. Follow-up option: service-account ID tokens (Q1)                                       |

Consequences that shape everything below:

1. Google access tokens cannot be validated by this package. A caller must send the **ID token**, not the access token. The README must say so, and a `ya29.` token returns 401 (test in section 8).
2. The ID token's `aud` is the OAuth client id. That maps directly onto MicroZen's catalogued client (`OAuth2ClientId`), so the "allowed clients" check is an `aud` check, as it is for Cognito ID tokens.
3. There is no `token_use`, no `scope` and no `client_id` claim. Cognito's `TokenUse` and scope exemption depend on `token_use` (section 5.3), so the package must supply that, or Core must change.

## 3. Package layout and public API

New project `core/csharp/MicroZen.Auth.Google`, mirroring `MicroZen.Auth.Cognito`:

```
core/csharp/MicroZen.Auth.Google/
  GoogleAuthProvider.cs        // GoogleAuthProvider + GoogleServiceCollectionExtensions
  Flows/
    AuthorizationCode.cs       // AddAuthorizationCodeJwtBearer(builder, services)   (also used by Device + Refresh)
    DeviceAuthorization.cs     // delegates to AddAuthorizationCodeJwtBearer, like Cognito
    GoogleBearer.cs            // the one JwtBearer configuration (counterpart of Cognito's LazyBearer)
    AllowedClients.cs          // aud check against the Google clients in state
    TokenUse.cs                // sub check + marks the principal as an ID token
  MicroZen.Auth.Google.csproj
  project.json                 // { "name": "MicroZen.Auth.Google", "targets": { "lint": {} } }
  README.md
```

Public surface (same shape as `CognitoServiceCollectionExtensions`, names follow `AddMicroZen<Provider>`):

```csharp
namespace MicroZen.Auth.Google;

public class GoogleAuthProvider : IMicroZenAuthProvider
{
	public string Name => "google";
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes);
}

public static class GoogleServiceCollectionExtensions
{
	public static void AddMicroZenGoogle(this IServiceCollection services, Dictionary<string, AuthorizationPolicy>? policies = null, params OAuth2GrantType[] grantTypes)
		=> services.AddMicroZenAuth(new GoogleAuthProvider(), policies, grantTypes);

	public static void UseMicroZenGoogle(this IApplicationBuilder app) => app.UseMicroZenAuth();
}
```

`AddAuthentication` routes grant types exactly as `CognitoAuthProvider` does (quoted from `CognitoAuthProvider.cs`):

```csharp
if (grantTypes.Contains(OAuth2GrantType.AuthorizationCode) || grantTypes.Contains(OAuth2GrantType.AuthorizationCodeWithPKCE) || grantTypes.Contains(OAuth2GrantType.RefreshToken))
	builder.AddAuthorizationCodeJwtBearer(services);
else if (grantTypes.Contains(OAuth2GrantType.ClientCredentials))
	builder.AddClientCredentialsJwtBearer(services);
else if (grantTypes.Contains(OAuth2GrantType.DeviceAuthorization))
	builder.AddDeviceAuthorizationJwtBearer(services);
else
	throw new NotImplementedException("The OAuth2 Grant Types '" + ... + "' are not supported by the MicroZen Cognito provider.");
```

Google version: the first branch also takes `DeviceAuthorization`; there is no client-credentials branch, so `ClientCredentials` (alone) falls to the `throw`, with the message `"... are not supported by the MicroZen Google provider. Google has no client_credentials grant; see the package README."`. If `ClientCredentials` is passed together with a user grant, the user grant wins, as in Cognito (existing behavior, unchanged). Note for the README: do not pass `ClientCredentials` with a user flow expecting both.

`csproj`: copy of Cognito's with `Title`/`PackageId` = `MicroZen.Auth.Google`, `Description` "Google provider for MicroZen: validates Google ID tokens using the OAuth clients managed through the MicroZen API.", `Version` `0.0.1.0`, `PackageReference Include="System.Reactive"`, `ProjectReference` to `MicroZen.Core`, README packed.

C# namespace trap: `MicroZen.Auth.Google` makes the name `Google` resolve to this namespace for any code inside a `MicroZen.Auth.*` namespace. Code there that says `Google.Protobuf...` would stop compiling. Cognito and the new package do not reference `Google.Protobuf` types by name; keep it that way, or write `global::Google.Protobuf`. Put `using` directives above the file-scoped namespace line (they resolve at global scope). Risk R3.

## 4. Configuration

No Google-specific settings and no Google secrets in v1.

- The issuer is fixed (`https://accounts.google.com`), so unlike Cognito there is no pool id or region to configure.
- The allowed client ids come from `MicroZenOAuth2State` (the MicroZen authority), as for Cognito. Registering a Google OAuth client in MicroZen with provider Google is the "no redeploy" step.
- The package never reads a client secret. A Google ID token is verified with Google's public keys, so `ClientSecret` from state is not used and must not be logged. (Cognito uses secrets only for its client-credentials HMAC path; Google has no such path.)
- Existing keys, unchanged: `MicroZen:AuthorityUrl`, `MicroZen:APIKey` (set via `MicroZen__APIKey`, never in a committed file), `MicroZen:Interval`, `MicroZen:RequiredScopes`, `MicroZen:UserIdClaims`.

`appsettings.json` for a consumer:

```json
{
  "MicroZen": {
    "AuthorityUrl": "https://authority.microzen.io/{YOUR_ORGANIZATION_ID}",
    "APIKey": "set via MicroZen__APIKey",
    "Interval": 5
  }
}
```

README (new, per Cognito's README layout) tells the user: create an OAuth client of type Web (or "TVs and Limited Input devices" for the device flow) in the Google Cloud console, register its client id in MicroZen with provider Google, request the `openid` scope, send the **ID token** as the Bearer token. `assets/providers/google.png` is optional (Q9).

## 5. JWT validation

One JWT bearer scheme (`Bearer`, via `AddMicroZenAuth`), configured once at startup, reading state on every request. This is the Cognito `LazyBearer` pattern: the state is empty until the first poll (5 s after start), and while it is empty no audience is allowed, so every token is rejected (fail closed).

### 5.1 What is checked

| Rule           | Implementation                                                                                                                                                                                                           | Cognito counterpart               |
| -------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | --------------------------------- |
| Signature      | `IssuerSigningKeyResolver` returns Google's keys from the discovery document. `ValidateIssuerSigningKey = true`. `RequireSignedTokens` stays at its default (true), so `alg: none` is rejected.                          | `LazyBearer.DiscoveredKeys`       |
| Algorithm      | `ValidAlgorithms = ["RS256"]` (Google's `id_token_signing_alg_values_supported`). New hardening; Cognito does not set it.                                                                                                | none                              |
| Issuer         | `IssuerValidator`: exactly `https://accounts.google.com` or `accounts.google.com` (ordinal). Anything else, including `https://accounts.google.com/` or a look-alike host, throws `SecurityTokenInvalidIssuerException`. | `IssuerValidator` pool lookup     |
| Lifetime       | `ValidateLifetime = true` (default 5 min clock skew, as Cognito).                                                                                                                                                        | same                              |
| Audience       | `ValidateAudience = false` in the framework; replaced by `AllowedClients` below (same reason as Cognito: the allowed list changes at runtime).                                                                           | `AllowedClients`                  |
| Allowed client | `OnTokenValidated`: every `aud` value must be in the allowed set, and there must be at least one. The set is the `ClientId` of each state credential whose `Provider == Google`.                                         | `AllowedClients.IsAllowed`        |
| Token type     | `sub` must be present, 1 to 255 characters. Tokens with no `sub` return 401. A Cognito-shaped token (`token_use`/`client_id`, no `aud`) has no allowed `aud`, so 401.                                                    | `TokenUse.IsExpectedKind`         |
| Removed client | Allowed set is read from state per request. When a client leaves state, its tokens return 401 on the next request after the poll (default up to `MicroZen:Interval` = 5 minutes, same as Cognito).                       | `ClientRemovedAfterIssuance` test |
| Scope          | See 5.3.                                                                                                                                                                                                                 | `ScopeHandler`                    |

Why only `aud` and not `azp`: Google documents `aud` as the value that must be one of your client ids. `azp` can legitimately differ (for example an Android client signing in, with the server's web client as `aud`). Requiring `azp` to be allowed would reject valid tokens.

### 5.2 Keys and rotation

Google publishes its keys at the `jwks_uri` named in the discovery document and rotates them. The package uses one `ConfigurationManager<OpenIdConnectConfiguration>` (there is a single issuer, so no per-pool dictionary like Cognito's). Same code shape as Cognito's `DiscoveredKeys`:

```csharp
// The signing keys the discovery document publishes, cached, refreshed on an unknown kid.
var keys = manager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult().SigningKeys;
if (kid is null || keys.Any(k => k.KeyId == kid)) return keys;
manager.RequestRefresh(); // key rotation: refetch (rate-limited by RefreshInterval)
return manager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult().SigningKeys;
```

The manager is built from `options.Backchannel ?? new HttpClient(options.BackchannelHttpHandler ?? ...)`, with `RequireHttpsMetadata`, `RefreshInterval` and `AutomaticRefreshInterval` taken from the options, exactly as Cognito does. That is what lets the test harness inject a fake authority. The synchronous key resolver blocks a thread on a cache miss; this is the same documented shortcut as Cognito (`// shortcut:` comment is copied).

### 5.3 Scope handling (decided, Q3)

Current `ScopeHandler` (`MicroZen.Core/Authorization/ScopeAuthorization.cs`):

```csharp
if (context.User.FindFirst("token_use")?.Value == IdTokenUse)   // "id"
{
	context.Succeed(requirement);
	return Task.CompletedTask;
}
// otherwise the token's `scope` claim must contain every required scope
```

A Google ID token has neither `token_use` nor `scope`. Unchanged, Core would treat it as an access token with no scope and answer 403 to every valid Google token. Proposed: **no Core change**. After all other checks pass, the package's `OnTokenValidated` replaces any `token_use` claim on the principal with `token_use = id`, so ID tokens get the same exemption Cognito ID tokens get. This is safe because (a) it runs only after signature, issuer, lifetime and `aud` checks, and (b) it removes any existing `token_use` value first.

What this means for access control: a Google ID token is not scope-checked, so `MicroZen:RequiredScopes` does not restrict Google callers. The allowed-client (`aud`) check is the access gate, as for Cognito ID tokens. State this in the README.

### 5.4 Registration shape (quoted pattern)

`AuthorizationCode.cs` copies Cognito's:

```csharp
public static void AddAuthorizationCodeJwtBearer(this AuthenticationBuilder builder, IServiceCollection services)
{
	var oAuth2State = services.BuildServiceProvider().GetRequiredService<MicroZenOAuth2State>();
	builder.AddJwtBearer(options => GoogleBearer.Configure(options, oAuth2State));
}
```

`GoogleBearer.Configure` sets `TokenValidationParameters` (issuer validator, key resolver, `ValidAlgorithms`, `ValidateIssuer/Lifetime/IssuerSigningKey = true`, `ValidateAudience = false`), `options.Configuration = new OpenIdConnectConfiguration()` (the handler needs a configuration source; keys come from the resolver), and the events chain `AllowedClients` -> `TokenUse` (the Cognito code chains `OnTokenValidated` the same way).

The allowed-client read, in outline:

```csharp
// state is a BehaviorSubject, so Take(1).Wait() yields the latest value synchronously (as Cognito's CurrentPools does)
static HashSet<string> AllowedClientIds(MicroZenOAuth2State state) =>
	state.State.Take(1).Wait() is { } s
		? s.ClientCredentials.Where(c => c.Provider == Provider.Google).Select(c => c.ClientId).ToHashSet(StringComparer.Ordinal)
		: [];
```

The `Provider == Google` filter matters: state holds the allowed credentials of **all** providers for that service, and Cognito's code does not filter. Without the filter a Cognito client id would be an accepted Google `aud`. This depends on the authority sending `Provider`, which the foundation PR adds (section 11).

## 6. Identity mapping for per-organization authorization (#79)

How `MicroZen.Api` maps a caller today (`CallerIdentityResolver`): read the first present claim of `["sub", NameIdentifier]` (or `MicroZen:UserIdClaims`), `Guid.TryParse`, else `null`; `RequireUserId` turns `null` into `PermissionDenied` "Caller identity is not recognized." `OrganizationUser.UserId` is a `Guid` (`[EncryptColumn] public Guid UserId`).

A Google `sub` is a decimal string, up to 255 characters; the docs example has 29 digits, so it does not fit in a `ulong` and is never a Guid. For a Google caller the resolver therefore returns `null`, and every tenant-scoped RPC on a `MicroZen.Api` that accepted Google tokens would answer 403. This is the behavior decided in the #79 spec (Q9: "403 until an identity link table exists", accepted by Ben). #73 keeps it. No change to `ICallerIdentityResolver`.

The exact link that is needed to lift the 403 (issue [#154](https://github.com/MicroZenHub/MicroZen/issues/154), not in #73, shared with Auth0 #72, whose `sub` is `auth0|abc`):

```
OrganizationUserIdentity
  Id                 int  PK
  OrganizationUserId int  FK -> OrganizationUsers.Id
  Provider           int  (proto Provider value, Google = 2)
  Issuer             text (the validated iss, normalized to "https://accounts.google.com")
  Subject            text (the Google sub, max 255)
  CreatedOn/DeletedOn as BaseEntity
  UNIQUE (Issuer, Subject) WHERE DeletedOn IS NULL
```

and `ICallerIdentityResolver` gains an async lookup `(iss, sub) -> OrganizationUser.UserId` (it needs the database, and today `GetUserId` is synchronous and claims-only). Who creates a link row (invite, admin RPC, or first-login claim by verified email) is a product decision for that issue. Not decided here.

Rejected alternative: derive a Guid from the Google `sub` (for example UUIDv5 of `iss|sub`). It would remove the 403 with no table, but it fixes `OrganizationUser.UserId` to a hash nobody can reverse or pre-provision, and it conflicts with #79's decision. Listed as Q7 for completeness.

For a **consumer** service (the main use of this package) none of this applies: it reads the validated `ClaimsPrincipal`, where `sub` is the Google account id string. Document: use `sub` as the key, never `email` or `hd` as an identifier (Google's docs say so).

## 7. Interaction with the rest of the API

### 7.1 API-key path (#146)

Unchanged and independent. `Program.cs` registers the `X-API-Key` scheme (`APIKeyIdentity.Scheme`) separately and the `APIKey` policy sets `AddAuthenticationSchemes([APIKeyIdentity.Scheme])`. `MicroZen.Core`'s polling sends `X-API-Key` through gRPC call credentials, not as a Bearer token, so the Google bearer scheme never sees it. Two checks to keep covered: a request with only `X-API-Key` to a Bearer-protected route is 401 (no `sub`), and a Google ID token on an API-key route does not authenticate.

### 7.2 One provider per host

`AddMicroZenAuth` calls `AddAuthentication(JwtBearerDefaults.AuthenticationScheme)` and each provider calls `AddJwtBearer` with the default scheme name. Two providers in one host would register the same scheme twice and fail at startup. v1 keeps "one provider per host", as Cognito. Multi-provider hosts are issue [#158](https://github.com/MicroZenHub/MicroZen/issues/158).

### 7.3 `MicroZen.Api` itself

`Program.cs` and `MicroZen.Api.csproj` are not edited in v1. `AddMicroZenCognito(...)` stays; only #70 adds a `MicroZen:Provider` switch there. #73 does not add Google to the MicroZen API's own auth. Reason: the API's callers are dashboard users, and #79 already limits what non-Guid providers can do there.

### 7.4 Provider enum

Proto `Provider` already has `Google = 2` (C# name `Provider.Google`). **#73 adds no proto value and changes no proto file.** The stored column is an `int` (migration snapshot `b.Property<int>("Provider")`), so enum additions by other issues need no migration.

Numbers (decided with the conductor): `AWS = 0`, `Azure = 1` (Entra reuses it), `Google = 2` (this issue, reused), `Supabase = 3` and `Auth0 = 4` (both added by the foundation PR, C# `Provider.Supabase`, `Provider.Auth0`). `Provider` has no reserved numbers. The reserved `4`, `5`, `6` belong to `GrantType` (Implicit, Hybrid, ResourceOwnerPassword) and are a different enum. The dashboard enum gets the same numbers (MicroZen.Web [#23](https://github.com/MicroZenHub/MicroZen.Web/issues/23)).

## 8. Test plan

Project: `MicroZen.Api.Test` (xUnit, no network, no DB). Follow the existing harness: `IAuthProviderUnderTest`, `FakeOidcAuthority`, `JwtTestHost`, mirrored on `CognitoJwtIntegrationTests`.

### 8.1 Harness (from the foundation PR) and what #73 adds

The shared harness members come from the **foundation PR** and #73 uses exactly these names and does not add them:

- `TokenSpec.Claims`: a claim dictionary; a `null` value removes that claim.
- `TokenSpec.TokenUse` is nullable, plus `TokenSpec.OmitCognitoClaims`. A Google token sets `TokenUse = null` and `OmitCognitoClaims = true`, so no `token_use` and no `client_id` are minted.
- `FakeOidcAuthority.MintRaw(issuer, claims, key?)`: mints a signed token from a claim dictionary.
- `FakeOidcAuthority.AddEcKey()`: adds an EC signing key (not needed by Google, which is RS256 only).
- `JwtTestHost.StartAsync(..., config)`: extra configuration for the host.
- `IAuthProviderUnderTest.Configuration`: a default interface member.

#73 adds only its own files:

- `Harness/GoogleProviderUnderTest.cs`: `Name = "google"`, `IssuerFor(_) => "https://accounts.google.com"`, `AddAuthentication` calls `new GoogleAuthProvider().AddAuthentication(...)`, helper `Client(clientId)` returns `Credentials { ClientId, ClientSecret, Provider = Provider.Google }` (no pool, no region).
- `Harness/GoogleTokens.cs`: builds Google ID-token claims on top of `MintRaw`: `iss`, `aud`, `azp`, `sub` (numeric string), `email`, `email_verified`, `iat`, `nbf`, `exp`. The fake authority serves discovery at `issuer + "/.well-known/openid-configuration"`; with the fixed issuer that is `https://accounts.google.com/.well-known/openid-configuration`, which is what the package requests.
- `MicroZen.Api.Test.csproj`: one `ProjectReference` to `../MicroZen.Auth.Google/MicroZen.Auth.Google.csproj`, added with `dotnet add reference`. (Cognito arrives transitively through `MicroZen.Api`; Google does not, and `MicroZen.Api.csproj` is not edited.)

### 8.2 New test class `GoogleJwtIntegrationTests`

Run once per flow: `AuthorizationCode`, `AuthorizationCodeWithPKCE`, `DeviceAuthorization`, `RefreshToken` (all one token shape: ID token).

| Test                                                                                                   | Expected                                                                          |
| ------------------------------------------------------------------------------------------------------ | --------------------------------------------------------------------------------- |
| Valid ID token, registered client                                                                      | 200                                                                               |
| Valid token, `iss` = `accounts.google.com` (no scheme)                                                 | 200                                                                               |
| Token signed by a rotated key, after JWKS refresh                                                      | 200 (same technique as `Token_SignedByRotatedKey_IsAcceptedAfterJwksRefresh`)     |
| Expired / not yet valid                                                                                | 401                                                                               |
| Forged signature (same `kid`, other key) / truncated                                                   | 401                                                                               |
| `alg: none`; HS256 signed with a guessed secret                                                        | 401                                                                               |
| `iss` = `https://accounts.google.com/`, `https://accounts.google.com.evil.example`, a Cognito pool URL | 401                                                                               |
| `aud` is an unregistered client                                                                        | 401                                                                               |
| `aud` is a client registered with `Provider = AWS` only                                                | 401 (proves the provider filter)                                                  |
| `aud` array with one allowed and one unknown value                                                     | 401                                                                               |
| Client removed after issuance (`Publish([])`)                                                          | 200 before, 401 after                                                             |
| No state yet (`Publish` never called)                                                                  | 401 for every token (fail closed); scheme still registered (`RealStartup_*` pair) |
| No `sub`; `sub` of 256 characters                                                                      | 401                                                                               |
| Cognito-shaped token (`token_use=access`, `client_id`, no `aud`)                                       | 401                                                                               |
| Opaque `ya29.test` token / random string                                                               | 401                                                                               |
| Missing header / malformed header / `Basic` scheme                                                     | 401                                                                               |
| ID token with no `scope` claim                                                                         | 200 (exempt, section 5.3)                                                         |
| Token carrying its own `token_use=access` claim                                                        | 200 and `token_use` on the principal is `id` (the package overwrites it)          |
| `X-API-Key` header only, to the Bearer route                                                           | 401                                                                               |

### 8.3 Provider boundary and identity tests

- `ProviderBoundaryTests` additions: `AddMicroZenGoogle` registers Core state and the JWT bearer scheme (copy of the Cognito test); `AddMicroZenGoogle(null, ClientCredentials)` throws `NotImplementedException` whose message names Google; `Name == "google"`.
- `GoogleCallerIdentityTests` (counterpart of `CallerIdentityTokenTests`): a validated token with a real-shaped 21-digit numeric `sub` makes `/whoami` return `"null"` (resolver finds no Guid). This pins the accepted 403-until-link behavior from the #79 spec. No test maps `email` to a user: email is not an identifier.
- `Definitions/GrantTypeReconciliationTests` already compares enums; add an assertion that the proto `Provider` has `Google = 2` and C# `Provider.Google` exists, so a renumbering is caught.

### 8.4 Regression proof (mutation check)

The PR must show each test fails on broken code. Run the listed tests with the mutation applied, record "fails", revert, record "passes" in the PR description.

| Mutation (temporary)                                    | Tests that must fail                                                    |
| ------------------------------------------------------- | ----------------------------------------------------------------------- |
| Drop the `aud` allowed-client check                     | unregistered client; `Provider = AWS` only; `aud` array; removed client |
| Remove the `Provider == Google` filter                  | `Provider = AWS` only                                                   |
| Accept any issuer                                       | the three wrong-issuer cases                                            |
| Remove `ValidAlgorithms`                                | HS256 test (if the HS256 key was guessable by the test)                 |
| Remove the `token_use = id` injection                   | valid-token tests (403 instead of 200) and the `scope`-less test        |
| Remove the `sub` check                                  | no-`sub` and 256-character cases                                        |
| Skip `RequestRefresh()` on unknown `kid`                | rotated-key test                                                        |
| Read allowed ids once at startup instead of per request | removed-client test, no-state-yet test                                  |

Mutation evidence is in the PR text, not committed code.

### 8.5 Gate

`npx nx format:check`, `dotnet build core/csharp/MicroZen.Core.sln -c Release`, `dotnet test core/csharp/MicroZen.Core.sln -c Release` (all green in CI; the local scratch environment cannot compile, so CI is the authoritative run), `dotnet format --verify-no-changes` via the Nx `lint` target on the new project.

## 9. Dependencies, licenses, CI, packaging

New NuGet packages: **none**. The project uses what Cognito uses.

| Package                                                         | Where                          | License (to re-verify with `dotnet list package --include-transitive` at implementation) | New? |
| --------------------------------------------------------------- | ------------------------------ | ---------------------------------------------------------------------------------------- | ---- |
| `System.Reactive` 7.0.0 (already in `Directory.Packages.props`) | `MicroZen.Auth.Google.csproj`  | MIT                                                                                      | No   |
| `Microsoft.AspNetCore.Authentication.JwtBearer` 10.0.16         | transitive via `MicroZen.Core` | MIT                                                                                      | No   |
| `Microsoft.IdentityModel.*` (via JwtBearer)                     | transitive                     | MIT                                                                                      | No   |

Considered and rejected: `Google.Apis.Auth` (`GoogleJsonWebSignature`). It validates Google ID tokens, but it duplicates the JwtBearer pipeline that Core and the test harness are built around, caches keys its own way, and would add a package (Apache-2.0, permissive) plus its Google client dependencies for no gain. No non-permissive license is introduced. Add nothing to `Directory.Packages.props`.

CI: `.github/workflows/ci.yml` has no per-provider matrix. Adding the project to `MicroZen.Core.sln` is enough for the `dotnet restore/build/test` job; the Nx project is inferred from the `.csproj` by `@nx/dotnet`, and `project.json` opts the project into `lint`. Dependabot already covers `/core/csharp` NuGet. There is no publish workflow in the repo today, so none is touched.

Packaging and version: `GeneratePackageOnBuild` is true (as Cognito), so a Release build produces `MicroZen.Auth.Google.0.0.1.nupkg` and `.snupkg`. Version `0.0.1.0`, matching `MicroZen.Core` and Cognito. The package depends on `MicroZen.Core` through the `ProjectReference`; Core and the provider packages are versioned together until a publish process exists. No publishing is part of #73.

Solution file: `dotnet sln core/csharp/MicroZen.Core.sln add core/csharp/MicroZen.Auth.Google/MicroZen.Auth.Google.csproj`. The tool generates the project GUID; none is hand-picked. Provider PRs merge one at a time, so a later PR rebases over the adjacent solution lines.

Docs touched by the code PR. Edit **only the Google bullets and rows**; do not rewrite the shared sentences (for example "only Cognito exists"). A final docs sweep PR after all providers merge fixes those:

- `core/csharp/MicroZen.Core/README.md`: add a Google line next to the Cognito install and `Program.cs` example.
- `.kiro/steering/ecosystem.md`: mark the Google bullet in "Target state" and the rollout list done; add a Google row where grant types are listed.
- `.kiro/steering/structure.md`: add a `MicroZen.Auth.Google` bullet.
- `.kiro/steering/product.md`: add one Google bullet.
- `docs/architecture.md`: no change.
- The package's own `README.md` (new).

NuGet publishing is issue [#156](https://github.com/MicroZenHub/MicroZen/issues/156); #73 publishes nothing.

## 10. Dashboard follow-up (`MicroZenHub/MicroZen.Web`), not part of the code PR

Checked in the web repo:

- `libs/clients/src/lib/models/grant-type.model.ts`: `SUPPORTED_GRANT_TYPES` has only `[MicroZenProvider.AWS]`, with the comment "Azure and Google implement nothing today". Add:
  ```ts
  [MicroZenProvider.Google]: [
    MicroZenOAuth2GrantType.AuthorizationCode,
    MicroZenOAuth2GrantType.AuthorizationCodeWithPkce,
    MicroZenOAuth2GrantType.DeviceAuthorization,
    MicroZenOAuth2GrantType.RefreshToken,
  ],
  ```
  Do **not** list `ClientCredentials` (Google has none). Update the comment, and the spec tests for the picker (`isGrantTypeSupported(Google, ClientCredentials) === false`).
- `libs/clients/src/lib/models/microzen-provider.model.ts` and `libs/shared/src/lib/models/microzen-provider.model.ts` are identical copies and both already list `Google = 2`, label "Google Identity Platform", icon `google.svg` (the file exists in `apps/dashboard/public/`). No change needed for #73. If the sibling issues add `Supabase = 3` and `Auth0 = 4`, both copies need them (their issues, not this one).
- `client-edit.component.ts` (around lines 260 and 381) builds the credential form per provider. Check that Cognito-only fields (user pool id, region) are hidden for Google; Google needs only client id, client secret (optional) and scopes (`openid` should be suggested).
- Copy: tell the user the API must be called with the ID token, not the access token.

Tracked as MicroZen.Web [#23](https://github.com/MicroZenHub/MicroZen.Web/issues/23) (dashboard provider lists), done after the backend PR merges, so the picker never offers a flow the backend rejects (the gap `ecosystem.md` section 4 already names).

## 11. Shared touchpoints with #70 (Supabase), #71 (Entra), #72 (Auth0)

Resolved with the conductor. The foundation PR (chat-207) lands first; #73's code PR **depends on it**. Provider PRs then merge one at a time.

| #   | Touchpoint                                                                               | Resolution                                                                                                                                                                                                                             |
| --- | ---------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 1   | Proto `Provider` enum and C# `Provider`                                                  | Foundation PR adds `Supabase = 3`, `Auth0 = 4`. `Azure = 1` and `Google = 2` are reused. #73 adds nothing.                                                                                                                             |
| 2   | `OAuth2ClientCredentials.ToMessage()`                                                    | Foundation PR sets `Provider` on the message. Cognito's `CurrentPools` ignores non-`Aws` credentials (foundation PR), so Cognito and Google no longer accept each other's client ids. The Google package filters `Provider == Google`. |
| 3   | Test harness (`TokenSpec`, `FakeOidcAuthority`, `JwtTestHost`, `IAuthProviderUnderTest`) | Foundation PR adds the members named in 8.1. #73 uses them unchanged and adds only `GoogleProviderUnderTest.cs` and `GoogleTokens.cs`.                                                                                                 |
| 4   | `MicroZen.Core.sln`                                                                      | `dotnet sln add`, tool-generated GUID, no pre-assigned GUID. One provider PR merges at a time.                                                                                                                                         |
| 5   | `Program.cs`, `MicroZen.Api.csproj`                                                      | Not edited in v1. Only #70 adds a `MicroZen:Provider` switch. Multi-provider hosting is [#158](https://github.com/MicroZenHub/MicroZen/issues/158).                                                                                    |
| 6   | `MicroZen.Api.Test.csproj`                                                               | One `ProjectReference` line for the Google project, added with `dotnet add reference`; rebase over siblings' lines.                                                                                                                    |
| 7   | CI (`ci.yml`)                                                                            | Nothing. The solution picks the project up.                                                                                                                                                                                            |
| 8   | JWT plumbing (`LazyBearer`, `AllowedClients`, `TokenUse`, JWKS manager)                  | Copied into `Flows/` now. Extraction into `MicroZen.Core` is [#157](https://github.com/MicroZenHub/MicroZen/issues/157).                                                                                                               |
| 9   | Scope handling in Core (`ScopeHandler`)                                                  | No Core change. The Google package sets `token_use=id` after validation (5.3).                                                                                                                                                         |
| 10  | `ICallerIdentityResolver` and the identity link table                                    | No change in #73. A Google `sub` stays 403 until the link table, issue [#154](https://github.com/MicroZenHub/MicroZen/issues/154) (Google and Auth0). #73 creates no table and no migration.                                           |
| 11  | EF migration                                                                             | None.                                                                                                                                                                                                                                  |
| 12  | Steering docs and `MicroZen.Core/README.md`                                              | Edit only Google bullets and rows (section 9). Shared sentences are rewritten by the final docs sweep PR.                                                                                                                              |
| 13  | `Version`, `Directory.Packages.props`                                                    | `0.0.1.0`, no new `PackageVersion`. Publishing is [#156](https://github.com/MicroZenHub/MicroZen/issues/156).                                                                                                                          |
| 14  | Dashboard `grant-type.model.ts` and the duplicated provider models                       | MicroZen.Web [#23](https://github.com/MicroZenHub/MicroZen.Web/issues/23); the map is keyed by provider, so entries merge cleanly.                                                                                                     |

## 12. Risks

| #   | Risk                                                                                                                                                           | Mitigation                                                                                                                             |
| --- | -------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------- |
| R1  | Callers send the Google **access token** and get 401 with no hint.                                                                                             | README states "ID token only"; 401 behavior is tested. A `LogDebug` line on a non-JWT bearer is optional.                              |
| R2  | ID tokens skip the scope check (5.3). Anyone holding a valid ID token whose `aud` is an allowed client gets in.                                                | Same posture as Cognito ID tokens. Documented. `aud` check is the gate. `hd` restriction is an option for later (Q4).                  |
| R3  | Namespace `MicroZen.Auth.Google` shadows `Google.Protobuf` inside `MicroZen.Auth.*` namespaces.                                                                | Keep `using` lines above the file-scoped namespace; use `global::Google...` if a name is needed. CI build catches it.                  |
| R4  | Before the foundation PR the authority does not send `Provider` (touchpoint 2), so a production Google service would see no allowed clients and deny everyone. | Fails closed. The foundation PR fixes it and #73 depends on it.                                                                        |
| R5  | Allowed-client removal takes up to `MicroZen:Interval` minutes to apply.                                                                                       | Same as Cognito. Documented in README.                                                                                                 |
| R6  | Synchronous JWKS fetch blocks a request thread on a cold cache.                                                                                                | Existing documented `shortcut:` in Cognito; one fetch per cache window.                                                                |
| R7  | Google changes the issuer string or key URL.                                                                                                                   | Keys come from the discovery document, not a hard-coded URL. Issuer set is two documented strings.                                     |
| R8  | A service account ID token whose `aud` equals a registered client id passes.                                                                                   | The holder already has "Service Account OpenID Connect Identity Token Creator" on that account; no new exposure. Called out in README. |
| R9  | Copy of JWT plumbing drifts between providers.                                                                                                                 | [#157](https://github.com/MicroZenHub/MicroZen/issues/157) extracts it to Core.                                                        |
| R10 | Identity mapping: a Google user is 403 on any `MicroZen.Api` that accepted Google tokens.                                                                      | Accepted in #79 Q9. Only affects the API's own tenant RPCs; consumer services are unaffected.                                          |

## 13. Acceptance

- [ ] `core/csharp/MicroZen.Auth.Google` exists with the layout in section 3, is in `MicroZen.Core.sln`, builds in Release, and `project.json` opts into `lint`.
- [ ] `AddMicroZenGoogle` / `UseMicroZenGoogle` mirror the Cognito entry points. `AuthorizationCode`, `AuthorizationCodeWithPKCE`, `DeviceAuthorization` and `RefreshToken` work; `ClientCredentials` alone throws `NotImplementedException` naming Google.
- [ ] A valid Google ID token for an allowed Google client returns 200 without a `scope` claim. Every negative case in 8.2 returns 401.
- [ ] Tokens of clients not registered with `Provider = Google` are rejected.
- [ ] Removing a client from state denies its tokens on the next request.
- [ ] A Google-shaped numeric `sub` yields no caller id (`/whoami` = `null`), pinning the #79 Q9 behavior.
- [ ] No new NuGet dependency; no `Directory.Packages.props` change; no secrets in config or code.
- [ ] The foundation PR is merged first. No proto, migration, `Program.cs`, `MicroZen.Api.csproj` or Core code change in the #73 PR.
- [ ] Mutation evidence (8.4) in the PR description. CI green: `nx format:check`, build, tests.
- [ ] README for the package; Core README and steering docs updated per section 9 (Google bullets and rows only).
- [ ] Follow-ups already exist: MicroZen.Web #23, MicroZen #154, #156, #157, #158.

## 14. Questions for Ben (all DECIDED with the recommended default)

Ben delegated these to the conductor and reviews the spec PRs. Each row records the default as decided.

| #   | Question                                                                               | Decided                                                                                                                                                                                                |
| --- | -------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Q1  | Support machine callers through service-account ID tokens?                             | **Not in v1.** `ClientCredentials` throws. Later: register the service account email as the credential's client id, require `email` to match and `aud` to equal a configured audience. Separate issue. |
| Q2  | Copy the Cognito JWT plumbing or extract it into Core first?                           | **Copy now.** Extraction is #157.                                                                                                                                                                      |
| Q3  | Scope-exempt Google ID tokens by injecting `token_use=id`, or change `ScopeHandler`?   | **Inject in the package.** No Core change.                                                                                                                                                             |
| Q4  | Optional hosted-domain (`hd`) allow list?                                              | **No for v1.** Add when asked.                                                                                                                                                                         |
| Q5  | Ship `Provider = Provider` in `ToMessage()` as a prerequisite PR?                      | **Yes**, in the foundation PR, which #73 depends on.                                                                                                                                                   |
| Q6  | Does a refresh return a new ID token when the grant had `openid`? (Not verified live.) | **Supported.** The implementer records one redacted real sample in the PR. With no ID token there is no JWT to validate, so the package is safe either way.                                            |
| Q7  | Link table or derived UUIDv5 Guid from `iss+sub`?                                      | **Link table** (#154), as decided in #79 Q9. Google stays 403 until then.                                                                                                                              |
| Q8  | Provider numbers: `Supabase = 3`, `Auth0 = 4`, Entra reuses `Azure = 1`?               | **Yes**, added by the foundation PR.                                                                                                                                                                   |
| Q9  | Add `assets/providers/google.png`?                                                     | **No.** Text heading only.                                                                                                                                                                             |
| Q10 | Several providers in one host?                                                         | **No for v1.** Issue #158.                                                                                                                                                                             |

## 15. Reconciliation log

Conductor reconciliation after reading all four specs: foundation PR first (touchpoints 1 to 3), tool-generated solution GUID, no `Program.cs` or `MicroZen.Api.csproj` edits, Google-only docs edits followed by a docs sweep PR, follow-up issues referenced (#154, #156, #157, #158, MicroZen.Web #23), and Q1 to Q10 recorded as decided.
