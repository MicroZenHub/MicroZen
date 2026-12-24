# Spec: #72 - Auth0 provider package `MicroZen.Auth.Auth0`

Issue: MicroZenHub/MicroZen [#72](https://github.com/MicroZenHub/MicroZen/issues/72) (epic #77). Blocked-by #69 (package split, closed and merged).
Related, written in parallel by other planners: #70 Supabase, #71 Entra, #73 Google. This spec is self-contained; every shared file is listed in section 12.
Base checked: `origin/main` @ `0e6f2de` (includes #146 API-key auth, #147 per-organization authorization, #149).
Scope: new project `core/csharp/MicroZen.Auth.Auth0` plus its tests, solution entry, and its own doc lines. .NET only. No change to `MicroZen.Core`. No change to `MicroZen.Api` (no `Program.cs`, no csproj, no proto, no entity).
**Depends on the FOUNDATION PR** (conductor decision 1, section 0). The #72 code PR must not start before the foundation PR merges.

> SPEC ONLY. This document contains no production code changes. Code shapes below are the intended design, not a patch.

---

## 0. Conductor decisions applied (reconciliation, 2026-12-24)

These override anything else in this document.

1. **Foundation PR lands first** (chat-207). It contains: `OAuth2ClientCredentials.ToMessage()` sets `Provider`; Cognito `CurrentPools` ignores non-`Aws` credentials; `Provider` enum gets `Supabase = 3` and `Auth0 = 4` (`Azure = 1` and `Google = 2` are reused); and these shared test-harness members, with exactly these names: `TokenSpec.Claims` (a `null` value removes the claim), nullable `TokenSpec.TokenUse` plus `OmitCognitoClaims`, `FakeOidcAuthority.MintRaw(issuer, claims, key?)`, `FakeOidcAuthority.AddEcKey()`, `JwtTestHost.StartAsync(..., config)`, and the `IAuthProviderUnderTest` default member `Configuration`. The #72 code PR **depends on** the foundation PR and does **not** add the `Provider` line in `ToMessage()`, the enum values, or any harness member. It only uses them.
2. **No registry authority field.** Auth0 domain and audience stay in configuration (`Auth0:Domain`, `Auth0:Audience`).
3. **`Program.cs` and the `MicroZen.Api` csproj are not edited** in v1. Only #70 adds a `MicroZen:Provider` switch. Multi-provider hosting is [#158](https://github.com/MicroZenHub/MicroZen/issues/158).
4. **Solution file:** `dotnet sln add`. Provider PRs merge one at a time.
5. **Docs:** edit only the Auth0 bullets and rows. Do not rewrite shared sentences. A final docs sweep PR follows.
6. **Follow-up issues exist:** [#154](https://github.com/MicroZenHub/MicroZen/issues/154) identity link table (covers Auth0 and Google), [#155](https://github.com/MicroZenHub/MicroZen/issues/155) Okta (Auth0 only here; enum `5` held), [#156](https://github.com/MicroZenHub/MicroZen/issues/156) NuGet publish, [#157](https://github.com/MicroZenHub/MicroZen/issues/157) extract JWT plumbing into Core, [#158](https://github.com/MicroZenHub/MicroZen/issues/158) multi-provider host, MicroZen.Web [#23](https://github.com/MicroZenHub/MicroZen.Web/issues/23) dashboard lists.
7. **Open questions are DECIDED** at the recommended defaults (Ben delegated; he reviews the spec PRs). See section 15.

## 1. Problem

`MicroZen.Core` can plug in any provider through `IMicroZenAuthProvider` (#69), but only `MicroZen.Auth.Cognito` exists. A service that uses Auth0 cannot use MicroZen to decide which OAuth2 clients may call it. #72 adds an Auth0 provider package that does for Auth0 tokens what `CognitoAuthProvider` does for Cognito tokens.

Current provider contract (`MicroZen.Core/IMicroZenAuthProvider.cs`):

```csharp
public interface IMicroZenAuthProvider
{
	string Name { get; }
	void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes);
}
```

Current Cognito entry points (`MicroZen.Auth.Cognito/CognitoAuthProvider.cs`), which Auth0 must mirror:

```csharp
public static void AddMicroZenCognito(this IServiceCollection services, Dictionary<string, AuthorizationPolicy>? policies = null, params OAuth2GrantType[] grantTypes)
	=> services.AddMicroZenAuth(new CognitoAuthProvider(), policies, grantTypes);
public static void UseMicroZenCognito(this IApplicationBuilder app) => app.UseMicroZenAuth();
```

### 1.1 Facts from the code that shape this design

1. **Core owns polling and the scheme name.** `Initialization.AddMicroZenAuth` registers `AddAuthentication(JwtBearerDefaults.AuthenticationScheme)` once, clears `JwtSecurityTokenHandler.DefaultInboundClaimTypeMap`, calls the provider, then registers the scope policy (`ScopeAuthorization.AddMicroZenScopePolicy`). So a host can load exactly one provider package (two would both call `AddJwtBearer` for the scheme `Bearer`, which throws). See 12.2.
2. **The provider only reads allowed clients from `MicroZenOAuth2State`.** `OAuth2State.ClientCredentials` is a list of `OAuth2Credentials` (proto `client.proto`). The state is empty until the first poll (5 s after start, then every `MicroZen:Interval` minutes, default 5). Cognito fails closed while it is empty (`LazyBearer`).
3. **Cognito reads issuer data from the wire; Auth0 cannot.** `OAuth2Credentials` has `user_pool_id` (5) and `region` (6), which Cognito turns into an issuer. Auth0 needs a tenant domain and an API audience. There is no field for them (see 4.2).
4. **The wire does not carry `Provider` today.** Quoted from `MicroZen.Api/Entities/AuthCredentials/OAuth2ClientCredentials.cs`:

```csharp
public OAuth2Credentials ToMessage()
{
	return new OAuth2Credentials()
	{
		Id = Id,
		Name = Client?.Name ?? "Unknown",
		ClientId = OAuth2ClientId,
		ClientSecret = OAuth2ClientSecret,
	};
}
```

`Provider`, `UserPoolId` and `Region` are never set, so every credential arrives with `Provider = AWS (0)` and empty pool fields. The entity has a `Provider` column (migration `AddClientProvider`) but no pool or region column. This is a pre-existing gap that affects every provider, including Cognito. Auth0 needs `Provider` on the wire to pick its own clients (4.3, 12.4).

5. **Scope check.** `ScopeHandler` reads the space-delimited `scope` claim and exempts tokens whose `token_use` claim equals `id`. Auth0 tokens never carry `token_use`, so every Auth0 token must carry the required scopes.

6. **Identity.** `CallerIdentityResolver.GetUserId` reads `sub` (then `ClaimTypes.NameIdentifier`, or `MicroZen:UserIdClaims`), requires a Guid, else returns null, and `RequireUserId` turns null into `PermissionDenied` 403. `OrganizationUser.UserId` is an unencrypted `Guid` with a unique index on live rows.

## 2. What "Auth0 / Okta" covers

Auth0 and Okta are two products from the same company with different token shapes. The issue title says "Auth0 / Okta" and the package name is `MicroZen.Auth.Auth0`.

**Decision for #72: Auth0 only.** The package validates tokens from an Auth0 tenant (including a custom domain on that tenant). It does not validate tokens from an Okta org or Okta custom authorization server.

Why Okta is out (from Okta's published token shape; not re-verified in this spec, so the Okta spec must check it against Okta docs):

| Concern      | Auth0                                                     | Okta (custom authorization server)               |
| ------------ | --------------------------------------------------------- | ------------------------------------------------ |
| Issuer       | `https://{domain}/` (trailing slash)                      | `https://{org}.okta.com/oauth2/{serverId}`       |
| JWKS         | `https://{domain}/.well-known/jwks.json`                  | `{issuer}/v1/keys`                               |
| Client claim | `azp` (default profile) or `client_id` (RFC 9068 profile) | `cid`                                            |
| Scope claim  | `scope` (space separated string)                          | `scp` (array); `ScopeHandler` reads only `scope` |

Okta would need a change in `MicroZen.Core` (`ScopeHandler` reading `scp`) and its own issuer rules. Recommendation: file a new issue and package `MicroZen.Auth.Okta` later. See Q1.

## 3. Grant types the provider can support

The resource server never runs a grant. It validates the access token a grant produced. "Supported" therefore means: Auth0 can issue a JWT access token for that grant, and the package can tell it apart from a token of another grant. This is the same meaning as for Cognito.

Checked against Auth0 docs (application grant types, access token profiles, device flow, refresh tokens, validate access tokens):

| MicroZen `OAuth2GrantType`  | Auth0 support                                                                                                 | Token the API sees                                                                                              | In #72? |
| --------------------------- | ------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------- | ------- |
| `AuthorizationCode`         | Yes (`authorization_code`).                                                                                   | JWT access token if the request names an `audience` (else opaque, see 3.1). `sub` = user id, `azp` = client id. | Yes     |
| `AuthorizationCodeWithPKCE` | Yes (public clients: SPA, native).                                                                            | Same as above.                                                                                                  | Yes     |
| `ClientCredentials`         | Yes, for Machine-to-Machine applications authorized on the API.                                               | JWT, `sub` = `{client_id}@clients`, `azp` = client id, `gty` = `client-credentials` (default profile).          | Yes     |
| `DeviceAuthorization`       | Yes (`urn:ietf:params:oauth:grant-type:device_code`, RFC 8628), native apps.                                  | User access token, like Authorization Code.                                                                     | Yes     |
| `RefreshToken`              | Yes (`refresh_token`). Needs `offline_access` and "Allow Offline Access" on the API. Rotation is recommended. | New user access token, `gty` = `refresh_token`. The refresh token itself is opaque and never reaches the API.   | Yes     |
| Implicit, Hybrid, ROPG      | Auth0 offers them, MicroZen dropped them (proto `reserved 4, 5, 6`).                                          | n/a                                                                                                             | No      |

### 3.1 Honest limits

- **Opaque tokens.** If the client does not send an `audience`, Auth0 issues an opaque access token valid only for `/userinfo`. It is not a JWT. The package cannot validate it and rejects it (401). The client app must request the API audience.
- **ID tokens are not accepted.** An ID token is for the client app (`aud` = client id, no usable scope). Cognito accepts ID tokens at the API; the Auth0 package does not, because Auth0 docs say the API validates access tokens. Audience validation (5.2) rejects an ID token without a special case. This is a deliberate difference from Cognito.
- **One kind of caller per host.** Like Cognito, the provider picks one handler: user tokens (`AuthorizationCode`, `AuthorizationCodeWithPKCE`, `DeviceAuthorization`, `RefreshToken`) or machine tokens (`ClientCredentials`). If both are passed, the user handler wins, as in Cognito's `if / else if` chain. An API that must take both is a follow-up (Q6).
- **Revocation lag.** MicroZen removes a client from the allowed list on the next poll (up to `MicroZen:Interval` minutes). A token already issued is denied from then on, even though Auth0 still considers it valid until `exp` (24 h default for custom APIs).
- **Device and refresh flows are not exercised against a live tenant** in tests. Tests cover the token shapes those flows produce. A manual check on a real tenant is part of the acceptance (section 14).

## 4. Package layout and public API

### 4.1 Layout (mirrors `MicroZen.Auth.Cognito`)

```text
core/csharp/MicroZen.Auth.Auth0/
  MicroZen.Auth.Auth0.csproj
  project.json                  { "name": "MicroZen.Auth.Auth0", "targets": { "lint": {} } }
  README.md
  Auth0AuthProvider.cs          Auth0AuthProvider + Auth0ServiceCollectionExtensions
  Auth0Options.cs               Auth0Options + validator
  Flows/
    AuthorizationCode.cs        public static AddAuthorizationCodeJwtBearer (user tokens)
    ClientCredentials.cs        public static AddClientCredentialsJwtBearer (machine tokens)
    DeviceAuthorization.cs      public static AddDeviceAuthorizationJwtBearer (reuses user handler)
    Auth0Bearer.cs              internal: JwtBearerOptions setup, JWKS key resolver
    AllowedClients.cs           internal: allow-list check
    TokenKind.cs                internal: user vs machine check
```

Namespace `MicroZen.Auth.Auth0` and `MicroZen.Auth.Auth0.Flows`. The project file copies `MicroZen.Auth.Cognito.csproj`: `net10.0`, `Nullable`, `ImplicitUsings`, `GenerateDocumentationFile`, `GeneratePackageOnBuild`, `PackageId` `MicroZen.Auth.Auth0`, `Version` `0.0.1.0`, `PackageReadmeFile`, a `ProjectReference` to `MicroZen.Core`, and `PackageReference Include="System.Reactive"` (version from `Directory.Packages.props`).

### 4.2 Public API

```csharp
public class Auth0AuthProvider : IMicroZenAuthProvider
{
	public string Name => "auth0";
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes);
}

public static class Auth0ServiceCollectionExtensions
{
	public static void AddMicroZenAuth0(this IServiceCollection services, Dictionary<string, AuthorizationPolicy>? policies = null, params OAuth2GrantType[] grantTypes)
		=> services.AddMicroZenAuth(new Auth0AuthProvider(), policies, grantTypes);

	public static void UseMicroZenAuth0(this IApplicationBuilder app) => app.UseMicroZenAuth();
}
```

Handler choice in `AddAuthentication` (same shape as Cognito, incl. the exception text pattern):

```csharp
if (grantTypes.Contains(AuthorizationCode) || grantTypes.Contains(AuthorizationCodeWithPKCE) || grantTypes.Contains(RefreshToken))
	builder.AddAuthorizationCodeJwtBearer(services);
else if (grantTypes.Contains(ClientCredentials))
	builder.AddClientCredentialsJwtBearer(services);
else if (grantTypes.Contains(DeviceAuthorization))
	builder.AddDeviceAuthorizationJwtBearer(services);   // reuses the user handler
else
	throw new NotImplementedException("The OAuth2 Grant Types '...' are not supported by the MicroZen Auth0 provider.");
```

An empty `grantTypes` array throws, as in Cognito.

### 4.3 Which clients count as allowed

The allowed set is the `ClientId` of every credential in `MicroZenOAuth2State` whose `Provider == Provider.Auth0`. The provider ignores `ClientSecret`, `UserPoolId` and `Region`. It never accepts a symmetric (HS256) token signed with a client secret, unlike Cognito's client-credentials path, which adds secret-derived keys. Auth0 signs API tokens with RS256 by default and publishes the public key.

The foundation PR (section 0) makes `OAuth2ClientCredentials.ToMessage()` send `Provider` and makes Cognito ignore non-`Aws` credentials. #72 relies on that and does not edit `ToMessage()`. If the foundation were missing, every credential would look like `AWS`, the Auth0 allowed set would be empty, and every token would be denied (fails closed, never open).

## 5. Configuration and validation

### 5.1 Options

Bound from the configuration section `Auth0` (the same section name Auth0's own ASP.NET quickstart uses):

```csharp
public sealed class Auth0Options
{
	public const string SectionName = "Auth0";
	/// <summary>Tenant or custom domain, e.g. "acme.us.auth0.com". No scheme, no path.</summary>
	public required string Domain { get; set; }
	/// <summary>The API Identifier of the Auth0 API this service represents. Accepted value of the token `aud`.</summary>
	public required string Audience { get; set; }
}
```

```json
{
  "Auth0": { "Domain": "acme.us.auth0.com", "Audience": "https://api.acme.example" },
  "MicroZen": { "AuthorityUrl": "...", "APIKey": "...", "RequiredScopes": "read:clients" }
}
```

Environment: `Auth0__Domain`, `Auth0__Audience`. The implementer must read the final key names from the merged code before writing the README (do not copy from this spec).

Rules, enforced with `AddOptions<Auth0Options>().BindConfiguration("Auth0")` and `ValidateOnStart()`:

- `Domain` is a bare host name. A value with a scheme (`https://`), a path, a port, whitespace, or an empty value fails startup. Input is lower-cased. A single trailing `/` is tolerated and removed. `http` is never accepted.
- `Audience` is non-empty.
- Missing section: startup fails with a message naming `Auth0:Domain` and `Auth0:Audience`. There is no default tenant.

Derived values (computed once, covered by unit tests):

| Value            | Formula                                                   | Example                                                      |
| ---------------- | --------------------------------------------------------- | ------------------------------------------------------------ |
| Issuer           | `https://{Domain}/` (**trailing slash is part of `iss`**) | `https://acme.us.auth0.com/`                                 |
| Metadata address | `https://{Domain}/.well-known/openid-configuration`       | `https://acme.us.auth0.com/.well-known/openid-configuration` |

### 5.2 Secrets

Validating an RS256 JWT needs no secret. The provider reads no client secret. Secrets that exist in a deployment stay where they are: `MicroZen:APIKey` (config or environment, used by Core for `X-API-Key`), and the Auth0 client secrets stored in MicroZen (encrypted at rest by `[EncryptColumn]`). Nothing is hardcoded and nothing is logged: the package never logs a token, a claim value or a key.

### 5.3 Token validation (what `Auth0Bearer.Configure` sets)

```csharp
options.TokenValidationParameters = new TokenValidationParameters
{
	ValidateIssuer = true,           ValidIssuer = issuer,            // "https://{Domain}/"
	ValidateAudience = true,         ValidAudience = audience,        // aud may be an array; any match passes
	ValidateLifetime = true,         RequireExpirationTime = true,
	RequireSignedTokens = true,
	ValidateIssuerSigningKey = true,
	ValidAlgorithms = [SecurityAlgorithms.RsaSha256],               // RS256 only: blocks alg=none and HS256 key confusion
	IssuerSigningKeyResolver = (_, _, kid, _) => DiscoveredKeys(kid),
};
options.Configuration = new OpenIdConnectConfiguration();            // same trick as Cognito: keys come from the resolver
```

- **Issuer.** Exact string match including the trailing slash. A tenant `iss` without the slash, or from another tenant, is denied. (Auth0 puts in `iss` the domain the client called, so a custom-domain tenant must set `Auth0:Domain` to the domain its clients use. Q4.)
- **Audience.** `aud` is the API Identifier, as a string or as `[api, "https://{domain}/userinfo"]`. Any value equal to `Auth0:Audience` passes. This rejects ID tokens (`aud` = client id) and tokens for other APIs without a special case.
- **JWKS and key rotation.** Same pattern as Cognito's `DiscoveredKeys`: one `ConfigurationManager<OpenIdConnectConfiguration>` for the metadata address, built with `options.Backchannel` or `BackchannelHttpHandler` so tests can substitute the HTTP handler, `RequireHttps = options.RequireHttpsMetadata`, and `RefreshInterval` / `AutomaticRefreshInterval` taken from the options. On a `kid` that is not cached it calls `RequestRefresh()` and reads the keys again inside the same request, so the first request after a rotation succeeds. If the JWKS host is down and nothing is cached, the token is denied (401). Cached keys keep working. The sync-over-async read is the same documented shortcut as Cognito (`// shortcut:` comment, one blocked thread on first fetch).
- **Lifetime.** Library default clock skew (5 min), same as Cognito.
- **Header `typ`.** Not checked. Auth0's default profile uses `JWT`; the RFC 9068 profile uses `at+jwt`. Both are accepted.

### 5.4 Scope handling

The package adds no scope code. Core's default policy (`MicroZen:RequiredScopes`, default `api/read`) reads the `scope` claim. Auth0 puts granted scopes (called permissions in the Auth0 dashboard) in `scope` as a space-separated string for user and machine tokens. The README must say two things:

1. Set `MicroZen:RequiredScopes` to a permission that exists on the Auth0 API (for example `read:clients`). The default `api/read` is a Cognito resource-server name and may not exist in Auth0.
2. The client app must request that scope. A user token without it is denied (403).

The optional `permissions` claim (RBAC "Add permissions in the access token") is **not** read. `scope` already carries what the app requested and the user or client was granted. Reading both would give two sources of truth.

**ID-token exemption guard.** `ScopeHandler` skips the scope check when `token_use` is `id`. Auth0 does not issue that claim, but a tenant Action can add custom claims. `TokenKind` therefore denies any token that carries a `token_use` claim at all. This keeps the exemption unreachable for Auth0.

### 5.5 Client allow-list and removed-client denial (`AllowedClients`)

Run in `OnTokenValidated`, after signature, issuer, audience and lifetime pass:

```csharp
var allowed = state credentials where Provider == Auth0 -> ClientId   // read per request, like LazyBearer.CurrentPools
var claims  = principal.FindAll("azp").Concat(principal.FindAll("client_id"));
ok = claims.Any() && claims.All(c => allowed.Contains(c.Value));      // fail closed: no client claim, or any unknown one, denies
```

- The client id is read from `azp` (default profile) or `client_id` (RFC 9068 profile). If both are present they must both be allowed (so they cannot disagree).
- `aud` is not part of this check (it holds the API, not the client; this differs from Cognito's ID tokens).
- State is read on every request (`state.State.Take(1).Wait()`, as in `LazyBearer.CurrentPools`). Empty or null state means no client is allowed, so every token is denied until the first poll succeeds.
- **Removed client:** when the client is deleted or disallowed in MicroZen, the next successful poll publishes a list without it, and its tokens are denied from then on (401). Same behavior and same window as Cognito (`ClientRemovedAfterIssuance_IsDenied`).

### 5.6 User vs machine tokens (`TokenKind`)

Fails closed. Run after `AllowedClients`, only if it succeeded.

```csharp
sub      = FindFirst("sub") ?? FindFirst(ClaimTypes.NameIdentifier)   // handler may map sub
clientId = FindFirst("azp") ?? FindFirst("client_id")
gty      = FindFirst("gty")
isMachine = gty == "client-credentials" || sub == clientId || sub == clientId + "@clients"
if (HasClaim("token_use"))                    -> deny
machineApi ? isMachine : (!isMachine && !string.IsNullOrEmpty(sub))
```

A user token on a machine-token API is denied, and the reverse. A token with a missing or empty `sub` is denied. (`gty` is absent in the RFC 9068 profile, so the `sub` rules carry that profile.)

## 6. Identity mapping for per-organization rules (#79)

### 6.1 What happens today

Auth0 `sub` is `{connection}|{id}`: `auth0|6553da60a54af58e29493993`, `google-oauth2|1234`, `samlp|...`. For a machine token it is `{client_id}@clients`. None is a Guid. `CallerIdentityResolver` returns null, and every user-facing RPC on a host that uses Auth0 tokens returns `PermissionDenied` 403 ("Caller identity is not recognized."). The #79 spec Q9 decided this is accepted for Entra, Auth0 and Google until a link exists. #72 changes nothing here.

This only matters on a host that runs the MicroZen API itself with Auth0 as its provider. A customer service that uses `MicroZen.Auth.Auth0` only validates tokens and never calls the organization services, so it is not affected. `MicroZen.Api` today is wired to Cognito (`Program.cs`: `AddMicroZenCognito`), and #72 does not change that (12.2).

### 6.2 The link that is needed (follow-up, not in #72)

Per the #79 spec section 2.3, a table maps an external identity to an existing `OrganizationUser`:

```text
OrganizationUserIdentities
  Id                  int PK
  OrganizationUserId  int FK -> OrganizationUsers.Id
  Provider            int   (the Provider enum; Auth0 = 4)
  Issuer              varchar(300)   "https://acme.us.auth0.com/"
  Subject             varchar(300)   "auth0|6553da60a54af58e29493993"
  CreatedOn ... (BaseEntity)
  unique index (Issuer, Subject) where DeletedOn is null
```

Rules the follow-up must keep:

- `Subject` and `Issuer` are **not** `[EncryptColumn]`. Encryption uses a random IV per write, so an encrypted column cannot be matched with `WHERE Subject = @x`. (Only `string` properties are encrypted by `UseEncryption`; `Guid UserId` is plain for the same reason.)
- The lookup keys on `(Issuer, Subject)`, never `Subject` alone, so two tenants cannot share a membership.
- The resolver then needs an async database lookup. `ICallerIdentityResolver.GetUserId` is synchronous and claims-only today, so the follow-up changes that interface. It is shared with Google's link and is one issue for both (12.7).
- A link row must be created by an authenticated action of the user (accepting an invite or first sign-in bootstrap), never from a claim the user can edit.

### 6.3 Zero-code option using today's code

`MicroZen:UserIdClaims` already lets an operator name the claim that holds the user Guid. For an Auth0 tenant:

1. An Auth0 Action stores a Guid in the user's `app_metadata` (not `user_metadata`, which the user can edit) and copies it into the access token as a namespaced claim, for example `https://microzen.io/user_id`.
2. Set `MicroZen:UserIdClaims` to `["https://microzen.io/user_id"]` on the MicroZen API host.

The resolver reads the first listed claim that is present. If the claim is absent it returns null and the caller gets 403 (fail closed, because `sub` is not in the list). This needs no migration and no code in #72. It is documented in the README as an option and covered by one test (9.4). Whether to ship the README text is Q3.

## 7. Interaction with the API-key path (#144 / #146)

- Core polls MicroZen with `X-API-Key` (`AddCallCredentials` in `AddMicroZenCore`). The Auth0 package does not touch this. The key authenticates the service to MicroZen. The Auth0 token authenticates a caller to the service.
- The two schemes are separate. The `APIKey` policy is built with `AddAuthenticationSchemes([APIKeyIdentity.Scheme])`, so an Auth0 Bearer token never satisfies it. The default policy uses the default `Bearer` scheme, so an API-key principal (which has no `scope` and no `sub`) never satisfies that.
- `GetClientIdFromApiKey` and `GetAllowedOAuthClientCredentials` return only the key's own client (#146). The Auth0 package only needs the list of allowed client ids from the second RPC, and ignores secrets (4.3).
- No change to `APIKeyIdentity`, `APIKeyHandler`, `IAPIKeyClientResolver`.

## 8. Provider enum additions

Current proto (`MicroZen.Api/Protos/client.proto`, also compiled into `MicroZen.Core` as a linked file):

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

Allocation (decided; added by the foundation PR, not by #72):

| Proto name | Number | C# name (generated) | Provider       | Status             |
| ---------- | ------ | ------------------- | -------------- | ------------------ |
| `AWS`      | 0      | `Provider.Aws`      | Cognito        | exists             |
| `Azure`    | 1      | `Provider.Azure`    | Entra (#71)    | exists; reused     |
| `Google`   | 2      | `Provider.Google`   | Google (#73)   | exists; reused     |
| `Supabase` | 3      | `Provider.Supabase` | Supabase (#70) | new, foundation PR |
| `Auth0`    | 4      | `Provider.Auth0`    | Auth0 (#72)    | new, foundation PR |

```proto
  // Auth0
  Auth0 = 4;
```

- Numbers 4, 5, 6 are reserved in `GrantType`, not in `Provider`. There is no reserved number in `Provider`. This spec skips no number inside `Provider`; 3 is held for Supabase.
- `Okta` is not added. Number `5` is held for it ([#155](https://github.com/MicroZenHub/MicroZen/issues/155)).
- Enum value names share one namespace with the other enums in `MicroZen.Grpc.V1`. `Auth0` and `Supabase` collide with no existing name.
- Stored values are `int` (`OAuth2ClientConfigs.Provider`), so adding values needs **no migration**. Existing rows stay `0`.
- Because `MicroZen.Core` compiles the same file, both assemblies regenerate. No runtime code switches on the enum, so no other C# change is needed.

## 9. Tests

All tests live in `core/csharp/MicroZen.Api.Test` (the repo's single test project) under `Integration/` and `Definitions/`. They use the existing xUnit conventions and `static Xunit.Assert`.

### 9.1 Harness (from the foundation PR) and what #72 adds

The foundation PR (section 0) provides these shared members. #72 uses them by these exact names and adds none of them:

- `TokenSpec.Claims`: extra or overriding claims; a `null` value removes the claim.
- `TokenSpec.TokenUse` is nullable, and `TokenSpec.OmitCognitoClaims` drops the Cognito-only claims (`token_use`, `client_id`).
- `FakeOidcAuthority.MintRaw(issuer, claims, key?)`: signs exactly the claims given.
- `FakeOidcAuthority.AddEcKey()`: adds an EC key (used for the wrong-algorithm test).
- `JwtTestHost.StartAsync(..., config)`: extra in-memory configuration.
- `IAuthProviderUnderTest.Configuration`: a default interface member (empty by default) that supplies that config.

What #72 adds in the test project:

1. `MicroZen.Api.Test.csproj`: one line, `<ProjectReference Include="../MicroZen.Auth.Auth0/MicroZen.Auth.Auth0.csproj" />`. `MicroZen.Api` does not reference the Auth0 project, so the test project must.
2. `Integration/Harness/Auth0ProviderUnderTest.cs`: implements `IAuthProviderUnderTest`. `Name` is `"auth0"`. `Configuration` returns `Auth0:Domain` and `Auth0:Audience`. `IssuerFor` returns `https://{Domain}/`. `AddAuthentication` calls `new Auth0AuthProvider().AddAuthentication(...)`. A `Client(clientId)` helper returns `Credentials { ClientId = ..., Provider = Provider.Auth0 }`.
3. Token minting uses `MintRaw` (or `TokenSpec.Claims` with `OmitCognitoClaims`) so no Cognito claim leaks into an Auth0 token.
4. `FakeOidcAuthority` is constructed with the issuer **without** the trailing slash (`https://acme.us.auth0.com`) so its discovery and JWKS URLs match the real ones. Tokens carry `iss = https://acme.us.auth0.com/`.

Token shapes minted:

| Shape                 | Claims                                                                                       |
| --------------------- | -------------------------------------------------------------------------------------------- |
| User, default profile | `iss`, `sub = auth0\|abc123`, `aud = [api, userinfo]`, `azp = client`, `scope`, `exp`, `iat` |
| Machine, default      | `sub = client@clients`, `aud = api`, `azp = client`, `gty = client-credentials`, `scope`     |
| User, RFC 9068        | `client_id = client` instead of `azp`, `jti`, header `typ = at+jwt`                          |
| Refresh-derived       | user shape plus `gty = refresh_token`                                                        |
| ID token              | `aud = client`, `sub`, no `scope`                                                            |

### 9.2 `Auth0JwtIntegrationTests` (real `TestServer`, real provider, fake JWKS host)

Parameterized per flow like `CognitoJwtIntegrationTests`: `AuthorizationCode`, `AuthorizationCodeWithPKCE`, `DeviceAuthorization`, `RefreshToken` use the user shape (refresh adds `gty`), `ClientCredentials` uses the machine shape. Each test changes one field.

| Test                                                                                                  | Proves                                                 |
| ----------------------------------------------------------------------------------------------------- | ------------------------------------------------------ |
| `ValidToken_FromAllowedClient_IsAccepted` (per flow)                                                  | happy path 200                                         |
| `Token_SignedByRotatedKey_IsAcceptedAfterJwksRefresh`                                                 | unknown `kid` triggers a refresh inside the request    |
| `ExpiredToken_IsDenied`, `NotYetValidToken_IsDenied`                                                  | lifetime                                               |
| `BadSignature_IsDenied`                                                                               | forged key with the real `kid`                         |
| `WrongIssuer_IsDenied`                                                                                | other tenant                                           |
| `IssuerWithoutTrailingSlash_IsDenied`                                                                 | exact `iss` match                                      |
| `WrongAudience_IsDenied`                                                                              | other API                                              |
| `IdToken_IsDenied`                                                                                    | `aud` = client id is not the API audience              |
| `AudienceArrayContainingApi_IsAccepted`                                                               | `[api, userinfo]`                                      |
| `AlgNone_IsDenied`                                                                                    | unsigned token                                         |
| `Hs256SignedWithClientSecret_IsDenied`                                                                | RS256 only (`ValidAlgorithms`); no secret-derived keys |
| `ValidToken_FromUnregisteredClient_IsDenied`                                                          | allow-list                                             |
| `ValidToken_FromClientOfAnotherProvider_IsDenied`                                                     | state holds the same client id with `Provider.Aws`     |
| `ClientRemovedAfterIssuance_IsDenied`                                                                 | `Publish` a list without the client; was 200, now 401  |
| `TokenWithDisagreeingAzpAndClientId_IsDenied`                                                         | both claims must be allowed                            |
| `Rfc9068Profile_IsAccepted`                                                                           | `client_id`, `at+jwt`                                  |
| `MissingAuthorizationHeader_IsDenied`, `MalformedAuthorizationHeader_IsDenied`                        | 401                                                    |
| `TokenWithMissingScope_IsDenied`, `...InsufficientScope...`, `...RequiredScopeAmongOthers_IsAccepted` | 403 / 200 using `MicroZen:RequiredScopes`              |
| `TokenCarryingTokenUseId_IsDenied`                                                                    | the `ScopeHandler` exemption is unreachable            |
| `UserTokenOnMachineApi_IsDenied`, `MachineTokenOnUserApi_IsDenied`                                    | `TokenKind`                                            |
| `MachineToken_SubEqualsClientIdAtClients_IsAccepted`                                                  | M2M shape                                              |
| `RealStartup_BeforeStateLoads_FailsClosed` (per flow)                                                 | empty state denies everything                          |
| `RealStartup_WithNoStateYet_StillRegistersBearerScheme`                                               | scheme exists at startup                               |
| `JwksHostDown_NothingCached_IsDenied`                                                                 | fail closed on fetch failure                           |

### 9.3 Unit tests (`Definitions/Auth0ProviderBoundaryTests`)

- `Auth0Provider_NameIsAuth0`.
- `Auth0Provider_UnsupportedGrantType_Throws` (`new OAuth2GrantType("implicit")`) and `...EmptyGrantTypes_Throws` (`NotImplementedException`).
- `AddMicroZenAuth0_RegistersCoreStateAndJwtBearer` (mirrors the Cognito test).
- `Core_DoesNotReferenceAnyProviderPackage` already exists and must stay green: the new project references Core, never the reverse.
- `Auth0Options`: domain accepted (`acme.us.auth0.com`, upper-case lowered, trailing `/` removed); rejected (`https://acme...`, `acme.us.auth0.com/path`, empty, whitespace, `http://`); empty `Audience` rejected; missing section fails `ValidateOnStart`; derived issuer is `https://acme.us.auth0.com/` and metadata address is `https://acme.us.auth0.com/.well-known/openid-configuration` (literal strings in the test, not shared constants).

### 9.4 Identity tests (`Auth0IdentityTests`, using `JwtTestHost.WhoAmIAsync`)

- Valid Auth0 user token (`sub = auth0|abc123`): `WhoAmI` returns `"null"` (resolver returns null, so RPCs would be 403).
- Machine token (`sub = client@clients`): `"null"`.
- Host configured with `MicroZen:UserIdClaims = ["https://microzen.io/user_id"]` and a token carrying a Guid in that claim: returns that Guid. Without the claim: `"null"`.

### 9.5 Regression tests must be shown to fail on broken code

The implementer proves each rule by breaking it, running the named tests, seeing them fail, and restoring. The PR body lists each result. (Per repo practice, from #144 and #79: a test that also passes on the old code proves nothing.)

| Break this                              | These tests must fail                                                                                                 |
| --------------------------------------- | --------------------------------------------------------------------------------------------------------------------- |
| `ValidateAudience = false`              | `WrongAudience_IsDenied`, `IdToken_IsDenied`                                                                          |
| remove `ValidAlgorithms`                | `Hs256SignedWithClientSecret_IsDenied` (add the secret as a signing key in the test host to make the break reachable) |
| issuer built without the trailing slash | `ValidToken_..._IsAccepted` and `IssuerWithoutTrailingSlash_IsDenied` flip                                            |
| skip `AllowedClients`                   | `ValidToken_FromUnregisteredClient_IsDenied`, `ClientRemovedAfterIssuance_IsDenied`                                   |
| do not filter by `Provider`             | `ValidToken_FromClientOfAnotherProvider_IsDenied`                                                                     |
| skip `TokenKind`                        | `UserTokenOnMachineApi_IsDenied`, `MachineTokenOnUserApi_IsDenied`                                                    |
| drop the `token_use` denial             | `TokenCarryingTokenUseId_IsDenied`                                                                                    |
| no `RequestRefresh()` on unknown `kid`  | `Token_SignedByRotatedKey_IsAcceptedAfterJwksRefresh`                                                                 |
| allow when state is empty               | `RealStartup_BeforeStateLoads_FailsClosed`                                                                            |

### 9.6 Gate

`npx nx reset`, then `npx nx format:check`, `npx nx affected -t lint test build`, `dotnet test core/csharp/MicroZen.Core.sln --configuration Release`. `dotnet format --verify-no-changes` (the Nx `lint` target) must pass for the new project, so `project.json` opts in. CI is the authoritative gate.

## 10. CI, packaging and versioning

- **CI.** `.github/workflows/ci.yml` has no per-project matrix. Adding the project to `MicroZen.Core.sln` is enough: the `dotnet` job restores, builds and tests the solution, and the `main` job runs `nx format:check` and `nx affected -t lint test build` (the `@nx/dotnet` plugin infers the project from the `.csproj`). No workflow change.
- **Solution.** `dotnet sln core/csharp/MicroZen.Core.sln add core/csharp/MicroZen.Auth.Auth0/MicroZen.Auth.Auth0.csproj`. Never hand-edit the GUID lines (12.5).
- **Packages.** `GeneratePackageOnBuild` is on, like Cognito, so the `.nupkg` and `.snupkg` are produced by the build. There is no publish workflow in the repo today, so publishing to NuGet is out of scope (Q5).
- **Version.** `0.0.1.0`, the same as `MicroZen.Core` and `MicroZen.Auth.Cognito`. The `ProjectReference` to Core becomes a NuGet dependency on `MicroZen.Core` at pack time.
- **Dependabot.** The NuGet entry for `/core/csharp` already covers the new project.
- **Docs.** Package `README.md` (install, `Auth0:*` config, required scopes, which grants, how to request the audience, the 403 note), the `.kiro/steering/ecosystem.md` lines in 12.6, and `structure.md` / `docs/architecture.md` mentions.

## 11. Dependencies and licenses

| Package                                                                             | Where                     | New?                                  | License           |
| ----------------------------------------------------------------------------------- | ------------------------- | ------------------------------------- | ----------------- |
| `System.Reactive`                                                                   | Auth0 csproj              | Already in `Directory.Packages.props` | MIT               |
| `MicroZen.Core` (project reference)                                                 | Auth0 csproj              | Existing project                      | Apache-2.0 (repo) |
| `Microsoft.AspNetCore.Authentication.JwtBearer`                                     | via Core, transitive      | Already central                       | MIT               |
| `Microsoft.IdentityModel.Protocols.OpenIdConnect`, `Microsoft.IdentityModel.Tokens` | via JwtBearer, transitive | Already restored (Cognito uses them)  | MIT               |

**No new third-party package, and no change to `Directory.Packages.props`.** Licenses were read from the NuGet registry: `Microsoft.AspNetCore.Authentication.JwtBearer`, `System.Reactive` and `Microsoft.IdentityModel.Protocols.OpenIdConnect` are MIT.

Deliberately **not** added: `Auth0.AspNetCore.Authentication` (MIT) and `Auth0.AuthenticationApi` / `Auth0.ManagementApi` (MIT). They are for sign-in and tenant management, which a resource-server validator does not need. Adding one would add a vendor dependency and a second token-validation path. No non-permissive license is introduced. If a later change adds an Auth0 SDK, its license must be re-checked at that version.

## 12. Shared touchpoints (for the conductor)

Resolved by the decisions in section 0. "Foundation" is the foundation PR that lands first.

| #     | File or concept                                                                                            | Who edits it                                                                                            | Resolution                                                                                                                                       |
| ----- | ---------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------ |
| 12.1  | `MicroZen.Api/Protos/client.proto`, `enum Provider`                                                        | Foundation (`Supabase = 3`, `Auth0 = 4`). **#72 does not edit it.**                                     | Numbers in section 8. `Azure` and `Google` reused. `5` held for Okta (#155).                                                                     |
| 12.2  | `MicroZen.Api/Program.cs`, `MicroZen.Api.csproj`, the single `Bearer` scheme                               | **#72: no edit.** #70 adds a `MicroZen:Provider` switch.                                                | One provider package per host in v1. Multi-provider hosting is #158.                                                                             |
| 12.3  | `MicroZen.Core` (`Initialization`, `ScopeAuthorization`, `IMicroZenAuthProvider`)                          | **#72: no edit.**                                                                                       | v1 copies Cognito's JWKS key resolver inside the Auth0 package (`// shortcut:`). #157 extracts it into Core for all providers.                   |
| 12.4  | `OAuth2ClientCredentials.ToMessage()` sends `Provider`; Cognito `CurrentPools` ignores non-`Aws`           | Foundation. **#72 does not edit it.**                                                                   | #72 depends on it (4.3).                                                                                                                         |
| 12.5  | `core/csharp/MicroZen.Core.sln`                                                                            | #72 runs `dotnet sln add` for its project.                                                              | Provider PRs merge one at a time. Each later PR rebases and re-runs `dotnet sln add`. Never hand-merge GUID lines.                               |
| 12.6  | `.kiro/steering/ecosystem.md` (sections 3 and 4), `structure.md`, `docs/architecture.md`, root `README.md` | #72 edits **only** the Auth0 bullets and rows.                                                          | Shared sentences ("Only AWS Cognito has any flow implementation", "three projects") are **not** rewritten by #72. A final docs sweep PR follows. |
| 12.7  | Identity link table and async `ICallerIdentityResolver`                                                    | **#72: documents only** (6.2).                                                                          | [#154](https://github.com/MicroZenHub/MicroZen/issues/154), covering Auth0 and Google.                                                           |
| 12.8  | Test harness members (section 9.1) and `Configuration` default member                                      | Foundation. #72 adds one `ProjectReference` in `MicroZen.Api.Test.csproj` and `Auth0ProviderUnderTest`. | Use the foundation names exactly. Do not add variants.                                                                                           |
| 12.9  | `Directory.Packages.props`                                                                                 | **#72: no edit** (no new package).                                                                      | None.                                                                                                                                            |
| 12.10 | CI (`.github/workflows/ci.yml`), `dependabot.yml`                                                          | **#72: no edit.**                                                                                       | None.                                                                                                                                            |
| 12.11 | `MicroZen.Web` dashboard provider and grant lists                                                          | Not in this repo.                                                                                       | MicroZen.Web [#23](https://github.com/MicroZenHub/MicroZen.Web/issues/23).                                                                       |
| 12.12 | `OAuth2GrantType.cs` doc comments ("implemented via AWS Cognito")                                          | **#72: no edit.**                                                                                       | Doc drift. Fixed in the docs sweep or with #157.                                                                                                 |

## 13. Follow-ups outside #72

**`MicroZen.Web` (MicroZenHub/MicroZen.Web), listed, not done here.** Read from current code:

- `libs/shared/src/lib/models/microzen-provider.model.ts` and `libs/clients/src/lib/models/microzen-provider.model.ts` both define `enum MicroZenProvider { AWS = 0, Azure = 1, Google = 2 }`. Add `Auth0 = 4` (and `Supabase = 3` from #70). Keep the numbers equal to the proto.
- `libs/clients/src/lib/models/grant-type.model.ts`, `SUPPORTED_GRANT_TYPES`: add `[MicroZenProvider.Auth0]: [AuthorizationCode, AuthorizationCodeWithPkce, ClientCredentials, DeviceAuthorization, RefreshToken]`. Update `grant-type.model.spec.ts`. The comment "Cognito (AWS) is the only provider with any implementation today" becomes stale.
- Provider picker and icon: `client-edit.component.ts` and the provider list (an Auth0 icon asset; `assets/providers` in this repo has only `aws.png` and `cognito.png`).
- `libs/shared/src/lib/models/oauth2-credentials.model.ts`: Auth0 credentials use a client id, an optional secret (public clients have none) and allowed scopes. They do not use `userPoolId` or `region`. The form should not ask for them for Auth0.
- UX text: say that `Auth0:Domain` and `Auth0:Audience` are set on the protected service, not in the dashboard (decided: config, Q2).

**Other follow-ups (issues exist):** identity link table [#154](https://github.com/MicroZenHub/MicroZen/issues/154); Okta [#155](https://github.com/MicroZenHub/MicroZen/issues/155); NuGet publish [#156](https://github.com/MicroZenHub/MicroZen/issues/156); extract JWT plumbing into Core [#157](https://github.com/MicroZenHub/MicroZen/issues/157); multi-provider host [#158](https://github.com/MicroZenHub/MicroZen/issues/158); dashboard lists MicroZen.Web [#23](https://github.com/MicroZenHub/MicroZen.Web/issues/23). A service that accepts both user and machine Auth0 tokens has no issue yet (Q6); file it with the Core work if wanted.

## 14. Risks

| #   | Risk                                                                                                                                          | Mitigation                                                                                                                 |
| --- | --------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------- |
| R1  | `Provider` is not on the wire today, so Auth0 clients would be invisible.                                                                     | Fail closed (empty allowed set). Fixed by the foundation PR (12.4), which #72 depends on.                                  |
| R2  | Trailing slash on `iss` is easy to get wrong.                                                                                                 | Derived once in `Auth0Options`, covered by literal-string unit tests and `IssuerWithoutTrailingSlash_IsDenied`.            |
| R3  | Custom domain: `iss` is the domain the client called.                                                                                         | One domain per host (Q4). The README tells operators to request tokens from the domain configured.                         |
| R4  | Opaque access tokens (no `audience` sent) are rejected with a generic 401.                                                                    | README troubleshooting entry. Not fixable on the API side.                                                                 |
| R5  | `ScopeHandler` skips the check when `token_use = id`.                                                                                         | `TokenKind` denies any token with a `token_use` claim, with a test.                                                        |
| R6  | Algorithm confusion (HS256 signed with a public value or a stored client secret).                                                             | `ValidAlgorithms = [RS256]`; no secret-derived keys; a test with the client secret as signing key.                         |
| R7  | MicroZen sends `ClientSecret` to every polling service even though Auth0 does not use it.                                                     | The provider ignores it. Existing behavior for all providers; not changed here. Noted for a later data-minimization issue. |
| R8  | Revocation lag up to `MicroZen:Interval` minutes after removal.                                                                               | Same as Cognito. Document. Lower the interval for sensitive APIs.                                                          |
| R9  | Sync-over-async JWKS read blocks one thread on first fetch and on rotation.                                                                   | Same documented shortcut as Cognito, cached afterwards. Core extraction (12.3) is the place to fix it for all providers.   |
| R10 | Auth0 `org_id` could be mistaken for a MicroZen organization.                                                                                 | Non-goal. The package does not read `org_id`. Say so in the README.                                                        |
| R11 | Device and refresh flows are only tested with simulated token shapes.                                                                         | Manual check against a real tenant is part of acceptance.                                                                  |
| R12 | Merge conflicts with #70, #71, #73 on enum, sln, steering.                                                                                    | Section 0 and section 12: foundation PR first, provider PRs merge one at a time.                                           |
| R13 | Pre-existing gap: the wire never carries `UserPoolId` or `Region`, so the Cognito path is only proven with state published directly in tests. | Out of scope. Reported to the conductor as a finding. Auth0 does not depend on those fields.                               |

## 15. Open questions for Ben (all DECIDED at the recommended default)

Ben delegated these to the conductor and reviews the spec PRs, so he can overturn any of them there.

| #   | Question                                                              | Decision                                                                                                                                                   |
| --- | --------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Q1  | The issue says "Auth0 / Okta". Ship Auth0 only?                       | **DECIDED: Auth0 only.** Okta is [#155](https://github.com/MicroZenHub/MicroZen/issues/155) (needs `scp` support in Core). Enum `5` held.                  |
| Q2  | Where do tenant domain and API audience live?                         | **DECIDED: configuration** (`Auth0:Domain`, `Auth0:Audience`). No proto, DB or dashboard schema change. The allowed client list still comes from MicroZen. |
| Q3  | Document the Action plus `MicroZen:UserIdClaims` option (6.3)?        | **DECIDED: yes**, in the README, marked as an operator workaround.                                                                                         |
| Q4  | More than one Auth0 domain per host?                                  | **DECIDED: no.** One `Auth0:Domain`.                                                                                                                       |
| Q5  | Publish to NuGet in #72?                                              | **DECIDED: no.** [#156](https://github.com/MicroZenHub/MicroZen/issues/156).                                                                               |
| Q6  | One API accepting both user and machine tokens?                       | **DECIDED: no in #72**, same as Cognito.                                                                                                                   |
| Q7  | Accept ID tokens at the API?                                          | **DECIDED: no.** Audience validation rejects them.                                                                                                         |
| Q8  | Read the `permissions` claim as well as `scope`?                      | **DECIDED: no.** `scope` only.                                                                                                                             |
| Q9  | Land the `ToMessage` line and enum numbers in a shared prep PR first? | **DECIDED: yes**, the foundation PR (section 0).                                                                                                           |

## 16. Acceptance

- [ ] `core/csharp/MicroZen.Auth.Auth0` exists with the layout in 4.1, is in `MicroZen.Core.sln`, builds, and packs (`.nupkg`) at `0.0.1.0`.
- [ ] `AddMicroZenAuth0(policies, grantTypes)` and `UseMicroZenAuth0()` exist and call Core, like Cognito. `Auth0AuthProvider.Name == "auth0"`.
- [ ] All five supported grants route to a handler; any other grant, or none, throws `NotImplementedException`.
- [ ] Validation enforces issuer (trailing slash), audience, lifetime, RS256 only, JWKS with in-request rotation refresh, allow-list by client id and `Provider == Auth0`, user vs machine token kind, scope through Core's policy, and denial of `token_use` claims. Empty state denies everything.
- [ ] Configuration comes from `Auth0:Domain` and `Auth0:Audience`, validated at startup. No secret is read, hardcoded or logged.
- [ ] The foundation PR has merged (`Provider.Auth0 = 4`, `ToMessage()` sends `Provider`, harness members). #72 edits neither `client.proto` nor `ToMessage()`.
- [ ] Tests in sections 9.2 to 9.4 pass. Each break in 9.5 was run and shown to fail the named tests; results are in the PR body.
- [ ] `Core_DoesNotReferenceAnyProviderPackage` still passes. No change to `MicroZen.Core` or to `MicroZen.Api` (no `Program.cs`, csproj, proto or entity edit).
- [ ] No new third-party package; `Directory.Packages.props` unchanged.
- [ ] Package README written. In `ecosystem.md`, `structure.md` and `docs/architecture.md` only the Auth0 bullets and rows are edited; shared sentences are left for the docs sweep PR.
- [ ] `npx nx reset`, `npx nx format:check`, `npx nx affected -t lint test build` and `dotnet test core/csharp/MicroZen.Core.sln --configuration Release` pass in CI.
- [ ] Manual check on a real Auth0 tenant: Authorization Code with PKCE, Client Credentials, Device Authorization and Refresh Token tokens are accepted from an allowed client and denied after the client is removed from MicroZen and the poll runs.
- [ ] Follow-ups reference the existing issues (section 13). The code PR says `Resolves #72`.
