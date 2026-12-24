# Spec: #71 - Microsoft Entra provider package (`MicroZen.Auth.Entra`)

Issue: MicroZenHub/MicroZen [#71](https://github.com/MicroZenHub/MicroZen/issues/71), part of epic #77.
Follows: #69 (merged: `MicroZen.Core` + `MicroZen.Auth.Cognito` split), #106 (Cognito JWT integration tests), #144 (merged, PR #146: `X-API-Key` auth), #79 (merged, PR #147: per-organization authorization; spec `.kiro/specs/org-authorization/spec.md`).
Siblings: #70 Supabase, #72 Auth0, #73 Google. Follow-up issues referenced instead of described here: #154 identity link table, #156 NuGet publish, #157 extract shared JWT plumbing into Core, #158 multi-provider host, MicroZen.Web #23 dashboard provider and grant lists.

**Depends on the foundation PR** (section 11), which lands first. Reconciled with the conductor's decisions of 2026-12-24 (section 15).
Status: spec only. No production code is written by this document.

Everything below was read from `origin/main` (head `0e6f2de`), not from the README. Code quoted is real.

## 1. Problem

`Provider.Azure = 1` exists in the proto and the dashboard, and `.kiro/steering/ecosystem.md` section 3 lists `MicroZen.Auth.Entra` as rollout step 3. Nothing implements it. A service that uses Microsoft Entra ID (formerly Azure AD) cannot use MicroZen's drop-in package.

Goal: a package `MicroZen.Auth.Entra`, shaped like `MicroZen.Auth.Cognito`, that a service installs to validate Entra-issued JWTs against the clients MicroZen says are allowed, with no redeploy when the allow-list changes.

### 1.1 Facts from the code that shape this spec

1. A provider is `IMicroZenAuthProvider { string Name; void AddAuthentication(AuthenticationBuilder, IServiceCollection, OAuth2GrantType[]) }` plus a `static` extension class with `AddMicroZen<Provider>` / `UseMicroZen<Provider>` that delegate to `Initialization.AddMicroZenAuth(provider, policies, grantTypes)` and `Utilization.UseMicroZenAuth()` (`MicroZen.Core/IMicroZenAuthProvider.cs`, `Initialization.cs`).
2. `AddMicroZenAuth` registers ONE scheme: `services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)`, then asks the provider to call `builder.AddJwtBearer(...)` (default scheme name, `"Bearer"`). Two providers in one host would both call `AddJwtBearer` with the same name and fail at startup.
3. The allowed clients arrive through `MicroZenOAuth2State` as `OAuth2Credentials` (proto). The state is empty for the first 5 s after start, so Cognito reads it on every request (`LazyBearer`) and fails closed while it is empty.
4. **Gap in the current API (verified, affects every provider).** `OAuth2ClientCredentials.ToMessage()` (`MicroZen.Api/Entities/AuthCredentials/OAuth2ClientCredentials.cs`) sets only `Id`, `Name`, `ClientId`, `ClientSecret`, so `Provider` never reaches a package and always reads as the proto default (AWS). The foundation PR fixes this (section 11). Entra then keeps only credentials with `Provider == Azure`. Tenant, audience and instance are **not** registry data: they come from package config (section 4).
5. `ScopeHandler` (`MicroZen.Core/Authorization/ScopeAuthorization.cs`) reads only the `scope` claim (space-delimited) and exempts tokens whose `token_use` is exactly `id`. Entra tokens carry `scp` (delegated) or `roles` (app), never `scope`, and never `token_use`. Without handling, every Entra token gets 403.
6. `CallerIdentityResolver` (#79) reads, in order, the claims in `MicroZen:UserIdClaims` (default `["sub", ClaimTypes.NameIdentifier]`). The first claim that is present decides; a non-Guid value means "unmappable" and the call gets `PermissionDenied`. `OrganizationUser.UserId` is `Guid`.
7. `MicroZen.Api/Program.cs` registers only Cognito (#71 does not edit it, section 11): `builder.Services.AddMicroZenCognito(policies, OAuth2GrantType.AuthorizationCodeWithPKCE);` and `app.UseMicroZenCognito();`. `MicroZen.Api.csproj` has a `ProjectReference` to `MicroZen.Auth.Cognito`.

## 2. What Entra is, and which grant types it can really support

Microsoft Entra ID is Microsoft's cloud identity provider and OAuth 2.0 / OIDC authorization server. Endpoints are per tenant: `https://login.microsoftonline.com/{tenant-id}/oauth2/v2.0/{authorize|token|devicecode}`. Sources: Microsoft Learn, "Access tokens in the Microsoft identity platform" and "Access token claims reference" (read 2026-12-24).

MicroZen's package is a **resource server**: it validates a bearer token. It does not run the grant. So "supported" here means "Entra can issue a token through this grant, and the package can validate that token". The package cannot tell which grant produced a token (Entra has no grant-type claim); it can only tell a user token from an app token (section 5.6).

| MicroZen grant (`OAuth2GrantType`) | Entra can issue it?                                                                                                                            | Package validates it? | Notes                                                                                                                                                                                                                          |
| ---------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------- | --------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `AuthorizationCode`                | Yes (`/authorize` + `/token`; confidential web app with a secret or certificate)                                                               | Yes                   | Access token carries `scp`.                                                                                                                                                                                                    |
| `AuthorizationCodeWithPKCE`        | Yes. Required for the "single-page application" and public-client platforms.                                                                   | Yes                   | Same token shape as the row above.                                                                                                                                                                                             |
| `ClientCredentials`                | Yes (app-only; scope is `{resource}/.default`; needs an app role on the API and admin consent)                                                 | Yes                   | Token has `roles`, no `scp`, no user. `oid` and `sub` are the client's service-principal id.                                                                                                                                   |
| `DeviceAuthorization`              | Yes (`/devicecode`; the client app must have "Allow public client flows" on)                                                                   | Yes                   | User access token, same shape as authorization code.                                                                                                                                                                           |
| `RefreshToken`                     | Yes, when the client asks for `offline_access`. The client exchanges the refresh token at `/token`; the new access token is an ordinary token. | Yes                   | Resource server sees nothing special, same as Cognito (`CognitoAuthProvider` routes it to the authorization-code handler). Refresh tokens for single-page apps expire after 24 h; that is a client concern, not the package's. |
| Implicit, Hybrid, ROPC             | Entra offers them                                                                                                                              | n/a                   | Dropped from MicroZen on purpose (proto `reserved 4, 5, 6`). Not supported and not to be re-added.                                                                                                                             |

Result: all five current MicroZen grants are honestly supportable on Entra, for validation. The dashboard can mark all five selectable for Azure once the package ships (section 12).

Honest limits:

- Validation only. MicroZen does not create Entra app registrations, app roles, consent or secrets. Those are done in the Entra portal by the customer; the README will say so.
- A client-credentials token is only issued by Entra if the API app registration defines an app role and an admin granted consent. If the token has no `roles` the package rejects it (5.6).
- Personal Microsoft accounts (tenant `9188040d-6c67-4c5b-b112-36a304b66dad`) are only valid if that tenant id is registered like any other tenant. Not special-cased.

## 3. Package layout and public API (mirrors Cognito)

```text
core/csharp/MicroZen.Auth.Entra/
  EntraAuthProvider.cs        // IMicroZenAuthProvider, Name => "entra"; EntraServiceCollectionExtensions
  EntraOptions.cs             // bound from MicroZen:Entra
  EntraTenants.cs             // validated tenant list from MicroZen:Entra:Tenants
  Flows/
    AuthorizationCode.cs      // user-token scheme (code, PKCE, device, refresh)
    ClientCredentials.cs      // machine-token scheme
    LazyBearer.cs             // per-request state read, issuer + key resolution
    AllowedClients.cs         // azp / appid must be allowed for the token's tenant
    TokenKind.cs              // user vs app token; builds the scope claim
  MicroZen.Auth.Entra.csproj
  project.json                // {"name": "MicroZen.Auth.Entra", "targets": {"lint": {}}}
  README.md
```

Public API, same shape and signatures as Cognito:

```csharp
public class EntraAuthProvider : IMicroZenAuthProvider
{
	public string Name => "entra";
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes);
}

public static class EntraServiceCollectionExtensions
{
	public static void AddMicroZenEntra(this IServiceCollection services, Dictionary<string, AuthorizationPolicy>? policies = null, params OAuth2GrantType[] grantTypes)
		=> services.AddMicroZenAuth(new EntraAuthProvider(), policies, grantTypes);

	public static void UseMicroZenEntra(this IApplicationBuilder app) => app.UseMicroZenAuth();
}
```

Grant-type selection (mirrors `CognitoAuthProvider`, with one deliberate difference):

```csharp
bool user = grantTypes.Contains(AuthorizationCode) || grantTypes.Contains(AuthorizationCodeWithPKCE)
         || grantTypes.Contains(DeviceAuthorization) || grantTypes.Contains(RefreshToken);
bool machine = grantTypes.Contains(ClientCredentials);
if (user && !machine) builder.AddAuthorizationCodeJwtBearer(services);      // user tokens only
else if (machine && !user) builder.AddClientCredentialsJwtBearer(services); // app tokens only
else throw new NotImplementedException("The OAuth2 Grant Types '...' are not supported by the MicroZen Entra provider."); // empty or mixed
```

The difference from Cognito: Cognito silently picks the user handler when both user and client-credentials grants are requested, so a service that asked for both gets only one. Entra throws on a mix. Reason: an Entra app-only token has a Guid `oid`/`sub`, so a host that accepted both kinds could let a service principal pass `ICallerIdentityResolver` as if it were a user (6.3). Decided (Q3).

Dependencies on other packages: `MicroZen.Core` only (project reference), as Cognito does. Namespace `MicroZen.Auth.Entra`, `Version` `0.0.1.0`, same csproj properties as Cognito (`net10.0`, `GenerateDocumentationFile`, `GeneratePackageOnBuild`, `IncludeSymbols`/`snupkg`, `PackageReadmeFile`), `Description` "Microsoft Entra provider for MicroZen: validates Entra JWTs using the clients managed through the MicroZen API." The nuget `PackageId` is `MicroZen.Auth.Entra`.

## 4. Configuration

### 4.1 Options (`MicroZen:Entra`, non-secret)

Same pattern as the `MicroZen` section that `MicroZenAppConfig` binds (`AuthorityUrl`, `APIKey`, `Interval`); the extra `Entra` subsection is ignored by that binder.

| Key                                        | Required | Default                                                  | Meaning                                                                                                               |
| ------------------------------------------ | -------- | -------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------- |
| `MicroZen:Entra:Tenants` (array of Guids)  | Yes      | none; startup throws if empty or any entry is not a Guid | The Entra tenants whose tokens this service accepts. Each is an exact tenant id.                                      |
| `MicroZen:Entra:Audiences` (string array)  | Yes      | none; startup throws if empty                            | What `aud` must be: this API's Application (client) ID GUID and/or its Application ID URI (e.g. `api://<guid>`).      |
| `MicroZen:Entra:Instance`                  | No       | `https://login.microsoftonline.com`                      | Authority host for v2 issuers and metadata. Lets a deployment point at a national cloud (untested, R11).              |
| `MicroZen:Entra:AcceptedTokenVersions`     | No       | `["1.0","2.0"]`                                          | Which `ver` values to accept (5.2).                                                                                   |
| `MicroZen:RequiredScopes` (existing, Core) | No       | `api/read`                                               | The scope or role the token must carry. For Entra set it to a real scope/role of the API registration (6.4). Not new. |

Env var spelling follows .NET: `MicroZen__Entra__Tenants__0=<guid>`, `MicroZen__Entra__Audiences__0=api://...`. Never hardcode a tenant, client id or audience in code.

### 4.2 What comes from config and what comes from the MicroZen registry

- **Config (this section):** tenants, audiences, instance, token versions. There is no registry field for the tenant: the issuer locator comes from package config for every provider. No proto field, entity column, migration or dashboard field is added for it.
- **Registry (`MicroZenOAuth2State`):** the allowed calling applications. Credentials with `Provider == Azure` supply `client_id` = the allowed caller's Application (client) ID. The set is the same for every configured tenant (the registry does not say which tenant a client belongs to). Consequence: a client id registered once is allowed from every configured tenant. Accepted for v1.
- `client_secret` is **not used** by the Entra package (Entra signs with asymmetric keys; a secret is never a validation input) and must never be logged. This differs on purpose from `ClientCredentials.AddClientCredentialsJwtBearer` in Cognito, which also accepts the client secret as an HMAC key; Entra must not copy that.

A tenant that is not a Guid (`common`, `organizations`, `consumers`, a domain name) is a startup error, never a wildcard. Those values make the issuer a template, so accepting them would accept tokens from any tenant.

### 4.3 Secrets

None live in the package. MicroZen's own API key stays in `MicroZen:APIKey` (existing). The package holds no Entra client secret.

## 5. JWT validation

One JWT bearer scheme, registered at startup, state read on every request (copy of Cognito's `LazyBearer` approach, so a client added or removed in MicroZen takes effect without redeploy and an empty state rejects everything).

### 5.1 Allowed tenants and clients

Tenants are the fixed `MicroZen:Entra:Tenants` list. Allowed clients are read per request: `CurrentClientIds(state)` takes the latest state, keeps credentials with `Provider == Azure`, and returns their client ids. Empty state, or no Entra credentials: no client is allowed and every token is rejected (401), even for a configured tenant.

### 5.2 Issuer, v1 and v2 tokens

An Entra API's access token version is set by the API app registration (`requestedAccessTokenVersion` in the manifest: `null` or `1` gives v1.0 tokens, `2` gives v2.0). Both are common, so both must validate. Per tenant `{tid}` the two issuers are different strings:

| `ver` | `iss`                            | Metadata (keys and issuer)                                                                                   |
| ----- | -------------------------------- | ------------------------------------------------------------------------------------------------------------ |
| 2.0   | `{Instance}/{tid}/v2.0`          | `{Instance}/{tid}/v2.0/.well-known/openid-configuration`                                                     |
| 1.0   | `https://sts.windows.net/{tid}/` | `{Instance}/{tid}/.well-known/openid-configuration` (Microsoft: read the v1 document to validate a v1 token) |

Rules (all fail closed):

- `IssuerValidator`: the token's `iss` must equal, byte for byte, one of the two strings above for a configured tenant, **and** the `ver` claim must match the form (`2.0` with the v2 issuer, `1.0` with the v1 issuer), **and** the version must be in `AcceptedTokenVersions`. Anything else throws `SecurityTokenInvalidIssuerException`.
- `tid` claim must equal the tenant in the issuer. (Belt and braces; it is a signed claim.)
- No `common` / `organizations` / `consumers` issuer templates anywhere (4.2).
- Multi-tenant: "multi-tenant" means several configured tenants, each its own exact issuer pair. A service that serves customers from many tenants lists each tenant id in `MicroZen:Entra:Tenants`. There is no "accept any tenant" switch. Decided (Q4).

### 5.3 Audience

`ValidateAudience = true`, `ValidAudiences = MicroZen:Entra:Audiences`. This is **different from Cognito**, which turns audience validation off because Cognito ID tokens put the client in `aud` and access tokens have no `aud`. Entra access tokens always have the API as `aud` (v2: the client id GUID; v1: the App ID URI, or the client id GUID depending on the registration), so validating it is possible and required: accepting a token whose `aud` is a different API in the same tenant is the confused-deputy hole Microsoft warns about.

### 5.4 Caller (client) check, same idea as `AllowedClients`

The calling application must be one MicroZen allows (5.1). The caller id is a claim whose name depends on the version: v2 `azp`, v1 `appid`. Take the one for the token's `ver`; missing, or not in the current Azure client-id set, fails the token. This runs on every request from the current state, so removing a client in MicroZen denies its already-issued tokens on the next call (the "removed-client denial", test `ClientRemovedAfterIssuance_IsDenied` in Cognito's suite). Removing every Azure credential denies all tokens. Removing a tenant from config takes effect at restart.

### 5.5 Signing keys, metadata and rotation

- Per `(configured tenant, version)` a `ConfigurationManager<OpenIdConnectConfiguration>` over the metadata URL in 5.2, cached in a `ConcurrentDictionary`, built on the same `HttpDocumentRetriever` / `options.Backchannel` construction Cognito uses (so tests can inject a fake handler). `RefreshInterval` and `AutomaticRefreshInterval` come from the JwtBearer options.
- `IssuerSigningKeyResolver` returns the cached keys; if the token's `kid` is not among them it calls `RequestRefresh()` once and re-reads (Cognito's rotation logic). Entra rotates signing keys periodically and can do an emergency rollover, so this path matters.
- `ValidAlgorithms = [SecurityAlgorithms.RsaSha256]`. No symmetric keys, no `alg: none`.
- `RequireHttpsMetadata` stays at its default (`true`).
- Known shortcut inherited from Cognito: the resolver is synchronous, so the first key fetch blocks one thread. Cached afterwards. Mark it `// shortcut:` like Cognito does.

### 5.6 Token kind and the scope claim (replaces Cognito's `token_use`)

Entra has no `token_use`. After the token validates, `OnTokenValidated` classifies it from signed claims:

- **User token**: has `scp`.
- **App token**: has no `scp`, has `roles`, and `sub == oid` (a service principal's tokens carry the same value in both).
- **Anything else is rejected (401)**: an ID token (no `scp`, no `roles`), a token with neither, or an app-shaped token with `sub != oid`. Microsoft's guidance is that ID tokens are not API credentials, so the package takes no `id`-token exemption.

The user-flow scheme accepts only user tokens; the client-credentials scheme accepts only app tokens (mirrors `TokenUse.Require(options, machineToken)`, and keeps a user token from standing in for an app token and the reverse). A user token with app roles has both `scp` and `roles`; it is a user token.

Scope claim, so Core's `ScopeHandler` works without a Core change:

- For a user token, add a `scope` claim whose value is the `scp` value (already space-delimited) joined with any `roles` values.
- For an app token, add a `scope` claim from the `roles` values.
- Add `token_use = access`. `ScopeHandler` only exempts the exact value `id`, so Entra tokens are never exempt. Remove any pre-existing `token_use` claim first so a token cannot carry its own.

This runs in the package's `OnTokenValidated` (after the allowed-client check), so it changes no shared code. Siblings (Auth0 uses `permissions`, Google has none) can do the same in their packages (section 11).

Raw claim names: set `options.MapInboundClaims = false` on the Entra bearer options so `oid`, `scp`, `roles`, `azp`, `appid`, `tid`, `ver` keep their names. Without it the JWT handler may rename them (`oid` becomes `http://schemas.microsoft.com/identity/claims/objectidentifier`, `scp` becomes `.../claims/scope`). Core already clears `JwtSecurityTokenHandler.DefaultInboundClaimTypeMap`, but the JwtBearer scheme uses `JsonWebTokenHandler`, so do not rely on it. Test it (section 9).

### 5.7 Other settings

`ValidateLifetime = true`, `ValidateIssuerSigningKey = true`, `ValidateIssuer = true` (custom validator), default 5 min clock skew, `options.Configuration = new OpenIdConnectConfiguration()` placeholder exactly as Cognito does so the handler does not try to load its own metadata.

## 6. Identity mapping and per-organization authorization (#79)

### 6.1 Can `oid` map straight to `OrganizationUser.UserId`?

Technically yes. `oid` is a Guid: "the immutable identifier for the requestor", the same value for one user across applications in a tenant (Microsoft Learn, access token claims reference). The user's `sub` is a pairwise value that differs per application and is not a Guid, so under the default `MicroZen:UserIdClaims = ["sub", NameIdentifier]` every Entra caller is unmappable and gets `PermissionDenied`. This is the case #79 Q9 accepted ("403 for Entra is acceptable").

To make Entra callers resolve, the deployment sets (config only, no code change):

```text
MicroZen__UserIdClaims__0=oid
MicroZen__UserIdClaims__1=sub
```

`["oid","sub"]` (not `["oid"]`) so the same API still resolves Cognito and Supabase tokens, which have no `oid`. The resolver takes the first claim present, so a Cognito token falls through to `sub`.

### 6.2 What that does and does not give you

- Straight mapping works for **membership by Guid**: the caller's `oid` is looked up in `OrganizationUser.UserId`. A first-time Entra user is in no organization: lists are empty and by-id calls on existing rows return `PermissionDenied`; `UpsertOrganization(Id = 0)` creates an organization and the bootstrap `OrganizationUser` row (`TenantAccessService.CreateOrganizationAsync`), as for any new user.
- **There is no link between a person's Entra identity and an `OrganizationUser` that was created from another provider.** The same human who signed in with Cognito has a different Guid there, so Entra sign-in does not inherit that person's organizations. Merging one person's identities across providers would need a link table. The identity link table issue (#154) covers Auth0 and Google, whose subjects are not Guids; Entra does not need it for mapping because `oid` is a Guid. This spec builds no link and does not merge identities across providers; "start with no org" is the accepted #79 Q9 behavior.
- Issuer is not part of the key (#79 risk R4). `oid` is unique per tenant; the same person in two tenants has two different `oid`s. Collisions between random Guids are not a practical concern, and the allowed-tenant list limits who can mint them.
- `email`: the `ICallerIdentityResolver.GetEmail` reads the `email` claim, which Entra access tokens do not carry unless the `email` optional claim is configured on the API registration (`preferred_username` / `upn` are the default). When it is missing the bootstrap row is created with an empty `Email` (`email ?? string.Empty` in `TenantAccessService`). Document in the README; no change to the resolver in this issue (Q7).

### 6.3 App tokens must never map to a user

An app token's `oid` and `sub` are the service principal's Guid, so `["oid","sub"]` would turn a machine into a "user". Two guards:

1. The Entra provider refuses to mix user and machine grants in one host (section 3), so a host that runs the client-credentials scheme accepts only app tokens, and `MicroZen.Api` (wired for user PKCE tokens) accepts only user tokens.
2. User-scheme tokens must carry `scp` (5.6), which an app token never has.

A test pins both (section 9).

### 6.4 Scope vs role names

`MicroZen:RequiredScopes` defaults to `api/read`. An Entra API only issues that value if its registration exposes a scope (user tokens) or app role (app tokens) with exactly that value. The README tells deployers to set `MicroZen:RequiredScopes` to the scope/role they defined (for example `access_as_user` or `MicroZen.Read`). No default change.

## 7. API-key path (#144 / PR #146)

No interaction, by construction:

- The Entra scheme is the default `Bearer` scheme. The `X-API-Key` scheme (`APIKeyIdentity.Scheme`, `APIKeyAuthenticationHandler`) is registered separately in `Program.cs` and only endpoints with `[Authorize(Policy = Constants.APIKeyAuthPolicy)]` use it: `GetClientIdFromApiKey` and `GetAllowedOAuthClientCredentials`.
- The Entra-protected service polls MicroZen with its `MicroZen:APIKey` over `X-API-Key` (`AddMicroZenCore` call credentials). Entra tokens are never sent to those two RPCs and would be rejected there (policy names only the API-key scheme).
- The Entra package never reads the API key and must not log it.
- `GetAllowedOAuthClientCredentials` returns the credentials the polling service will see. After the foundation PR it includes `provider`; the key-to-client ownership check (#146) is unchanged.

## 8. Provider enum

No change is needed for Entra. `Azure = 1` already exists in the proto, in C# (`Provider.Azure`) and in the dashboard, and keeps that number (stored column and wire value). The foundation PR adds `Supabase = 3` and `Auth0 = 4` and reuses `Azure = 1` and `Google = 2`. `GrantType` reserves 4, 5, 6 for itself; that does not apply to `Provider`.

```proto
enum Provider {
  AWS = 0;     // C# Provider.Aws
  Azure = 1;   // C# Provider.Azure  <- used by #71, unchanged
  Google = 2;  // C# Provider.Google <- used by #73
  // Supabase = 3 and Auth0 = 4 are added by the foundation PR
}
```

## 9. Test plan

New tests live in `MicroZen.Api.Test` (the existing project; it already hosts `CognitoJwtIntegrationTests`). Add `<ProjectReference Include="../MicroZen.Auth.Entra/MicroZen.Auth.Entra.csproj" />` to `MicroZen.Api.Test.csproj` (the API project does not reference Entra, so the test project must).

### 9.1 Test harness (provided by the foundation PR)

The Entra PR adds no shared harness code. It uses exactly these members, which the foundation PR adds: `TokenSpec.Claims` (extra or overriding claims; a null value removes a claim), a nullable `TokenSpec.TokenUse`, `TokenSpec.OmitCognitoClaims`, `FakeOidcAuthority.MintRaw(issuer, claims, key?)`, `FakeOidcAuthority.AddEcKey()`, `JwtTestHost.StartAsync(..., config)` and the default member `IAuthProviderUnderTest.Configuration`. The Entra PR adds only its own files: `EntraProviderUnderTest : IAuthProviderUnderTest` (its `Configuration` supplies `MicroZen:Entra:*`) and `EntraJwtIntegrationTests`.

Fake authority layout: `FakeOidcAuthority(issuer)` serves discovery at `issuer + "/.well-known/openid-configuration"`. For v2, `issuer = https://login.microsoftonline.com/{tid}/v2.0` makes that URL equal the real v2 metadata URL. For v1 tokens, a second `FakeOidcAuthority` is created with `issuer = https://login.microsoftonline.com/{tid}` (metadata `.../{tid}/.well-known/openid-configuration`) and tokens are minted with `iss = https://sts.windows.net/{tid}/` through `MintRaw`. Wiring two authorities into one host is done inside `EntraProviderUnderTest` and the test class, not in shared code. If that needs a shared change, it goes back to the foundation PR; do not add a variant here.

### 9.2 `EntraJwtIntegrationTests` (same cases as the Cognito suite, per flow)

Per flow (`AuthorizationCode`, `AuthorizationCodeWithPKCE`, `DeviceAuthorization`, `RefreshToken` as user tokens with `scp`; `ClientCredentials` as app token with `roles`), and per token version v1 and v2 where the case depends on it:

- Valid token from an allowed client -> 200.
- Rotated signing key accepted after JWKS refresh (`authority.JwksRequests` increases); forged signature with the same `kid`; `alg: none`; HS256 with an unknown secret -> 401.
- Expired; not yet valid; wrong issuer (other tenant, `common`, wrong host); missing or malformed header -> 401.
- **Wrong audience (another API's id) -> 401.** Right audience given as GUID and as `api://` URI -> 200 (v1 and v2).
- **Issuer/version mismatch**: v1 issuer with `ver = 2.0`, and the reverse -> 401. `ver` not in `AcceptedTokenVersions` -> 401.
- `tid` different from the issuer's tenant -> 401.
- Startup throws when `Tenants` is empty or has a non-Guid entry (`common`, a domain); a token from a tenant not in `Tenants` -> 401 even if correctly signed.
- Unregistered caller (`azp` / `appid` not allowed for that tenant) -> 401.
- **Removed client**: token OK, then `host.Publish([])` or publish without that client -> 401 (copy of `ClientRemovedAfterIssuance_IsDenied`). Same with only the tenant removed.
- State not loaded yet -> 401; real startup with no state still registers the bearer scheme (copy of `RealStartup_*`).
- Scope: `scp` containing the required scope among others -> 200; missing, empty or insufficient `scp` -> 403 (user), `roles` equivalents -> 200/403 (app); not a prefix match. `MicroZen:RequiredScopes` honoured.
- **ID token** (no `scp`, no `roles`, `aud` = client) -> 401, not exempt from scope.
- User token on the client-credentials host and app token on the user host -> 401. App-shaped token with `sub != oid` -> 401.
- **Raw claim names**: after validation `oid`, `scp`, `roles` are present under their raw names (`MapInboundClaims = false`).
- `NotImplementedException` for empty grant list and for a user + client-credentials mix.
- Missing `MicroZen:Entra:Audiences` -> startup throws `ArgumentException`.
- Credentials with `Provider != Azure` in the state are ignored (their client ids are not allowed callers).

### 9.3 Identity tests

Same shape as `CallerIdentityTokenTests`: with `MicroZen:UserIdClaims = ["oid","sub"]`, a valid user token's `oid` Guid is what `/whoami` returns; with the default claims the same token returns `null` (so 403 under #79, the accepted Q9 behavior); a Cognito-style token (no `oid`) still resolves through `sub`; an app token never reaches the resolver on a user host because it is a 401 first.

### 9.4 Proving the regression tests fail on broken code

After the tests pass, the implementer reverts each protection in turn, confirms the named test fails, and restores it (record the table in the PR):

| Mutation                                                | Test that must fail                       |
| ------------------------------------------------------- | ----------------------------------------- |
| `ValidateAudience = false`                              | wrong audience                            |
| Drop the `ver`/issuer form match                        | issuer/version mismatch                   |
| Drop the `tid` check                                    | `tid` mismatch                            |
| Accept a non-Guid or unlisted tenant                    | tenant validation tests                   |
| Drop the `azp`/`appid` allowed-client check             | unregistered caller, removed client       |
| Cache the allowed set at startup instead of per request | removed client                            |
| Remove the `scp`-required rule for the user scheme      | ID token, app token on user host          |
| Remove the `sub == oid` rule for app tokens             | app-shaped token with `sub != oid`        |
| Remove `kid` refresh                                    | rotated key                               |
| `MapInboundClaims` left default                         | raw claim names                           |
| Remove `scope` synthesis                                | scope tests (all valid tokens become 403) |

Local note: `dotnet build` can fail from a scratch clone on this macOS machine because of the `com.apple.provenance` xattr (Roslyn is denied reading `.editorconfig`). The CI `dotnet` job builds on a clean checkout and is the authoritative gate for build and test.

## 10. CI, packaging, versioning

- Solution: `dotnet sln core/csharp/MicroZen.Core.sln add core/csharp/MicroZen.Auth.Entra/MicroZen.Auth.Entra.csproj` (the tool writes the GUID and config lines; no hand-written or pre-assigned GUID). The four provider PRs merge one at a time; later ones rebase and re-run the same command if the solution file conflicts. This is all CI needs: `.github/workflows/ci.yml` runs `dotnet restore/build/test` on the solution (job `dotnet`) and `nx format:check` + `nx affected -t lint test build` (job `main`). No per-provider CI matrix exists.
- `project.json` with `"targets": {"lint": {}}`, like Cognito.
- Packaging: `GeneratePackageOnBuild`, `snupkg`, README packed, `Version` `0.0.1.0`. Publishing to NuGet is #156.
- `Directory.Packages.props`: no change (section 13).
- `MicroZen.Api.Test.csproj`: one `ProjectReference` to the Entra project (the API project does not reference it).
- Docs: this PR edits only Entra's own bullet and rows in `.kiro/steering/ecosystem.md` and `core/csharp/MicroZen.Core/README.md`, and adds `MicroZen.Auth.Entra/README.md` (config, Entra portal steps, scope/role naming, `MicroZen:UserIdClaims`). It does **not** rewrite shared sentences (for example "Only AWS Cognito has any flow implementation", "three projects"); one docs sweep PR after all four providers land does that.
- No change to `MicroZen.Api/Program.cs` or `MicroZen.Api.csproj` (section 11).

## 11. Shared touchpoints and decided resolutions

Merge order: the foundation PR first, then the four provider PRs one at a time (later ones rebase).

| Touchpoint                                                      | Resolution for #71                                                                                                                                                                                                                                                       |
| --------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Foundation PR** (lands first)                                 | `ToMessage` sets `Provider`; Cognito `CurrentPools` ignores non-Aws credentials; `Provider` enum adds `Supabase = 3`, `Auth0 = 4` (`Azure = 1`, `Google = 2` reused); shared test harness members listed in 9.1. **#71 depends on it and does not duplicate any of it.** |
| Proto: registry `authority` field, entity column, migration     | None. Tenant, audience and instance come from package config for every provider.                                                                                                                                                                                         |
| `Provider` enum                                                 | No change by #71 (`Azure = 1` exists).                                                                                                                                                                                                                                   |
| `MicroZen.Api/Program.cs`, `MicroZen.Api.csproj`                | Not edited. Only #70 (Supabase) adds a `MicroZen:Provider` switch (default `cognito`, extensible) in v1. #71's package is for consumer services. Multi-provider hosting is #158.                                                                                         |
| `MicroZen.Core.sln`                                             | `dotnet sln add` (section 10).                                                                                                                                                                                                                                           |
| `MicroZen.Api.Test.csproj`                                      | One `ProjectReference` line. Plain merge.                                                                                                                                                                                                                                |
| Test harness                                                    | From the foundation PR only (9.1).                                                                                                                                                                                                                                       |
| JWT plumbing (`LazyBearer`, `AllowedClients`, token-kind check) | Entra keeps its own copy (Cognito's are `internal`). Extraction into Core is #157.                                                                                                                                                                                       |
| `ScopeHandler` (`scope` claim, `token_use == "id"` exemption)   | No Core change. Entra synthesizes `scope` and `token_use = access` in its own package (5.6).                                                                                                                                                                             |
| `MicroZen:UserIdClaims` and identity                            | Entra: deployment config `["oid","sub"]` (6.1), no code. Identity link table: #154 (Auth0, Google).                                                                                                                                                                      |
| Docs and steering                                               | Entra edits only its own bullet and rows (section 10). Docs sweep PR after all four land.                                                                                                                                                                                |
| `Directory.Packages.props`                                      | Entra adds none.                                                                                                                                                                                                                                                         |

Dependencies on other work, stated explicitly: #71 depends on the foundation PR. It relies on the #79 behavior (`ICallerIdentityResolver`, `MicroZen:UserIdClaims`, `PermissionDenied` for unmappable callers) as merged in PR #147. It depends on no sibling provider PR.

## 12. Dashboard changes

Tracked as MicroZen.Web [#23](https://github.com/MicroZenHub/MicroZen.Web/issues/23) (dashboard provider and grant lists). Not done here. For Entra the list is: add `MicroZenProvider.Azure` with all five grants to `SUPPORTED_GRANT_TYPES` in `libs/clients/src/lib/models/grant-type.model.ts`, and update `grant-type.model.spec.ts` ("Azure and Google support nothing" becomes Google-only plus an Azure test). `Azure = 1` and `entra.svg` already exist. There is no tenant field to add: the tenant is package config, not registry data.

## 13. Dependencies and licenses

| Package                                                                                                                | Where                                                  | Version in repo                      | License          | New?                                                                                                    |
| ---------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------ | ------------------------------------ | ---------------- | ------------------------------------------------------------------------------------------------------- |
| `MicroZen.Core` (project reference)                                                                                    | `MicroZen.Auth.Entra`                                  | project                              | repo             | no                                                                                                      |
| `Microsoft.AspNetCore.Authentication.JwtBearer`                                                                        | arrives through `MicroZen.Core`                        | 10.0.16 (`Directory.Packages.props`) | MIT              | no                                                                                                      |
| `Microsoft.IdentityModel.Protocols.OpenIdConnect`, `Microsoft.IdentityModel.Tokens`, `System.IdentityModel.Tokens.Jwt` | transitive through JwtBearer                           | (per JwtBearer)                      | MIT              | no                                                                                                      |
| `System.Reactive`                                                                                                      | Cognito references it for `state.State.Take(1).Wait()` | 7.0.0                                | MIT              | no new line in `Directory.Packages.props`; add a `PackageReference` in the Entra csproj, as Cognito has |
| Tests: `xunit`, `Microsoft.AspNetCore.Mvc.Testing`, etc.                                                               | `MicroZen.Api.Test`                                    | existing                             | Apache-2.0 / MIT | no                                                                                                      |

No new NuGet package and therefore no non-permissive license is introduced. Licenses are the publishers' stated licenses as recalled at spec time; the implementer runs `dotnet list package --include-transitive` and checks each license on nuget.org before the PR, and reports any change.

Considered and rejected: `Microsoft.Identity.Web` (MIT). It would give Entra validation for free but brings MSAL and its own authentication scheme, ignores the MicroZen registry (tenants and allowed clients come from MicroZen state at runtime), and cannot be made to read state per request. Not worth the dependency weight. Publishing is #156.

## 14. Risks

| #   | Risk                                                                                                      | Mitigation                                                                                                         |
| --- | --------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------ |
| R1  | The foundation PR is missing: `Provider` never arrives, so Entra sees no credentials.                     | Hard dependency (section 11); the foundation PR tests the real `ToMessage` path.                                   |
| R2  | Accepting a token for another API in the tenant (confused deputy).                                        | Audience validation on, with test and mutation (9.4).                                                              |
| R3  | v1/v2 confusion: validating a v1 token against v2 metadata or issuer.                                     | Separate metadata and issuer per version; `ver` must match the issuer form.                                        |
| R4  | Tenant wildcard (`common`) accepting any tenant.                                                          | Non-Guid tenants are a startup error; no wildcard mode.                                                            |
| R5  | A service principal treated as a user through `oid`.                                                      | No mixed hosts; user scheme requires `scp`; test (9.3).                                                            |
| R6  | Default `RequiredScopes` (`api/read`) does not match the customer's Entra scope names: every call is 403. | README documents `MicroZen:RequiredScopes`; clear 403 log from the policy.                                         |
| R7  | Key rotation outpaces the cache.                                                                          | Refresh on unknown `kid` (rate limited), as in Cognito; test.                                                      |
| R8  | The synchronous key resolver blocks a thread on the first fetch for each tenant/version.                  | Inherited, cached after first call, marked `// shortcut:`; same as Cognito.                                        |
| R9  | `oid`-keyed membership does not carry organizations over from another provider; issuer not in the key.    | Accepted by #79 Q9 and R4.                                                                                         |
| R10 | Entra access tokens lack `email`, so bootstrap rows get an empty email.                                   | Documented; optional claim in the Entra registration; Q7.                                                          |
| R11 | National clouds use different hosts, and the v1 issuer host may differ.                                   | `Instance` covers v2; v1 issuer is fixed to `sts.windows.net`. National clouds are untested and unsupported in v1. |
| R12 | Sibling PRs conflict on the solution file or docs.                                                        | Merge one at a time, `dotnet sln add`, own-rows-only docs (section 10).                                            |

## 15. Decisions (Ben delegated; he reviews the spec PRs)

No open questions remain. Each former question took its recommended default, plus the conductor's reconciliation of 2026-12-24.

| #   | Question                                                          | Decision                                                                                                                                 |
| --- | ----------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------- |
| Q1  | Does `MicroZen.Api` accept Entra tokens in this issue?            | **DECIDED: no.** The package is for consumer services. Multi-provider hosting is #158. `Program.cs` and the Api csproj are not edited.   |
| Q2  | Accept both v1.0 and v2.0 access tokens?                          | **DECIDED: yes**, restrictable with `AcceptedTokenVersions`.                                                                             |
| Q3  | Throw on a mix of user and client-credentials grants?             | **DECIDED: yes**, `NotImplementedException`. Fixing Cognito to match is a separate issue.                                                |
| Q4  | "Accept every tenant" mode?                                       | **DECIDED: no.** List each tenant in `MicroZen:Entra:Tenants`.                                                                           |
| Q5  | Provider numbers and a registry `authority` field?                | **DECIDED:** `Supabase = 3`, `Auth0 = 4` (foundation PR). **No** registry `authority` field: tenant and issuer come from package config. |
| Q6  | Who owns the `Provider`-reaches-package fix?                      | **DECIDED:** the foundation PR, merged first.                                                                                            |
| Q7  | Email fallback from `preferred_username` / `upn` in the resolver? | **DECIDED: no** in #71. Document the `email` optional claim.                                                                             |
| Q8  | Build an identity link table for #71 now?                         | **DECIDED: no.** Keep #79 Q9. Link table is #154 (Auth0, Google); Entra uses `oid`.                                                      |

## 16. Acceptance

- [ ] `MicroZen.Auth.Entra` project exists with the layout in section 3, added to `MicroZen.Core.sln`, builds with `dotnet build core/csharp/MicroZen.Core.sln -c Release` with 0 warnings added.
- [ ] `AddMicroZenEntra` / `UseMicroZenEntra` exist with Cognito's signatures; grant selection and the mixed-grant throw behave as in section 3.
- [ ] Validation behaves as sections 5.1 to 5.7: exact issuer pair per allowed Guid tenant, `ver` match, `tid` match, audience validated, per-request allowed-client check by `azp`/`appid`, RS256 only, key refresh on unknown `kid`.
- [ ] User vs app token classification and `scope` / `token_use` synthesis as in 5.6; ID tokens rejected; claims keep raw names.
- [ ] No Entra secret used or logged; no value hardcoded; `MicroZen:Entra:Audiences` required.
- [ ] With `MicroZen:UserIdClaims = ["oid","sub"]` a validated user token's `oid` reaches `ICallerIdentityResolver`; with defaults it returns null (403 under #79); an app token never reaches it.
- [ ] `EntraJwtIntegrationTests` and identity tests from section 9 pass in CI; every mutation in 9.4 makes its named test fail (table in the PR).
- [ ] The foundation PR is merged first; no shared harness, proto or `ToMessage` change is in the Entra PR.
- [ ] No new NuGet package; `dotnet list package --include-transitive` license check reported in the PR.
- [ ] README for the package plus Entra's own bullet and rows in `MicroZen.Core/README.md` and steering.
- [ ] No edit to `Program.cs`, `MicroZen.Api.csproj` or the shared docs sentences; the solution entry is added with `dotnet sln add`.
- [ ] `npx nx format:check` passes; the PR is a draft assigned to brinehart with `Resolves #71`.
