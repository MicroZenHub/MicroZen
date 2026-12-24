# Spec: #70 - MicroZen.Auth.Supabase provider package

Issue: MicroZenHub/MicroZen [#70](https://github.com/MicroZenHub/MicroZen/issues/70). Epic: #77. Blocked-by: #69 (package split, merged).
Builds on: #69 (`MicroZen.Core` + `MicroZen.Auth.Cognito`), #106 (JWT integration harness), #109 (scope check), #144 / PR #146 (`X-API-Key`), #79 / PR #147 (per-organization authorization).
Base checked: `origin/main` @ `0e6f2de`. Revised 2026-12-24 to the conductor's reconciliation of the four provider specs (section 12, section 16).
**Depends on the FOUNDATION PR (chat-207), which lands first.** #70's code PR must not start before it merges. The foundation PR owns: `OAuth2ClientCredentials.ToMessage()` sets `Provider`; Cognito `CurrentPools` ignores non-`Aws` credentials; `Provider.Supabase = 3` and `Provider.Auth0 = 4` in `client.proto` (`Azure = 1` and `Google = 2` are reused for Entra and Google); and the shared test-harness members listed in section 11. This spec uses those names exactly and does not define variants.
Scope of the #70 code PR: new project `core/csharp/MicroZen.Auth.Supabase` (+ tests), the `MicroZen:Provider` switch in `MicroZen.Api/Program.cs` and the `MicroZen.Api.csproj` project reference, Supabase lines in docs. .NET only. No `TargetFramework` change. No DB migration. No proto change (the foundation PR made it).
Parallel specs: #71 (Entra), #72 (Auth0), #73 (Google). Section 12 lists every shared touchpoint and who owns it.
Follow-up issues that exist now: #154 identity link table, #155 Okta, #156 NuGet publish, #157 extract shared JWT plumbing into Core, #158 multi-provider host, MicroZen.Web #23 dashboard provider lists.

> SPEC ONLY. This document contains no production code changes. Code blocks below are the intended shape for the implementer.

---

## 1. Problem

Supabase is now MicroZen's first-class identity provider (the business moved off Cognito, and the dashboard already signs users in with Supabase). `MicroZen.Core` can plug in any provider through `IMicroZenAuthProvider`, but only `MicroZen.Auth.Cognito` exists. Nothing in the API can validate a Supabase-issued JWT, and `Provider` has no Supabase value, so a Supabase client cannot be catalogued.

Quoted from current `origin/main`:

```proto
// MicroZen.Api/Protos/client.proto
enum Provider {
  // AWS Cognito
  AWS = 0;
  // Azure Entra
  Azure = 1;
  // Google Identity Platform
  Google = 2;
}
```

```csharp
// MicroZen.Api/Program.cs
builder.Services.AddMicroZenCognito(policies, OAuth2GrantType.AuthorizationCodeWithPKCE);
...
app.UseMicroZenCognito(); // enforces [Authorize]; must run after UseCors()
```

```csharp
// MicroZen.Core/IMicroZenAuthProvider.cs
public interface IMicroZenAuthProvider
{
	string Name { get; }
	void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes);
}
```

Four facts from the real code shape this spec. Each one is something the Cognito pattern does not cover for Supabase.

1. **Supabase access tokens carry no `scope` claim and no `token_use` claim.** `ScopeHandler` (`MicroZen.Core/Authorization/ScopeAuthorization.cs`) requires a `scope` claim containing every scope in `MicroZen:RequiredScopes` (default `api/read`), and only exempts tokens whose `token_use` is `id`. A correct Supabase token would get 403 on every endpoint. Section 6.5.
2. **The registry cannot tell a provider which issuer to trust.** `GetAllowedOAuthClientCredentials` builds each credential with `OAuth2ClientCredentials.ToMessage()`:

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

   `user_pool_id`, `region`, `type` and `provider` are never set, and the `OAuth2ClientConfigs` table has no column for pool, region or issuer (only `Provider`, an int). The wire `Provider` is always `0` (AWS) today. Two consequences: (a) Cognito's `LazyBearer.IssuerOf` builds `https://cognito-idp..amazonaws.com/` from empty strings when it reads state from the real API, which is a gap in the existing code and outside #70; (b) a Supabase package cannot filter credentials by provider until `ToMessage` sets `Provider` (the foundation PR does this), and it cannot learn the project URL from the registry at all, so the issuer comes from package config (decided, Q5). Section 5.

3. **`CallerIdentityResolver` already works for Supabase.** `sub` is the Supabase `auth.users.id` UUID, and `OrganizationUser.UserId` is a `Guid`. No identity link is needed. Section 7.
4. **`JwtBearerDefaults.AuthenticationScheme` is registered once by `AddMicroZenAuth`.** The API can run one provider at a time. Section 8 and 12.

## 2. What Supabase offers, per OAuth2 grant type

Source: Supabase docs, "OAuth 2.1 Server" and "OAuth Flows" ([overview](https://supabase.com/docs/guides/auth/oauth-server), [flows](https://supabase.com/docs/guides/auth/oauth-server/oauth-flows)), "JWTs" and "JWT Claims Reference" ([jwts](https://supabase.com/docs/guides/auth/jwts), [fields](https://supabase.com/docs/guides/auth/jwt-fields)), "JWT Signing Keys" ([signing keys](https://supabase.com/docs/guides/auth/signing-keys)). Read 2026-12-24.

What Supabase Auth is, in one paragraph: a hosted auth server (per project: `https://<project-ref>.supabase.co/auth/v1`) that signs users in (password, magic link, social, SSO, anonymous) and issues JWT access tokens. It can also act as an OAuth 2.1 / OIDC authorization server so third-party apps sign in "with your project". The docs state it supports exactly two OAuth grant types: authorization code with PKCE, and refresh token. The docs say `client_credentials` and `password` are not supported.

| MicroZen `OAuth2GrantType`  | Supabase can issue it?                                                                                                                                       | Package behavior                                                                                                                                                                                              |
| --------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `AuthorizationCodeWithPKCE` | **Yes.** PKCE is mandatory for every client (OAuth 2.1). Public clients (`token_endpoint_auth_method: none`) and confidential clients both exist.            | Supported. Registers the bearer handler.                                                                                                                                                                      |
| `RefreshToken`              | **Yes.** `grant_type=refresh_token`. Tokens it returns are ordinary Supabase access tokens.                                                                  | Supported. Same validation as above; shares the handler (same as Cognito).                                                                                                                                    |
| `AuthorizationCode` (plain) | **No.** Supabase never runs the code flow without PKCE.                                                                                                      | Not supported on its own. `AddAuthentication` throws `NotImplementedException` when this is the only requested grant. If `AuthorizationCodeWithPKCE` or `RefreshToken` is also requested, it is ignored (Q6). |
| `ClientCredentials`         | **No.** The docs say so. There is no machine-to-machine OAuth client in Supabase Auth. The `service_role` key and `sb_secret_...` keys are not OAuth tokens. | Not supported. Throws `NotImplementedException`. Machine callers keep using the `X-API-Key` path (section 9). The package must never accept a `service_role` or `anon` JWT.                                   |
| `DeviceAuthorization`       | **No.** Not in the documented grant list.                                                                                                                    | Not supported. Throws `NotImplementedException`.                                                                                                                                                              |

Direct sign-in sessions (a user signs in with the Supabase client; the dashboard does this) are not an OAuth grant in MicroZen's enum. They produce the same kind of JWT, with no `client_id` claim. The package accepts them under a flag (section 6.4).

The resource server (the thing this package runs in) only ever validates a JWT. It does not run any grant. So "supported" here means: Supabase can mint that token shape, and the package knows how to validate it.

## 3. Package layout and public API (mirrors Cognito)

```
core/csharp/MicroZen.Auth.Supabase/
  MicroZen.Auth.Supabase.csproj      copy of the Cognito csproj; Title/Description/PackageId changed
  project.json                       { "name": "MicroZen.Auth.Supabase", "targets": { "lint": {} } }
  README.md                          config, install, usage, grant matrix (section 2)
  SupabaseAuthProvider.cs            SupabaseAuthProvider : IMicroZenAuthProvider + SupabaseServiceCollectionExtensions
  SupabaseOptions.cs                 options record + validation
  Flows/SupabaseBearer.cs            AddSupabaseJwtBearer + per-request configuration (analog of LazyBearer)
  Flows/SupabaseJwks.cs              JWKS retriever + per-issuer ConfigurationManager cache
  Flows/AllowedClients.cs            client_id check against the registry (analog of Cognito AllowedClients)
  Flows/TokenKind.cs                 sub / role / is_anonymous checks (analog of Cognito TokenUse)
  Flows/ImpliedScope.cs              adds `scope` when the token has none (section 6.5)
```

Cognito names its flow extension classes `AuthorizationCode`, `ClientCredentials`, `DeviceAuthorization`. A consumer that references both packages and imports both `Flows` namespaces would hit an ambiguous `AddAuthorizationCodeJwtBearer`. Supabase therefore uses one distinct name, `AddSupabaseJwtBearer`, in `internal` scope (flows are `internal`; only the entry points are public).

Public surface, same shape as Cognito:

```csharp
namespace MicroZen.Auth.Supabase;

/// <summary>The MicroZen auth provider for Supabase Auth.</summary>
public class SupabaseAuthProvider : IMicroZenAuthProvider
{
	/// <inheritdoc />
	public string Name => "supabase";

	/// <inheritdoc />
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes)
	{
		if (grantTypes.Contains(OAuth2GrantType.AuthorizationCodeWithPKCE) || grantTypes.Contains(OAuth2GrantType.RefreshToken))
			builder.AddSupabaseJwtBearer(services);
		else
			throw new NotImplementedException("The OAuth2 Grant Types '" + string.Join(",", grantTypes.Select(x => x.ToString())) + "' are not supported by the MicroZen Supabase provider. Supabase supports AuthorizationCodeWithPKCE and RefreshToken.");
	}
}

public static class SupabaseServiceCollectionExtensions
{
	public static void AddMicroZenSupabase(this IServiceCollection services, Dictionary<string, AuthorizationPolicy>? policies = null, params OAuth2GrantType[] grantTypes)
		=> services.AddMicroZenAuth(new SupabaseAuthProvider(), policies, grantTypes);

	public static void UseMicroZenSupabase(this IApplicationBuilder app) => app.UseMicroZenAuth();
}
```

An empty `grantTypes` array throws (same as Cognito's final `else`). All public members get XML docs (`GenerateDocumentationFile` is on; the repo lints with `dotnet format --verify-no-changes`; `.editorconfig` uses tabs for `*.cs`).

`MicroZen.Auth.Supabase.csproj` references only `MicroZen.Core` and `System.Reactive` (the same two things Cognito references). It must not reference `MicroZen.Auth.Cognito` or any other provider package, and `MicroZen.Core` must not reference it (the existing `Core_DoesNotReferenceAnyProviderPackage` test covers the second half).

## 4. Configuration (no secrets in code)

The resource server states which Supabase project(s) it trusts. This is config, not registry data, because the registry has no place for an issuer (fact 2). It is one section under the existing `MicroZen` section so it travels with `MicroZen:AuthorityUrl` and `MicroZen:APIKey`.

`appsettings.json`:

```json
{
  "MicroZen": {
    "Supabase": {
      "Issuers": ["https://abcdefghijklmnopqrst.supabase.co/auth/v1"]
    }
  }
}
```

Environment variables: `MicroZen__Supabase__Issuers__0=https://abcdefghijklmnopqrst.supabase.co/auth/v1`.

```csharp
public sealed class SupabaseOptions
{
	public const string SectionName = "MicroZen:Supabase";

	/// <summary>Trusted issuers: `https://&lt;ref&gt;.supabase.co/auth/v1`, a custom domain, or a self-hosted `https://host/auth/v1`. Required, at least one.</summary>
	public string[] Issuers { get; set; } = [];

	/// <summary>Required `aud`. Supabase user access tokens use `authenticated`.</summary>
	public string Audience { get; set; } = "authenticated";

	/// <summary>Accept user sessions that have no `client_id` (the dashboard's own sign-in). Default true. Q1.</summary>
	public bool AllowDirectSessions { get; set; } = true;

	/// <summary>Accept Supabase anonymous users (`is_anonymous: true`). Default false. Q3.</summary>
	public bool AllowAnonymousUsers { get; set; } = false;

	/// <summary>Scopes added to a token that carries no `scope` claim. Empty list turns the feature off. Default `["api/read"]`. Q2.</summary>
	public string[] ImpliedScopes { get; set; } = ["api/read"];

	/// <summary>How long a fetched JWKS is reused. Supabase caches JWKS at its edge for 10 minutes and says not to cache longer in the app. Default 10 minutes.</summary>
	public TimeSpan JwksCacheDuration { get; set; } = TimeSpan.FromMinutes(10);
}
```

Rules, enforced at startup by `SupabaseOptions` validation (throw `InvalidOperationException` from `AddAuthentication`, so the app fails to start rather than failing open):

- `Issuers` has at least one entry. Each is an absolute URL, `https` (see below), no query or fragment, and has no trailing `/`. A trailing slash is trimmed once; a second one is an error.
- `http` issuers are allowed only when `JwtBearerOptions.RequireHttpsMetadata` is false (local Supabase CLI at `http://127.0.0.1:54321/auth/v1`). The package does not add its own switch for this; it uses the existing JwtBearer option, which `HttpDocumentRetriever.RequireHttps` is already wired to in the Cognito pattern.
- `Audience` is not blank. A blank audience never means "any audience".
- No secret is read by this package. Specifically: it never reads or accepts the legacy JWT secret (HS256), the `anon` key, the publishable key (`sb_publishable_...`) or the secret key (`sb_secret_...`). There is no option for them. Section 6.2 explains why HS256 is refused.
- `MicroZen:APIKey` stays Core's and is already a config/env value (never hardcoded; `.env.example` has no real values).

Secrets that do exist in this design: the OAuth client secret of a confidential Supabase client is stored in the registry (`OAuth2ClientSecret`, encrypted column) like any other provider's. The package does not use it (Supabase tokens are asymmetric-signed). The registry still sends it to every resource server in `GetAllowedOAuthClientCredentials`, as it does for Cognito today. Not changed by #70. Recommend registering Supabase clients as public clients (no secret). See R6.

## 5. Provider enum and registry (owned by the foundation PR)

#70 depends on these changes and does not make them. They are listed so the implementer knows what is already on `main` when the code PR starts.

### Proto (`MicroZen.Api/Protos/client.proto`), after the foundation PR

```proto
enum Provider {
  // AWS Cognito
  AWS = 0;
  // Azure Entra
  Azure = 1;
  // Google Identity Platform
  Google = 2;
  // Supabase Auth
  Supabase = 3;
  // Auth0
  Auth0 = 4;
}
```

- **Supabase = 3.** Generated C# member: `MicroZen.Grpc.V1.Provider.Supabase`. (`AWS` generates `Provider.Aws`.) `Azure` and `Google` are reused by Entra and Google, so #71 and #73 add no member. `Auth0 = 4` is for #72.
- `Provider` has no `reserved` numbers. The reserved numbers in this file belong to `GrantType` (`reserved 4, 5, 6` and three names). #70 does not touch `GrantType`.
- Existing members are not renamed (gRPC JSON transcoding sends enum **names**; the dashboard enum mirrors the numbers).
- No DB migration. `OAuth2ClientConfigs.Provider` is an unconstrained `integer`.
- `OAuth2GrantType.cs` summary ("All five members are implemented via AWS Cognito") is left as is. The per-provider matrix lives in `ecosystem.md` and each package README.

### Registry, after the foundation PR

- `OAuth2ClientCredentials.ToMessage()` sets `Provider = Provider`, so credentials reach resource servers with their real provider. The Supabase package filters on `c.Provider == Provider.Supabase`. The foundation PR carries the test for this; #70 does not duplicate it, but `ProviderEnumTests` (section 11) pins the Supabase number.
- Cognito `CurrentPools` ignores credentials whose provider is not `Aws`, so a Supabase credential in the shared state cannot become a bogus Cognito user pool, and the reverse holds because the Supabase package filters on its own provider.
- **No registry "authority" or issuer field.** The registry still has no issuer, pool or region column, and #70 does not add one. The Supabase issuer comes from package config (`MicroZen:Supabase:Issuers`, section 4). The package needs neither `user_pool_id` nor `region`.

## 6. JWT validation

### 6.1 Token shape the package accepts

A Supabase **user access token** (direct session, or issued to an OAuth client). Real claims, from the docs:

```json
{
  "iss": "https://<project-ref>.supabase.co/auth/v1",
  "aud": "authenticated",
  "sub": "<auth.users.id uuid>",
  "role": "authenticated",
  "exp": 1735819200,
  "iat": 1735815600,
  "aal": "aal1",
  "session_id": "<uuid>",
  "email": "user@example.com",
  "is_anonymous": false,
  "client_id": "<oauth client uuid>"
}
```

`client_id` is present only on tokens issued to a Supabase OAuth client. There is no `token_use`, no `scope`, and `aud` is always `authenticated` (it does not name the client).

### 6.2 Signature, issuer, audience, lifetime, key rotation

```csharp
options.TokenValidationParameters = new TokenValidationParameters
{
	ValidIssuers = config.Issuers,
	ValidateIssuer = true,
	ValidAudience = config.Audience,
	ValidateAudience = true,
	ValidateLifetime = true,
	RequireExpirationTime = true,
	RequireSignedTokens = true,
	ValidateIssuerSigningKey = true,
	ValidAlgorithms = ["RS256", "ES256"],
	IssuerSigningKeyResolver = (_, token, kid, _) => SupabaseJwks.KeysFor(options, managers, config, token.Issuer, kid),
};
options.Configuration = new OpenIdConnectConfiguration(); // same trick as Cognito: handler needs a source; keys come from the resolver
```

- **Issuer and audience use the library's own validation.** Cognito needs a custom `IssuerValidator` because pools come from runtime state. Supabase issuers are static config, so `ValidIssuers` is simpler and cannot be wrong in a custom way. `aud` is checked (Cognito turns audience validation off because its access tokens have no `aud`; Supabase tokens always have one). This rejects Supabase OIDC **ID tokens** (their `aud` is the client id), `anon` and `service_role` tokens (`aud` `anon` or absent, `iss` is the literal `supabase`).
- **Algorithms: RS256 and ES256 only.** Those are Supabase's two asymmetric signing options. `HS256` is refused: Supabase itself says to avoid shared-secret verification, and holding that secret would make this service able to mint any user's token. `EdDSA` (Ed25519) is "coming soon" at Supabase and `System.IdentityModel` does not verify it, so it is not accepted. If a project is still on the legacy HS256 secret its JWKS is `{"keys":[]}` and every token fails closed; the package logs a warning when a JWKS has zero usable keys, and the README tells the operator to migrate the project to asymmetric signing keys.
- **JWKS source: `{issuer}/.well-known/jwks.json`**, fetched directly. The package does not depend on OIDC discovery (`/.well-known/openid-configuration`) being enabled for the project; Supabase documents the JWKS URL as the way to verify tokens. A small `IConfigurationRetriever<JsonWebKeySet>` (`new JsonWebKeySet(await retriever.GetDocumentAsync(address, ct))`) plugs into `ConfigurationManager<JsonWebKeySet>`, one per issuer, held in a `ConcurrentDictionary` exactly like Cognito's `managers`. Keys with `kty` other than `RSA` or `EC`, or with `use` other than `sig`/absent, are dropped.
- **Backchannel:** build the `HttpClient` the way `LazyBearer.DiscoveredKeys` does (`options.Backchannel ?? new HttpClient(options.BackchannelHttpHandler ?? new HttpClientHandler()) { Timeout = options.BackchannelTimeout }`, `RequireHttps = options.RequireHttpsMetadata`). It is built lazily at first request because the integration harness sets `BackchannelHttpHandler` after the provider registers.
- **Key rotation:** `AutomaticRefreshInterval = JwksCacheDuration` (default 10 min, Supabase's own edge TTL; the docs say not to cache longer), `RefreshInterval = options.RefreshInterval` (minimum gap between forced refreshes, so a flood of bad `kid`s cannot hammer Supabase). On a `kid` that is not in the cached set, call `manager.RequestRefresh()` once and re-read, same as Cognito. A token with no `kid` is checked against every cached key (signature must still verify).
- **Known lag:** Supabase's edge caches JWKS for up to 10 minutes and "cache is cleared every 20 minutes". A key created and rotated in immediately may be rejected until that cache clears. Supabase's guidance is to publish the standby key and wait before rotating. This is a Supabase operations note for the README, not something the package can fix. Revoking a key is not instant for this package either (R3).
- **Lifetime:** `ValidateLifetime = true`, library default clock skew (5 min), same as Cognito.
- **Blocking JWKS fetch:** the key resolver is synchronous, so the first fetch blocks a thread. Cognito has the same shortcut (`// shortcut:` comment in `LazyBearer`). Copy the comment. Cached afterwards.

### 6.3 Token kind check (analog of Cognito `TokenUse`)

Cognito tells user tokens from machine tokens with `token_use` and `sub == client_id`. Supabase has no machine tokens, so the check is a closed list run in `OnTokenValidated`, after `AllowedClients`:

```csharp
// TokenKind.IsAllowed(principal, options)
sub  = principal.FindFirst("sub") ?? principal.FindFirst(ClaimTypes.NameIdentifier)   // must be present and non-empty
role = principal.FindFirstValue("role")                                               // must be exactly "authenticated"
anon = principal.FindFirstValue("is_anonymous")                                       // "true" => reject unless AllowAnonymousUsers
```

Fails closed: missing `sub`, any `role` other than `authenticated` (`anon`, `service_role`, absent), or `is_anonymous == true` when not allowed, each fail the token with a specific message. (`aud` and `iss` already reject `anon` and `service_role` JWTs; the `role` check is a second wall.) `sub` format is not checked here; `ICallerIdentityResolver` does that (section 7).

**Supabase `role` is a Postgres role, not a MicroZen role.** The package never maps `role`, `app_metadata` or `user_metadata` to a MicroZen permission. Roles for members are #145 and live in MicroZen's own tables.

### 6.4 Allowed clients and removed-client denial (analog of Cognito `AllowedClients`)

```csharp
// registered: state (MicroZenOAuth2State) read per request, filtered by provider
var registered = CurrentCredentials(state)                       // state.State.Take(1).Wait(), same as LazyBearer.CurrentPools
	.Where(c => c.Provider == Provider.Supabase)
	.Select(c => c.ClientId).ToHashSet(StringComparer.Ordinal);

var clientId = principal.FindFirstValue("client_id");
if (clientId is not null)       => allowed only if registered.Contains(clientId)
else                            => allowed only if options.AllowDirectSessions
```

- State is read on **every request**, never cached in the handler. When the MicroZen authority removes (or disallows) a client, the next poll (`MicroZen:Interval`, default 5 minutes) drops it from state and its tokens get 401, even though the JWT has not expired. This is the same "removed-client denial" Cognito has (`ClientRemovedAfterIssuance_IsDenied`).
- Before the first poll the state is empty. Tokens that carry a `client_id` are denied (fail closed). Direct sessions do not need the registry, so they are accepted before the first poll when `AllowDirectSessions` is true (Q4, R2).
- A token whose `client_id` is registered under another provider (for example a Cognito client id) is denied (the `Provider` filter, section 5).
- A direct session has no client to remove. It stops working only when its JWT expires, the issuer is dropped from config, or `AllowDirectSessions` is turned off.

### 6.5 Scope handling

`ScopeHandler` fails closed without a `scope` claim. Supabase's own docs say OAuth `scope` values (`openid email profile phone`) only control what OIDC/userinfo data is returned, "custom scopes are not currently supported", and "all OAuth access tokens have full access to user data". Supabase access tokens do not carry a `scope` claim.

Proposed behavior (all inside the package, no Core change):

- If the validated token has a `scope` claim, leave it alone. A claim added by a Supabase [Custom Access Token Hook](https://supabase.com/docs/guides/auth/auth-hooks/custom-access-token-hook) (for example `api/read api/write`) is checked normally by `ScopeHandler`.
- If it has none, `ImpliedScope` adds one `scope` claim, the space-joined `ImpliedScopes` (default `api/read`), to the principal in `OnTokenValidated`. This is honest because Supabase user tokens are full-access tokens; the real limit on data is per-organization membership (#79), not scope.
- `ImpliedScopes = []` turns it off, so every Supabase token needs a hook-supplied `scope` claim.
- If `MicroZen:RequiredScopes` is changed to something `ImpliedScopes` does not satisfy, every Supabase token gets 403. That is a visible misconfiguration, not a fail-open.
- Never overwrite a token's own `scope` claim, including `openid email`. A token whose real `scope` lacks the required scope gets 403.

This is the most debatable decision in the spec (Q2). The alternative, a Core change to make `ScopeHandler` provider-aware, would touch the file the other three specs may also want to change (section 12, item 9).

## 7. Identity mapping for per-organization authorization (#79)

- **Claim that becomes the caller id: `sub`.** `CallerIdentityResolver` default claim list is `["sub", ClaimTypes.NameIdentifier]`, and `AddMicroZenAuth` clears `DefaultInboundClaimTypeMap`, so the raw `sub` is the claim.
- **Is it a Guid? Yes.** `sub` is `auth.users.id`, a UUID (docs: "`sub`: The user ID (UUID)"). `Guid.TryParse` succeeds and `OrganizationUser.UserId` (a `Guid`, unencrypted `uuid` column per the #79 spec) matches it. **No link table, no mapping, no `MicroZen:UserIdClaims` override, and no change to `MicroZen.Api` identity code is needed for Supabase.** This matches the #79 spec table row "Supabase (#70): works in v1".
- OAuth-client tokens also carry `user_id` equal to `sub`. Ignored; `sub` is canonical.
- **Same user, any token type.** A dashboard direct session and an OAuth-client token for the same person have the same `sub`, so they see the same organizations.
- **What is denied before it reaches the resolver:** anonymous users (Q3), `anon` and `service_role` tokens. If an operator sets `AllowAnonymousUsers = true`, an anonymous user has a Guid `sub` with no membership, so list calls return empty and by-id calls return `PermissionDenied`; they can still create an organization (any caller with a Guid can), which is why the default is false.
- **Email:** `GetEmail` reads the `email` claim and the bootstrap stores `email ?? string.Empty`. Phone-only users have an empty `email`; their `OrganizationUser.Email` is empty. Acceptable, noted.
- **Mixed providers and the 403 rule (#79 Q9):** if the API ever accepted tokens from two providers, a non-Guid `sub` (Auth0 `auth0|...`, Google numeric) would get `PermissionDenied` "Caller identity is not recognized." until an identity link table exists. That behavior is accepted by Ben (#79 Q9) and is unchanged by #70. Supabase is not affected.
- **Risk carried from #79 (R4):** membership is keyed on a bare Guid with no issuer. Two trusted Supabase projects in `Issuers` would each mint random UUIDs, so a collision is not a practical risk, but the same human with accounts in two projects is two users. Documented in README.

## 8. Wiring into `MicroZen.Api` (provider switch)

`AddMicroZenAuth` registers the default bearer scheme once, so the API can run one provider at a time. #70 adds a config switch with **no behavior change by default**:

```csharp
// Program.cs (replaces the single AddMicroZenCognito line)
var authProvider = builder.Configuration["MicroZen:Provider"] ?? "cognito";
switch (authProvider.ToLowerInvariant())
{
	case "cognito":
		builder.Services.AddMicroZenCognito(policies, OAuth2GrantType.AuthorizationCodeWithPKCE);
		break;
	case "supabase":
		builder.Services.AddMicroZenSupabase(policies, OAuth2GrantType.AuthorizationCodeWithPKCE);
		break;
	default:
		throw new InvalidOperationException($"MicroZen:Provider '{authProvider}' is not supported. Use 'cognito' or 'supabase'.");
}
...
app.UseMicroZenAuth(); // was app.UseMicroZenCognito(); both are the same one-line wrapper over Core
```

- `MicroZen.Api.csproj` gets `<ProjectReference Include="..\MicroZen.Auth.Supabase\MicroZen.Auth.Supabase.csproj" />` next to the Cognito one. This also gives `MicroZen.Api.Test` the package transitively (the same way it gets Cognito).
- The API passes `AuthorizationCodeWithPKCE`, which both providers support.
- #70 owns this switch. It is written so a later provider adds one `case`, but #71, #72 and #73 do **not** edit `Program.cs` or `MicroZen.Api.csproj` in v1. Accepting several providers' tokens in one API at the same time is issue #158 and is not part of #70 (R5).
- `docs/architecture.md` line 111 says the dashboard's Supabase token "never reaches this API". That stays true until the dashboard follow-up (section 13, MicroZen.Web #23) sends it and `MicroZen:Provider=supabase` is set. Edit only that sentence, nothing else on the page (section 12, item 11).

## 9. Interaction with the API-key path (#146)

None, by design.

- `X-API-Key` is a separate scheme (`APIKeyIdentity.Scheme`, `APIKeyAuthenticationHandler`). `[Authorize(Policy = Constants.APIKeyAuthPolicy)]` pins it to `GetClientIdFromApiKey` and `GetAllowedOAuthClientCredentials`, and those two RPCs name that scheme explicitly. A Supabase bearer token never satisfies that policy, and an API key never satisfies the default policy.
- The package does not add, replace or read the API-key scheme. `MicroZen.Core` keeps polling the authority with `X-API-Key` only.
- Supabase `service_role` / secret keys are **not** an alternative to the API key and are rejected as bearer tokens (6.2, 6.3). Machine callers use MicroZen API keys.
- Test: a valid Supabase bearer token sent to `GetClientIdFromApiKey` gets 401/403 (policy mismatch), and an API key on a user RPC gets 401. These are covered by the existing `APIKeyAuthenticationTests` shape; add one Supabase case to `ServiceAuthorizationTests`-style coverage only if the switch is on in a test (not required; see section 10).

## 10. Dependencies and licenses

New NuGet packages: **none.** The csproj references what Cognito already references.

| Package                                                                                                                                     | Used for                                         | License (nuget.org, checked 2026-12-24) | Status                                |
| ------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------ | --------------------------------------- | ------------------------------------- |
| `MicroZen.Core` (project)                                                                                                                   | provider contract, state, scope policy           | Apache-2.0 (repo license)               | project reference                     |
| `System.Reactive` 7.0.0                                                                                                                     | reading `MicroZenOAuth2State` (`Take(1).Wait()`) | MIT                                     | already in `Directory.Packages.props` |
| `Microsoft.AspNetCore.Authentication.JwtBearer` (via Core)                                                                                  | bearer handler                                   | MIT                                     | transitive, already in props          |
| `Microsoft.IdentityModel.Tokens`, `...Protocols`, `...Protocols.OpenIdConnect`, `System.IdentityModel.Tokens.Jwt` (transitive of JwtBearer) | `JsonWebKeySet`, `ConfigurationManager<T>`       | MIT                                     | transitive, no new reference          |

Considered and **not** added: `supabase` / `Supabase.Gotrue` (MIT). A resource server only validates JWTs against a JWKS; it does not call the Supabase API, and these SDKs bring a large dependency tree (and would tie MicroZen's release cadence to theirs). No non-permissive license anywhere. No `Directory.Packages.props` change. Dependabot's existing `/core/csharp` NuGet entry already covers the new project.

## 11. Tests

All tests live in `core/csharp/MicroZen.Api.Test`, reuse the #106 harness (`FakeOidcAuthority`, `JwtTestHost`, `IAuthProviderUnderTest`) and need no network, database or Docker. New files, with the `extern alias MicroZenCore` header the existing integration tests use:

| File                                               | What it covers                                                                                   |
| -------------------------------------------------- | ------------------------------------------------------------------------------------------------ |
| `Integration/Harness/SupabaseProviderUnderTest.cs` | `IAuthProviderUnderTest` for Supabase; issuer `https://abcdefghijklmnopqrst.supabase.co/auth/v1` |
| `Integration/SupabaseJwtIntegrationTests.cs`       | token validation matrix (below)                                                                  |
| `Integration/SupabaseCallerIdentityTokenTests.cs`  | validated token's `sub` reaches `CallerIdentityResolver` (the `/whoami` endpoint in the host)    |
| `Definitions/SupabaseProviderBoundaryTests.cs`     | `Name`, grant-type matrix, options validation, Core stays provider-free                          |
| `Definitions/ProviderEnumTests.cs`                 | pins `Provider.Supabase == 3` and the existing members as literal ints                           |

### Harness members (owned by the foundation PR; #70 only uses them)

The foundation PR adds these names. #70 uses them exactly and adds no variants:

- `TokenSpec.Claims`: `IReadOnlyDictionary<string, object?>?`, applied last; a `null` value removes that claim.
- `TokenSpec.TokenUse` is nullable, plus `TokenSpec.OmitCognitoClaims` (drops the Cognito-shaped `token_use` and `client_id`).
- `FakeOidcAuthority.MintRaw(issuer, claims, key?)`: mint a token from an exact claim set (used for `service_role`, `anon`, ID-token-shaped and malformed cases).
- `FakeOidcAuthority.AddEcKey()`: P-256 key for `ES256`; the JWKS emits `kty:EC` with `crv`, `x`, `y`.
- `JwtTestHost.StartAsync(..., config)`: extra in-memory configuration merged into the host.
- `IAuthProviderUnderTest.Configuration`: default interface member returning provider configuration. `SupabaseProviderUnderTest` overrides it to return `MicroZen:Supabase:Issuers:0 = https://abcdefghijklmnopqrst.supabase.co/auth/v1` plus any option under test.

For a Supabase user token the tests use `OmitCognitoClaims = true` and set `aud`, `role`, `is_anonymous`, `client_id` through `Claims`. If the foundation PR lands with a member under a different name, the foundation PR wins and this spec is updated.

### `SupabaseJwtIntegrationTests` (each case once for `RS256` and once for `ES256` where it is about keys)

Positive: valid direct-session token (no `client_id`); valid token with a registered `client_id`; both signing algorithms; token with `scope` containing `api/read` among others; token signed by a rotated key accepted after JWKS refresh (assert `JwksRequests` increased, as the Cognito test does).

Negative (each must be 401 unless noted):

- expired; not-yet-valid (`nbf`); wrong issuer; **wrong audience** (OIDC ID token shaped `aud = client id`); `aud = anon`
- bad signature; forged key with the real `kid`; `alg=none`; **`HS256` signed with a guessed secret**; HS256 where the "secret" is the public key bytes
- missing header; malformed header; `service_role`-shaped token (`iss = supabase`, `role = service_role`, no `aud`); `role = anon`; `role` absent
- `is_anonymous = true` (401), and 200 when `AllowAnonymousUsers = true`
- `client_id` not registered; `client_id` registered under `Provider.Aws` only; direct session when `AllowDirectSessions = false`
- **removed client:** token accepted, `Publish([])`, same token 401 (the Cognito `ClientRemovedAfterIssuance_IsDenied` shape)
- before any state: token with `client_id` 401; direct session 200 (documents Q4)
- scope: no `scope` claim + default options 200 (implied); `scope = "openid email"` 403 (not overwritten); `scope = "api/read"` 200; `ImpliedScopes = []` and no `scope` 403
- startup: `Issuers` empty throws; `http` issuer throws when `RequireHttpsMetadata` is true; blank `Audience` throws; two issuers, token for each accepted, token from a third denied
- zero-key JWKS (HS256 project): every token 401 and a warning is logged

### Other tests

- `SupabaseProviderBoundaryTests`: `Name == "supabase"`; `AuthorizationCodeWithPKCE` and `RefreshToken` register; `AuthorizationCode`-only, `ClientCredentials`, `DeviceAuthorization`, an unknown grant `new GrantType("implicit")`, and `[]` each throw `NotImplementedException`; `AddMicroZenSupabase` registers `MicroZenOAuth2State`; the `MicroZen.Auth.Supabase` assembly references no other `MicroZen.Auth.*`.
- `SupabaseCallerIdentityTokenTests`: Guid `sub` in a direct session and in an OAuth-client token reaches the resolver unchanged; `sub = "not-a-guid"` gives `"null"`; email claim present or empty does not break validation.
- `ProviderEnumTests`: literal numbers (`Assert.Equal(3, (int)Provider.Supabase)`, and 0/1/2 for the existing three), written as literal ints, not `nameof`. The `ToMessage` and `CurrentPools` tests belong to the foundation PR; #70 relies on them.
- Provider switch: `MicroZenApiFactory` test with `MicroZen__Provider=supabase` and an issuer starts the host and `GET` of a protected route without a token is 401 (the factory replaces the bearer scheme with `TestAuthHandler`, so assert registration and startup, not token behavior). With an unknown value the host fails to start. Default (unset) is Cognito and the existing `ServiceAuthorizationTests` pass unchanged.

### Regression proof (mutation checks, to be run by the implementer and quoted in the PR)

Each row: revert the line, run the named tests, they must fail, restore.

| Mutation                                          | Tests that must fail                                                     |
| ------------------------------------------------- | ------------------------------------------------------------------------ |
| `ValidateAudience = false`                        | wrong-audience, `aud = anon`, ID-token-shaped, service_role-shaped tests |
| remove `ValidAlgorithms` (or add `HS256`)         | HS256 tests                                                              |
| remove the `role == authenticated` check          | `role = anon` / absent tests                                             |
| remove the `is_anonymous` check                   | anonymous-user test                                                      |
| remove the `Provider.Supabase` filter             | `client_id` registered under AWS only                                    |
| stop reading state per request (cache at startup) | removed-client test                                                      |
| remove `RequestRefresh()` on unknown `kid`        | rotated-key test                                                         |
| remove `ImpliedScope`                             | every valid-token test (403)                                             |
| make `ImpliedScope` overwrite an existing `scope` | `scope = "openid email"` test                                            |
| change `Supabase = 3` to another number           | `ProviderEnumTests` literal pin                                          |

CI gate (unchanged): `dotnet test core/csharp/MicroZen.Core.sln`. Local `dotnet build` cannot run from a scratch clone on the dev machine because of an xattr/Roslyn `.editorconfig` read failure; GitHub Actions is the authoritative gate for build and test.

## 12. Shared touchpoints with #71 (Entra), #72 (Auth0), #73 (Google)

Resolution below is the conductor's reconciliation. Provider PRs merge one at a time, after the foundation PR.

| #   | Touchpoint                                                                                      | Owner and resolution                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| --- | ----------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| 1   | `Protos/client.proto` `Provider` enum                                                           | **Foundation PR.** `Supabase = 3`, `Auth0 = 4`; `Azure = 1` (Entra) and `Google = 2` reused. #70 adds nothing.                                                                                                                                                                                                                                                                                                                                                                 |
| 2   | Registry issuer / pool / region                                                                 | **Decided: no registry field.** Issuer comes from package config (`MicroZen:Supabase:Issuers`). Nothing to add to proto or entity.                                                                                                                                                                                                                                                                                                                                             |
| 3   | `OAuth2ClientCredentials.ToMessage()` sets `Provider`; Cognito `CurrentPools` ignores non-`Aws` | **Foundation PR.** #70 depends on it and has no copy of the change.                                                                                                                                                                                                                                                                                                                                                                                                            |
| 4   | `MicroZen.Api/Program.cs`                                                                       | **#70 owns** the `MicroZen:Provider` switch (default `cognito`, extensible) and the `UseMicroZenAuth()` call. #71 to #73 do not edit `Program.cs` in v1. Multi-provider hosting is #158.                                                                                                                                                                                                                                                                                       |
| 5   | `MicroZen.Api/MicroZen.Api.csproj`                                                              | **#70 owns** its one `ProjectReference`. #71 to #73 do not edit this file in v1.                                                                                                                                                                                                                                                                                                                                                                                               |
| 6   | `core/csharp/MicroZen.Core.sln`                                                                 | Each provider PR runs `dotnet sln core/csharp/MicroZen.Core.sln add core/csharp/MicroZen.Auth.Supabase` (tool-generated GUID, never hand-written). Provider PRs merge one at a time, so a rebase on `main` resolves any adjacent-line conflict by keeping every project.                                                                                                                                                                                                       |
| 7   | CI (`ci.yml`, `nx.json`, `dependabot.yml`)                                                      | **No change.** The solution-wide build, `@nx/dotnet` inference and Dependabot's `/core/csharp` entry already cover a new project.                                                                                                                                                                                                                                                                                                                                              |
| 8   | Test harness members                                                                            | **Foundation PR** (section 11). #70 adds only its own `SupabaseProviderUnderTest` and test files.                                                                                                                                                                                                                                                                                                                                                                              |
| 9   | Scope handling (`ScopeHandler`, `MicroZen:RequiredScopes`)                                      | `ScopeHandler` is unchanged. The implied scope (6.5) lives in the Supabase package. Shared JWT plumbing, including scope handling, may move to Core under #157; #70 would then switch onto it.                                                                                                                                                                                                                                                                                 |
| 10  | Identity link table / `MicroZen:UserIdClaims`                                                   | **Nothing for #70** (Supabase `sub` is a Guid). The link table for non-Guid providers is #154.                                                                                                                                                                                                                                                                                                                                                                                 |
| 11  | Steering and docs                                                                               | #70 edits **only Supabase bullets and rows**: `.kiro/steering/ecosystem.md` (Supabase bullet in section 3 and the Supabase mention in section 4), `.kiro/steering/structure.md` (add one Supabase line), root `README.md` (the "for example Supabase" sentence), `docs/architecture.md` (line 111 only), `MicroZen.Core/README.md` (add Supabase to install step 4). It does **not** rewrite shared sentences. A final docs sweep PR follows after all four provider PRs land. |
| 12  | `Directory.Packages.props`                                                                      | No change (no new packages).                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| 13  | `appsettings.json`, `.env.example`, Core README config sample                                   | Adds `MicroZen:Provider` and the `MicroZen:Supabase` sample (commented in `.env.example`, placeholders only). Each provider uses its own `MicroZen:<Provider>` subsection; no shared keys.                                                                                                                                                                                                                                                                                     |
| 14  | Dashboard (`MicroZen.Web`)                                                                      | **MicroZen.Web #23** (one issue for all providers). Section 13 lists the Supabase part.                                                                                                                                                                                                                                                                                                                                                                                        |
| 15  | `OAuth2GrantType.cs` doc comment                                                                | Unchanged by #70.                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| 16  | NuGet publishing                                                                                | **#156.** Not in #70.                                                                                                                                                                                                                                                                                                                                                                                                                                                          |

## 13. Dashboard follow-up (MicroZen.Web, not done here)

Tracked as MicroZen.Web [#23](https://github.com/MicroZenHub/MicroZen.Web/issues/23) (all providers). Not part of #70's code PR; start after the backend merges. Current code (`origin/main`):

```ts
// libs/clients/src/lib/models/microzen-provider.model.ts
export enum MicroZenProvider { AWS = 0, Azure = 1, Google = 2 }
export const MICROZEN_PROVIDERS = [ { id: MicroZenProvider.AWS, name: 'AWS Cognito', icon: 'cognito.svg' }, ... ];

// libs/clients/src/lib/models/grant-type.model.ts
export const SUPPORTED_GRANT_TYPES = {
  [MicroZenProvider.AWS]: [AuthorizationCode, AuthorizationCodeWithPkce, ClientCredentials, DeviceAuthorization, RefreshToken],
  // Azure and Google implement nothing today
};
```

Needed:

1. `MicroZenProvider.Supabase = 3` and a `MICROZEN_PROVIDERS` entry `{ id: Supabase, name: 'Supabase', icon: 'supabase.svg' }` (plus the icon asset, and `assets/providers/supabase.png` in the backend repo for the package README).
2. `SUPPORTED_GRANT_TYPES[MicroZenProvider.Supabase] = [AuthorizationCodeWithPkce, RefreshToken]`. The other three grant rows render disabled, which is the existing "declared is not selectable" behavior.
3. Update `grant-type.model.spec.ts` (it asserts which providers are empty and AWS lists).
4. If the picker or form assumes `userPoolId`/`region`, nothing to do: the dashboard has no such fields today (`git grep userPool|region|issuer` in `libs/clients` finds nothing).
5. For the API to accept dashboard sessions: an HTTP interceptor on `ClientHttpService` / `OrganizationHttpService` calls that adds `Authorization: Bearer <supabase session access_token>` (`supabase.auth.getSession()`), and `MicroZen:Provider=supabase` on the API. Today the dashboard sends no bearer token to this API (`docs/architecture.md`).
6. Note for the form: Supabase OAuth clients are created in the Supabase dashboard; MicroZen only catalogues the `client_id` (and optional secret).

## 14. CI, packaging, versioning

- No workflow change (section 12, item 7). The `dotnet` job builds and tests the solution; the `main` job runs `nx format:check` and `nx affected -t lint test build`. A new project with a csproj and `project.json` is picked up by `@nx/dotnet`.
- `lint` target is `dotnet format --verify-no-changes` in the project root, so the new files must be formatted (tabs, `.editorconfig`). Prettier covers the markdown spec and README (`npx nx format:check`).
- Packaging copies Cognito: `GeneratePackageOnBuild`, `PackageId MicroZen.Auth.Supabase`, `Version 0.0.1.0`, `IncludeSymbols`/`snupkg`, `PackageReadmeFile README.md`, `Company MinkInk, LLC - DBA MicroZen`. There is no NuGet publish workflow in the repo today, so nothing publishes; that is issue #156 and outside #70.
- Versioning: lockstep with Cognito for now (`0.0.1.0`). The package depends on `MicroZen.Core` by project reference, so it ships against the Core in the same commit.

## 15. Risks

| #   | Risk                                                                                                                                                                                                                                                 | Mitigation                                                                                                                                                                                                                                                   |
| --- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| R1  | Implied scope (6.5) gives every authenticated Supabase user `api/read`. If the project allows open sign-up, anyone can sign up and pass the scope check.                                                                                             | Data stays behind #79 membership. Org creation is open to any caller with a Guid, so an open-sign-up project lets strangers create orgs. Operators should disable sign-ups or use `ImpliedScopes = []` plus a hook-supplied scope. Documented in README. Q2. |
| R2  | Direct sessions are accepted before the first registry poll and without a registered client (6.4).                                                                                                                                                   | Issuer allow-list is config, audience and role are enforced. Turn off with `AllowDirectSessions = false`. Q1, Q4.                                                                                                                                            |
| R3  | Revocation lag: a signed-out or deleted user's access token stays valid until `exp` (Supabase default 1 hour), and a revoked signing key can stay trusted for up to the JWKS cache time (10 to 20 min at Supabase's edge, plus `JwksCacheDuration`). | Accepted; same class of risk as Cognito. No call to Supabase `/auth/v1/user` per request in v1 (cost and latency). Documented.                                                                                                                               |
| R4  | HS256 projects fail closed (empty JWKS).                                                                                                                                                                                                             | Startup warning, README instructs migrating to asymmetric signing keys. We do not support the shared secret on purpose.                                                                                                                                      |
| R5  | One provider per API instance. A deployment that must accept Cognito and Supabase tokens at once cannot.                                                                                                                                             | `MicroZen:Provider` switch. Multi-provider hosting (policy scheme that forwards by `iss`, one named scheme per provider) is issue #158. Shared JWT plumbing is #157.                                                                                         |
| R6  | A confidential client's secret is sent to every resource server by `GetAllowedOAuthClientCredentials`. Unused by this package.                                                                                                                       | Recommend public Supabase clients (PKCE needs no secret). Existing behavior, not changed here.                                                                                                                                                               |
| R7  | The foundation PR's `ToMessage` change alters the wire value from always-`AWS` to the stored provider. A consumer that relied on the wrong `0` would change behavior.                                                                                | The app is not live (Ben, 2026-12-23). The only consumer in the repo is `MicroZenOAuth2State`, which does not read `Provider` today. The foundation PR tests pin the new behavior.                                                                           |
| R8  | Cognito reads `UserPoolId` and `Region` that the registry never sends (fact 2). Not caused by #70 but #70's tests cannot catch it.                                                                                                                   | The foundation PR makes Cognito `CurrentPools` ignore non-`Aws` credentials. The missing pool and region fields are not fixed by #70 or the foundation PR.                                                                                                   |
| R9  | Blocking JWKS fetch on the first request (sync key resolver).                                                                                                                                                                                        | Same shortcut as Cognito, cached after the first call. Comment says so.                                                                                                                                                                                      |
| R10 | Membership is keyed on a bare Guid (#79 R4). Two trusted Supabase projects mean one person can be two users.                                                                                                                                         | Documented. Default is one issuer.                                                                                                                                                                                                                           |

## 16. Decisions (Ben delegated; he reviews the spec PRs)

The recommended defaults are recorded as DECIDED. Ben can change any of them when reviewing this PR.

| #   | Question                                                                                                                        | Status      | Decision                                                                                                           |
| --- | ------------------------------------------------------------------------------------------------------------------------------- | ----------- | ------------------------------------------------------------------------------------------------------------------ |
| Q1  | Accept Supabase direct sessions (no `client_id`, for example the dashboard's own sign-in)?                                      | **DECIDED** | Yes (`AllowDirectSessions = true`). The dashboard needs it. Turn off per deployment.                               |
| Q2  | Supabase tokens have no `scope`. Imply `api/read` (full access, limited by org membership), or require a hook-supplied `scope`? | **DECIDED** | Imply `api/read` (`ImpliedScopes = ["api/read"]`). Configurable; `[]` requires a hook.                             |
| Q3  | Allow Supabase anonymous users (`is_anonymous: true`)?                                                                          | **DECIDED** | No. They get a real Guid `sub` and could create organizations.                                                     |
| Q4  | Should direct sessions wait for the first registry poll (fail closed before state loads), like Cognito?                         | **DECIDED** | No. They do not use the registry. The issuer list is config.                                                       |
| Q5  | Issuer from package config or from the registry?                                                                                | **DECIDED** | Package config (`MicroZen:Supabase:Issuers`). No registry field.                                                   |
| Q6  | Should plain `AuthorizationCode` (no PKCE) be accepted for Supabase?                                                            | **DECIDED** | No. Throw when it is the only grant; ignore it when PKCE or RefreshToken is also requested.                        |
| Q7  | Provider enum number for Supabase and the allocation for the rest?                                                              | **DECIDED** | `Supabase = 3`, `Auth0 = 4`. Entra and Google reuse `Azure = 1` and `Google = 2`. Added by the foundation PR.      |
| Q8  | Should the API accept Cognito and Supabase tokens at the same time?                                                             | **DECIDED** | Not in #70. One provider per instance via `MicroZen:Provider` (default `cognito`). Multi-provider hosting is #158. |
| Q9  | Publish the NuGet package from CI in #70?                                                                                       | **DECIDED** | No. Issue #156.                                                                                                    |

## 17. Acceptance (for the implementing PR, "Resolves #70")

- [ ] `core/csharp/MicroZen.Auth.Supabase` exists with the layout and public API in section 3, added to `MicroZen.Core.sln` with `dotnet sln add`, `project.json` with a `lint` target, README with config, grant matrix and Supabase-side notes.
- [ ] The foundation PR (chat-207) is merged first: `Provider.Supabase = 3`, `ToMessage` sets `Provider`, Cognito `CurrentPools` ignores non-`Aws`, and the shared harness members exist. #70's PR does not redefine any of them, and does not change `client.proto`.
- [ ] `ProviderEnumTests` pins the literal numbers 0, 1, 2, 3.
- [ ] Validation per section 6: `ValidIssuers`, audience `authenticated`, `RS256`/`ES256` only, JWKS from `{issuer}/.well-known/jwks.json`, cached for `JwksCacheDuration`, refresh on unknown `kid`, `role == authenticated`, `sub` required, anonymous denied by default, registered `client_id` required when present, `Provider.Supabase` filter, per-request state read (removed client denied).
- [ ] Scope: implied-scope behavior per 6.5 with tests, `ScopeHandler` unchanged.
- [ ] Grant types: `AuthorizationCodeWithPKCE` and `RefreshToken` register; `ClientCredentials`, `DeviceAuthorization`, plain `AuthorizationCode`-only and empty throw `NotImplementedException`.
- [ ] Identity: Guid `sub` reaches `ICallerIdentityResolver` in a real validated host (`/whoami`), a non-Guid `sub` gives `null`. No change to `MicroZen.Api` identity or tenancy code.
- [ ] `MicroZen:Provider` switch in `Program.cs`, default `cognito`, unknown value fails startup; existing tests unchanged.
- [ ] Every row of the mutation table was run and shown to fail, in the PR description.
- [ ] No hardcoded secret, key or project ref anywhere except clearly fake test values; `.env.example` has placeholders only.
- [ ] `dotnet test core/csharp/MicroZen.Core.sln` and `npx nx format:check` pass; `npx nx affected -t lint test build` passes.
- [ ] Docs updated only for Supabase bullets and rows (section 12, item 11); no shared sentence rewritten.
- [ ] Dashboard work stays in MicroZen.Web #23 (section 13); the Supabase part is added to that issue's list if missing.
