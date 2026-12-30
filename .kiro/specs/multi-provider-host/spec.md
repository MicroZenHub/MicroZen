# Spec: #158 - Multi-provider API host (accept tokens from more than one provider)

Issue: MicroZenHub/MicroZen [#158](https://github.com/MicroZenHub/MicroZen/issues/158) (sub-issue of epic [#77](https://github.com/MicroZenHub/MicroZen/issues/77)).
Follows: #70 Supabase, #71 Entra, #72 Auth0, #73 Google, #79 per-organization authorization, #144 API keys, #154 identity links (all merged).
Related, not part of this issue: [#145](https://github.com/MicroZenHub/MicroZen/issues/145) roles, [#155](https://github.com/MicroZenHub/MicroZen/issues/155) Okta, [#156](https://github.com/MicroZenHub/MicroZen/issues/156) NuGet publish, [#157](https://github.com/MicroZenHub/MicroZen/issues/157) shared JWT plumbing.
Base checked: `origin/main` @ `953186b`.
Scope: `core/csharp/MicroZen.Core`, the five `MicroZen.Auth.*` packages, `MicroZen.Api` (`Program.cs`, resolver), tests, docs. .NET only. No proto change. No DB migration. No new NuGet package.

> SPEC ONLY. This document contains no production code changes. Code in this file is shape, not final code.

> **Standing decisions (Ben).** The app is not live: clean-slate data, no data migration (schema migrations are fine; this spec needs none). No roles yet (#145). Another organization's data returns `PermissionDenied`. A caller that cannot be mapped or linked fails closed. Business logic lives in the BLL (API -> BLL -> Repo). No .NET type name ends in `Context` unless it is EF. No `FindAsync` on tenant tables. Each provider package keeps its own copy of the JWT plumbing in v1 (#157 extracts it, not this issue). Configuration uses package config keys; there is no registry authority field.

---

## 1. Problem

One API instance accepts tokens from one provider. `Program.cs` picks it with `MicroZen:Provider`:

```csharp
// core/csharp/MicroZen.Api/Program.cs
// One identity provider per API instance. Add a case here for each new provider package.
var authProvider = builder.Configuration["MicroZen:Provider"] ?? "cognito";
switch (authProvider.ToLowerInvariant())
{
	case "cognito":
		builder.Services.AddMicroZenCognito(policies, OAuth2GrantType.AuthorizationCodeWithPKCE);
		break;
	case "supabase": ...
	case "auth0": ...
	case "google": ...
	default:
		throw new InvalidOperationException($"MicroZen:Provider '{authProvider}' is not supported. Use 'cognito', 'supabase', 'auth0' or 'google'.");
}
```

Two providers cannot both validate tokens, for three concrete reasons in the code:

1. Core registers one scheme named `Bearer`, and every package adds its JWT handler under that name:

```csharp
// core/csharp/MicroZen.Core/Initialization.cs
JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.Clear();
var builder = services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme);
provider.AddAuthentication(builder, services, grantTypes);
```

```csharp
// core/csharp/MicroZen.Auth.Cognito/Flows/AuthorizationCode.cs (Google, Entra, Supabase are the same shape)
builder.AddJwtBearer(options => LazyBearer.Configure(options, oAuth2State, machineToken: false, _ => []));
```

`AddJwtBearer(configure)` means scheme `"Bearer"`. A second call throws "Scheme already exists: Bearer" at startup. Auth0 and Supabase also hard-code the name when they configure or validate options:

```csharp
// MicroZen.Auth.Auth0/Flows/Auth0Bearer.cs
builder.AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, _ => { });
services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<...>(...);
// MicroZen.Auth.Supabase/Flows/SupabaseBearer.cs
services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Validate(...).ValidateOnStart();
```

2. `AddMicroZenAuth` is not safe to call twice. It calls `AddMicroZenCore()` each time. That registers the authority gRPC client twice, and `AddCallCredentials` then adds the `X-API-Key` metadata twice per call. It also re-registers the scope handler and rebuilds the default policy.

3. Four packages get the polled state through a throwaway container:

```csharp
// MicroZen.Auth.Cognito/Flows/AuthorizationCode.cs
var oAuth2State = services.BuildServiceProvider().GetRequiredService<MicroZenOAuth2State>();
```

Each `BuildServiceProvider()` creates its own `MicroZenOAuth2State` singleton, and each one starts its own 5-minute poll timer against the MicroZen authority. With N providers that is N pollers and N copies of the allowed-client list. (Auth0 already resolves the state through the host container; Cognito, Google, Entra and Supabase do not.)

Hosting more than one provider also needs: a way to choose the scheme per request, a config shape, an issuer-to-provider answer for the identity resolver (#154 left a seam for this), the Entra package wired into the host, and tests.

### 1.1 Facts read from the code (origin/main @ 953186b)

1. **Allowed clients are already provider-filtered.** `MicroZenOAuth2State` holds the credentials of every provider. Each package filters on the `Provider` enum: Cognito `Provider.Aws` (`LazyBearer.CurrentPools`), Entra `Provider.Azure`, Google `Provider.Google`, Supabase `Provider.Supabase`, Auth0 `Provider.Auth0`. So the shared poll needs no change, only one instance of it. `CognitoProviderFilterTests` proves a non-AWS client does not create a pool.
2. **Each package fully validates its own tokens** (signature, lifetime, issuer, and per package audience or allowed client, token kind, scope shaping). Key lookup is by the token's own `iss`, per package:
   - Cognito: `IssuerValidator` and `IssuerSigningKeyResolver` accept only pools in the state (`PoolFor(issuer)`). Issuer shape `https://cognito-idp.{region}.amazonaws.com/{poolId}`. No `ValidAlgorithms` is set (existing; see section 8, item 7).
   - Supabase: `ValidIssuers = config.Issuers` (normalized: no trailing slash), keys from `{issuer}/.well-known/jwks.json` only when the issuer is in the list. `ValidAlgorithms` RS256 and ES256.
   - Entra: `EntraOptions.Match(issuer)` returns the exact tenant and version, else null. Both v1 (`https://sts.windows.net/{tid}/`) and v2 (`{instance}/{tid}/v2.0`) issuers. `ValidAlgorithms` RS256. Audience validated.
   - Auth0: one `ValidIssuer = https://{Domain}/` (trailing slash is part of it). RS256 only. Audience validated.
   - Google: `IssuerValidator` accepts `https://accounts.google.com` and `accounts.google.com`. RS256 only. Audience replaced by the allowed-client check.
3. **Policies.** The default policy has no scheme list, so it authenticates with the default scheme:

```csharp
// MicroZen.Core/Authorization/ScopeAuthorization.cs
options.DefaultPolicy = new AuthorizationPolicyBuilder()
	.RequireAuthenticatedUser()
	.AddRequirements(new ScopeRequirement(scopes))
	.Build()
```

The API-key policy names its scheme explicitly (`AddAuthenticationSchemes([APIKeyIdentity.Scheme])`), and `APIKeyAuthenticationHandler` reads only `X-API-Key`. They do not interact with JWT schemes. 4. **The identity resolver has a single-provider seam.** It reads the provider from host config and `#154` said #158 changes one place:

```csharp
// MicroZen.Api/Security/Identity/CallerIdentityResolver.cs
_linkedProvider = configuration[ProviderConfigKey]?.ToLowerInvariant() switch
{
	"auth0" => Provider.Auth0,
	"google" => Provider.Google,
	_ => null
};
...
// The one place #158 (several providers on one host) changes: provider becomes a function of the issuer.
private Provider? ProviderOf() => _linkedProvider;
```

The Guid path runs first (`MicroZen:UserIdClaims`, default `sub` then NameIdentifier; an Entra host sets `["oid","sub"]`). Only a non-Guid caller on a linkable provider (Auth0, Google) reaches the link lookup, keyed by `(Provider, Issuer, Subject)`. 5. **Entra is not hosted.** `Program.cs` has no `entra` case. The package takes `MicroZen:Entra:Tenants` and `:Audiences` (required) and is wired for one flow kind per host. The host passes only `AuthorizationCodeWithPKCE`, which is the user path. 6. **Test harness.** `JwtTestHost.StartAsync(provider, authority, registrations, config, grantTypes)` hosts exactly one `IAuthProviderUnderTest` and one `FakeOidcAuthority`. It registers with `provider.AddAuthentication(builder, services, grantTypes)` on a `Bearer` default and sets `o.BackchannelHttpHandler = authority.Handler` for all `JwtBearerOptions`. `FakeOidcAuthority` answers only URLs under its own `Issuer`. `MicroZenApiFactory` replaces the whole auth setup with `TestAuthHandler`, so `ProviderSwitchTests` prove registration and startup only. 7. **Scope handler.** `ScopeHandler` skips the scope check when `token_use == "id"`. Each package decides whether a token may carry that claim (Auth0 rejects any token that has it, Entra removes and sets `access`, Google sets `id` on purpose, Cognito honors its own).

---

## 2. Proposed design (summary)

```
Authorization: Bearer <jwt>
        |
        v
 policy scheme "Bearer"  (ForwardDefaultSelector)
   peek: header shape, size, 3 segments, payload JSON, single top-level "iss" string
   IssuerRouter: which provider matcher owns this iss? exactly one?
        |-- exactly one --> scheme "Bearer:<provider>"  (full validation by that package)
        '-- none / many / malformed --> scheme "Bearer:unrouted" (always rejects, 401)
```

Rules that hold the design together:

- **The peek only routes.** It never grants anything. Whatever scheme it picks does the full validation with its own keys. A wrong or malicious peek can at worst send a token to a scheme that rejects it.
- **One entry per provider kind.** `MicroZen:Providers` lists provider names (`cognito`, `supabase`, `entra`, `auth0`, `google`), each at most once. Several Entra tenants, Cognito pools or Supabase projects are the package's own business (they already are). So "two providers share an issuer" cannot be configured within a kind.
- **Cross-kind issuer overlap is rejected at startup**, and checked again per request (two matches fail closed).
- **A single provider keeps today's exact wiring** (scheme `Bearer`, no policy scheme, no router lookup). The policy scheme exists only when two or more providers are configured.

### 2.1 Config shape

```
MicroZen:Providers:0 = cognito
MicroZen:Providers:1 = auth0
# or, in one environment variable (docker-compose, .env):
MicroZen__Providers = cognito,auth0
```

Rules (all failures are startup errors with the key name in the message):

1. Names are matched case-insensitively against the five supported names. Unknown name: `InvalidOperationException("MicroZen:Providers entry 'okta' is not supported. Use 'cognito', 'supabase', 'entra', 'auth0' or 'google'.")`.
2. A name listed twice: startup error. (Duplicates would register one scheme twice.)
3. `MicroZen:Providers` set (at least one non-blank entry, from the list form or the comma form) **and** `MicroZen:Provider` set: startup error ("Set MicroZen:Providers or MicroZen:Provider, not both."). Q1 asks Ben about this.
4. `MicroZen:Providers` absent, empty, or blank: fall back to the single `MicroZen:Provider` value, default `cognito`, exactly as today. The existing error text for an unknown single value stays word for word, except that the list of supported values gains `entra` (section 10 notes the one test string that changes; Q5).
5. A list with one entry behaves as the single provider (no policy scheme).
6. The grant type passed to every package stays `OAuth2GrantType.AuthorizationCodeWithPKCE` (user tokens), as today.
7. Each package keeps reading its own section: `MicroZen:Supabase`, `MicroZen:Entra`, `Auth0`. Cognito and Google need no section. Nothing new is added to the registry.

### 2.2 Names

| Thing                      | Name                                                                                 |
| -------------------------- | ------------------------------------------------------------------------------------ |
| Default scheme (>= 2 prov) | `Bearer` (policy scheme; the HTTP header word is unchanged)                          |
| Provider scheme            | `Bearer:cognito`, `Bearer:supabase`, `Bearer:entra`, `Bearer:auth0`, `Bearer:google` |
| Reject scheme              | `Bearer:unrouted`                                                                    |
| Single provider            | `Bearer` (the package's own JWT scheme, as today)                                    |

`Bearer` as the default name keeps `AddAuthentication(JwtBearerDefaults.AuthenticationScheme)`, the swagger definition, the harness, and every test that says `"Bearer"` valid. Constants live in Core (`MicroZenSchemes`).

---

## 3. Core changes

### 3.1 `IMicroZenAuthProvider`

Add a scheme argument and an issuer matcher. The old 3-argument method stays as a default interface method, so the harness and every package test that calls it keep compiling unchanged.

```csharp
public interface IMicroZenAuthProvider
{
	string Name { get; }

	// NEW: scheme is where the package registers its JWT handler and names its options.
	void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes, string scheme);

	// Existing signature kept: single-provider path, scheme "Bearer".
	void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes) =>
		AddAuthentication(builder, services, grantTypes, JwtBearerDefaults.AuthenticationScheme);

	// NEW: reads the package's own configuration once at startup (so a bad config fails then)
	// and returns the issuer test used ONLY to route a token to this provider's scheme.
	IIssuerMatcher CreateIssuerMatcher(IConfiguration configuration);
}

public interface IIssuerMatcher
{
	/// <summary>True when this provider could validate a token with this (unvalidated) iss.</summary>
	bool Matches(string issuer);

	/// <summary>Issuers known at startup (empty when the set is dynamic, as for Cognito). Used only for the overlap check.</summary>
	IReadOnlyCollection<string> ExactIssuers { get; }
}
```

The interface lives in the package that is not yet published (#156), so the signature change is free now and costs a breaking change later. Do this before #156.

Per package matcher (reading the same config the scheme reads):

| Package  | `Matches(iss)`                                                                                                                                                                                                                                                                            | `ExactIssuers`                         |
| -------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------- |
| Cognito  | `iss` starts with `https://cognito-idp.`, and the part before the first `/` after it ends with `.amazonaws.com` (same shape as `LazyBearer.IssuerOf`). Pool membership is NOT checked here: pools come from the polled state and the scheme rejects an unknown pool before any key fetch. | empty                                  |
| Supabase | ordinal member of `SupabaseOptions.Validated().Issuers`                                                                                                                                                                                                                                   | those issuers                          |
| Entra    | `EntraOptions.From(config).Match(iss) is not null` (tenants x accepted versions, exact)                                                                                                                                                                                                   | every tenant x accepted version issuer |
| Auth0    | ordinal equal to `Auth0Options.Issuer` after the same normalizer the scheme uses                                                                                                                                                                                                          | that one issuer                        |
| Google   | ordinal member of `GoogleBearer.Issuers`                                                                                                                                                                                                                                                  | both spellings                         |

Matching is ordinal and exact. No `StartsWith` on a tenant or domain, no case folding of the path, no trailing-slash tolerance (the scheme itself is exact, so a looser router would only produce rejects later).

### 3.2 New registration entry point

`AddMicroZenAuth(IReadOnlyList<IMicroZenAuthProvider>, policies, grantTypes)` next to the existing method (which stays for consumer services):

```csharp
public static void AddMicroZenAuth(this IServiceCollection services,
	IReadOnlyList<IMicroZenAuthProvider> providers,
	Dictionary<string, AuthorizationPolicy>? policies = null,
	params OAuth2GrantType[] grantTypes)
{
	services.AddMicroZenCore();                         // once
	JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.Clear();
	var builder = services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme);

	if (providers.Count == 1)                           // today's wiring, unchanged
		providers[0].AddAuthentication(builder, services, grantTypes);
	else
	{
		foreach (var p in providers)
			p.AddAuthentication(builder, services, grantTypes, MicroZenSchemes.For(p.Name));
		MicroZenSchemes.AddPolicyScheme(builder, ...);  // 3.3
	}
	services.AddSingleton<IProviderRouter>(...);        // 3.3, also for one provider
	// scope policy + named policies exactly once, as today
}
```

The existing single-provider overload `AddMicroZenAuth(IMicroZenAuthProvider, ...)` becomes a call to this one with a one-element list, so there is one code path. `AddMicroZenCognito(...)` etc. are untouched.

`AddMicroZenCore()` is called once, which also removes the doubled `X-API-Key` metadata. (The existing public `AddMicroZenCore()` is not made idempotent in this issue; the new entry point just never calls it twice. A test pins the header count: 9.2 test 14.)

### 3.3 Router, policy scheme, reject scheme

```csharp
public interface IProviderRouter
{
	/// <summary>The provider name for an issuer, or null when none or more than one matches.</summary>
	string? ProviderNameFor(string issuer);
}
```

- **One provider:** the router answers that provider's name for any non-empty issuer. This is exactly today's behavior (the provider is a fact of host config, not of the claim), which keeps every existing test that feeds arbitrary `iss` values green.
- **Two or more:** it runs each `IIssuerMatcher`. Exactly one match returns that name; zero or several return null.
- **Startup overlap check** (two or more providers): for each provider's `ExactIssuers`, every other provider's matcher must answer false. A hit is a startup error naming both providers and the issuer. This catches a Supabase custom-domain issuer that looks like a Cognito pool, and so on.

The policy scheme:

```csharp
builder.AddPolicyScheme(JwtBearerDefaults.AuthenticationScheme, displayName: null, o =>
{
	o.ForwardDefaultSelector = ctx => IssuerPeek.Route(ctx, router);  // "Bearer:<name>" or "Bearer:unrouted"
});
builder.AddScheme<AuthenticationSchemeOptions, UnroutedTokenHandler>(MicroZenSchemes.Unrouted, _ => { });
```

`ForwardDefaultSelector` is used for authenticate and challenge/forbid, so a 401 challenge is produced by the chosen scheme. The selector runs several times per request (authentication middleware, the authorization policy evaluator, challenge). The result is cached in `HttpContext.Items` under a Core-private key so the token is parsed once.

**Peek rules (`IssuerPeek`, Core, internal, unit-tested):**

1. Read `Authorization`. Not exactly one header value, or it does not start with `Bearer ` (ordinal-ignore-case, as `JwtBearerHandler` does): no token. Route to `Bearer:unrouted`, which answers `NoResult` (see below). An anonymous request then behaves as it does today.
2. Trim; empty token: no token.
3. Length over `MaxPeekTokenLength` (16 384 characters, a constant): unrouted (reject). Kestrel's default total header limit is 32 KiB, so this only trims what Kestrel would let through.
4. Exactly three `.`-separated, non-empty segments. Five segments (JWE) or any other count: unrouted.
5. Decode only the second segment with Base64Url (strict; invalid characters or padding: unrouted). Never decode or parse the header or signature.
6. Scan the payload with `Utf8JsonReader` (no `JsonDocument`, no allocation of the whole object): top-level object only; find property `iss`; require it to be a JSON string, non-empty, at most 512 characters; **a second top-level `iss` is a reject** (stops a parser difference between this peek and the real validator). Nested `iss` properties are ignored. Any JSON error: unrouted.
7. `router.ProviderNameFor(iss)`: a name routes to `Bearer:<name>`; null routes to unrouted.
8. No exceptions escape the selector: every failure is "unrouted".

**`UnroutedTokenHandler`** (Core, internal): `HandleAuthenticateAsync` returns `NoResult` when the request has no bearer token, and `Fail("The token issuer is not accepted by this API.")` when it has one. `HandleChallengeAsync` sets 401 with `WWW-Authenticate: Bearer` (adding `error="invalid_token"` when a token was present). That matches what `JwtBearerHandler` produces today for "no token" and "bad token": same status, same scheme word. The response body is empty, as today. It logs at `Debug` with the first 100 characters of the issuer as a structured parameter, never the token.

Because an unroutable token never reaches a provider scheme, it triggers no JWKS or discovery request and no allowed-client lookup.

### 3.4 One shared poll (`MicroZenOAuth2State`)

Replace `services.BuildServiceProvider().GetRequiredService<MicroZenOAuth2State>()` in Cognito, Google, Entra and Supabase with the Auth0 pattern: register the JWT scheme with a no-op configure and set it up through `services.AddOptions<JwtBearerOptions>(scheme).Configure<MicroZenOAuth2State, ...>(...)`, so the state comes from the host container. Core adds a small hosted service that resolves `MicroZenOAuth2State` at host start. Without it the singleton would only be created on the first token validation, and the 5-second first poll would start at the first request instead of at boot (every first-minute token would be denied, fail closed but a visible regression).

Entra and Supabase also read `IConfiguration` at registration to fail startup on bad config. They keep that: read the config eagerly through `builder`-time `IConfiguration` for validation, but build the validated options once and capture them (the matcher in 3.1 reuses the same parse).

This is its own code PR (PR 2) and is behavior-neutral for a single provider.

---

## 4. Per-package migration

Same mechanical change in all five, one PR (PR 1):

| Package  | Change                                                                                                                                                  |
| -------- | ------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Cognito  | `AddAuthorizationCodeJwtBearer`, `AddClientCredentialsJwtBearer`, `AddDeviceAuthorizationJwtBearer` take `scheme`; `builder.AddJwtBearer(scheme, ...)`. |
| Entra    | Same two extension methods (`AuthorizationCode`, `ClientCredentials`).                                                                                  |
| Google   | `AddAuthorizationCodeJwtBearer` (the device flow shares it).                                                                                            |
| Supabase | `AddSupabaseJwtBearer`: `AddJwtBearer(scheme, ...)`, and `AddOptions<JwtBearerOptions>(scheme)` for the `ValidateOnStart` check.                        |
| Auth0    | `Auth0Bearer.Add`: both `AddJwtBearer(scheme, ...)` and `AddOptions<JwtBearerOptions>(scheme)`.                                                         |

Each package's own `AddMicroZenX(...)` extension still calls Core with scheme `Bearer`, so consumer services see no change. Each package's existing tests stay green without edits: they call the 3-argument method. PR 1 adds, per package, one test that registers the package under `Bearer:test` and validates one good and one bad token through it. The matcher (3.1) is PR 3.

Provider-specific notes:

- **Cognito.** Its `managers` dictionary and pool lookup are per-scheme-instance already (`Configure` creates them), so two scheme instances cannot share state. Nothing else changes.
- **Supabase.** `MapInboundClaims = false` is per `JwtBearerOptions`, so it holds per scheme. `ImpliedScope` adds `api/read` only when the token has no `scope` claim; this is why a Supabase token passes the scope policy and stays unchanged.
- **Entra.** User tokens only on the host (grant `AuthorizationCodeWithPKCE`). `TokenKind.TryApply` sets `scope` from `scp`/`roles` and `token_use=access`. A host that runs Entra with other providers must put `oid` first in `MicroZen:UserIdClaims` (section 8, item 4).
- **Auth0.** The package reads one `Auth0:Domain`. Two Auth0 tenants on one host are not supported (Q6).
- **Google.** `ExactIssuers` returns both issuer spellings. The resolver already stores one (`https://accounts.google.com`).

---

## 5. `MicroZen.Api`

### 5.1 `Program.cs`

Replace the switch with a lookup from name to provider instance, and one Core call:

```csharp
// shape
var names = HostProviders.Read(builder.Configuration);   // 2.1 rules; throws InvalidOperationException
var providers = names.Select(HostProviders.Create).ToList();
builder.Services.AddMicroZenAuth(providers, policies, OAuth2GrantType.AuthorizationCodeWithPKCE);
```

`HostProviders` (new, `MicroZen.Api/Security/Hosting/HostProviders.cs`) holds the name list, `Read`, and the five `new XAuthProvider()` constructors. It is pure configuration parsing, so it is unit-tested without a host. Adding an Okta provider (#155) later is one entry.

`MicroZen.Api.csproj` gains a `ProjectReference` to `MicroZen.Auth.Entra`. The `X-API-Key` scheme, `APIKeyHandler`, and the two `AddAuthentication()` calls stay in `Program.cs` unchanged. Order matters only in that `AddMicroZenAuth` sets the default scheme first; the later parameterless `AddAuthentication()` does not reset it (as today).

### 5.2 Identity resolver

`CallerIdentityResolver` gets an optional `IProviderRouter`. In `ExternalIdentityOf`:

```csharp
// shape: the one place #154 left for #158
private Provider? ProviderOf(string issuer) =>
	_router is { } r
		? ProviderFromName(r.ProviderNameFor(issuer))     // validated iss -> provider
		: _linkedProvider;                                // no router (unit tests): MicroZen:Provider as today
```

`ProviderFromName` maps `"auth0"` to `Provider.Auth0` and `"google"` to `Provider.Google`; every other name, and null, returns null (Guid-or-fail-closed, as for Cognito, Supabase and Entra today). The issuer here is the `iss` of an already validated principal, so no unvalidated data feeds the link key. When the router returns null (ambiguous or unknown) the caller is unmappable and gets `PermissionDenied`, the same fail-closed outcome as any other unmappable caller.

The resolver is constructed with DI (`[ActivatorUtilitiesConstructor]` already); the router is registered by Core, so the constructor takes `IProviderRouter?`. Unit tests that build the resolver with only config keep their behavior.

The Guid path (`MicroZen:UserIdClaims`, first present claim decides) is unchanged and is global, not per provider. See section 8, item 4 for the host recipe and the trust consequence.

### 5.3 `MicroZenApiFactory`

Unchanged. It replaces the whole authentication setup, so `ProviderSwitchTests` still prove registration and startup only. Token behavior is tested through the harness (section 7).

---

## 6. Interaction with the other schemes and policies

| Piece                        | Effect                                                                                                                                                                                                                                                                                                                                            |
| ---------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `APIKey` scheme and policy   | None. Explicit scheme, own header. A request with only `X-API-Key` and no `Authorization` routes the default scheme to `unrouted`, which returns `NoResult`; the API-key policy authenticates through its own scheme. A request with both: the bearer is evaluated by the default scheme only on endpoints that use the default policy, as today. |
| Default scope policy         | Unchanged. It authenticates with `Bearer`, which now forwards. The principal it sees comes from the chosen package's scheme, with that package's `scope` and `token_use` shaping.                                                                                                                                                                 |
| `UseMicroZenAuth()`          | Unchanged (`UseAuthentication()` then `UseAuthorization()`).                                                                                                                                                                                                                                                                                      |
| Swagger `Bearer` definition  | Unchanged (a documentation name).                                                                                                                                                                                                                                                                                                                 |
| Allowed clients / state poll | One state, one poll (3.4). Every package already filters on its `Provider` value.                                                                                                                                                                                                                                                                 |
| gRPC health and reflection   | Unauthenticated endpoints; the default-scheme authentication runs on them and returns no result without a token.                                                                                                                                                                                                                                  |

---

## 7. Security

### 7.1 Why routing cannot grant access

The peek reads an unvalidated claim. The chosen scheme then verifies the signature with keys that scheme itself fetches for that same issuer, checks the issuer against its own allow-list, and applies its own audience or client rules. Consequences:

- **A forged `iss`.** A token signed by provider A that claims provider B's issuer is routed to B. B fetches B's keys, so the signature fails and the response is 401. If the forger claims A's issuer, A validates it normally; it is just a valid A token.
- **Token confusion between providers.** A token is only ever evaluated by one scheme, and that scheme accepts only its own issuer set. The matcher sets are disjoint by the startup check, so one token cannot satisfy two providers. Cognito's pool set is dynamic and cannot be checked at startup; its prefix match cannot overlap an exact issuer of another provider once the startup check passes, and a runtime two-way match fails closed.
- **Audience reuse.** Entra and Auth0 validate `aud` against their configured values. Supabase validates `authenticated`. Cognito and Google validate the client against the provider-filtered registry. A client id registered for provider X does not authorize a token of provider Y (test 9.2 #9).
- **One provider's key accepted for another's issuer.** Not possible: each package's key resolver is keyed by issuer within its own set (Cognito `PoolFor`, Supabase `config.Issuers`, Entra `Match`, fixed Auth0 and Google authorities).
- **Algorithms and rotation.** Each package keeps its own `ValidAlgorithms` and its own `ConfigurationManager` with its own refresh. One provider's rotation or outage does not touch another's keys (test 9.2 #12).
- **Header and payload tricks.** Duplicate `iss`, non-string `iss`, empty `iss`, JWE (five segments), `alg: none`, oversized tokens, non-base64 payloads and multiple `Authorization` values all end in `unrouted` or in the chosen scheme's own rejection, and none of them fetches keys.

### 7.2 DoS and cost

- The peek is bounded: at most 16 384 characters read, one base64 decode of one segment, one forward-only JSON scan, no allocation per property. Kestrel's header limit already caps the input.
- An unknown or malformed issuer never reaches a provider, so an attacker cannot make the host fetch discovery or JWKS documents by varying `iss`. A forged `iss` that matches a real provider triggers that provider's existing cached, rate-limited key refresh (`RefreshInterval`), as today.
- `unrouted` logs at `Debug` only, with a truncated issuer, so a flood of bad tokens does not flood logs.
- One poll against the MicroZen authority, not N (3.4).

### 7.3 Fail closed

- Empty allowed-client state: every package already denies. Unchanged.
- Zero or two matches, malformed token, startup config error: 401 or no startup. There is no fallback to "try every provider" and no default provider for an unroutable token.
- A provider listed but misconfigured stops the host from starting; it is not skipped.

### 7.4 What does not change

Per-organization authorization (`ITenantAccessService`), `PermissionDenied` for other organizations' data, link provisioning, and the API-key checks are untouched.

---

## 8. Identity and trust model with several providers

1. **Linkable providers** (Auth0, Google): the link key is `(Provider, Issuer, Subject)`. `Provider` now comes from the validated issuer through the router, so an Auth0 user and a Google user with the same `sub` string are two different links.
2. **Guid providers** (Cognito, Supabase, Entra via `oid`): the user id is the Guid claim itself.
3. **Order:** the Guid path first, then the link, then fail closed. Unchanged.
4. **Host recipe for Entra with others:** set `MicroZen:UserIdClaims` to `["oid","sub"]`. An Entra token has `oid` (a Guid); a Cognito or Supabase token has no `oid` and falls to `sub`; an Auth0 or Google token has neither as a Guid and goes to the link. Per-provider claim lists are not added (Q4).
5. **Trust widening (existing model, larger blast radius).** The Guid path trusts any Guid a validated token carries as the MicroZen user id, with no provider qualifier. With one provider the operator trusts one issuer set. With several, the weakest listed provider decides: whoever can mint a validly signed token at any listed provider (an Entra tenant admin, a Supabase project with a token hook, or an owner of a registered Cognito user pool) can name any existing user's Guid. The registry-driven pools and clients make this wider: a registered Cognito pool or Google client is allowed by data, not by host config. This exists for a single Cognito host today. This spec does not change it, and says so in the docs. Q3 recommends a follow-up issue to qualify the Guid path by provider.
6. **Scope exemption.** `token_use=id` skips the scope check. A token reaches that check only after its own package ran, so a token cannot import another provider's exemption. The existing Supabase gap (it does not strip a `token_use` claim, so a custom hook that sets `token_use=id` would skip the scope check) exists for a single Supabase host and is unchanged; it goes in the follow-up issue in Q3.
7. **Cognito `ValidAlgorithms`.** Cognito sets none (RSA keys only, so an HS256 token cannot verify). Existing; listed in the follow-up issue.

---

## 9. Test plan

All new integration tests use the real packages with `FakeOidcAuthority` per provider and the real default scope policy. Existing test classes are not edited except where listed.

### 9.1 Harness changes (PR 4, test project only)

- `JwtTestHost.StartAsync(IEnumerable<ProviderHost>, registrations, config, grantTypes)`. `ProviderHost` is `(IAuthProviderUnderTest Provider, FakeOidcAuthority Authority)`. It registers through the real Core entry point (`AddMicroZenAuth(providers, ...)`), not by hand, so the policy scheme, router and state are the real ones.
- `IAuthProviderUnderTest` gains `IMicroZenAuthProvider Real { get; }` (each implementation returns `new XAuthProvider()`).
- A `CompositeAuthorityHandler` sends each backchannel request to the `FakeOidcAuthority` whose `Issuer` is a prefix of the URL (404 if none). It counts requests that matched no authority (should stay 0 in the routing tests).
- The existing single-provider overload keeps its behavior and its tests.
- Entra needs two authorities (v1 and v2 per tenant) as `EntraJwtIntegrationTests` already does; the Entra provider-under-test exposes them.

### 9.2 Integration tests (`MicroZen.Api.Test/Integration/MultiProviderHostTests.cs`)

Hosts used: Cognito + Auth0; Supabase + Google + Entra; all five.

1. Each provider's valid user token returns 200 on `/protected`, in one host (theory over provider pairs and the five-provider host).
2. No `Authorization` header: 401 with `WWW-Authenticate` starting `Bearer`; same status and header word as the single-provider host.
3. Unknown issuer (valid JWT shape, signed with some key): 401, and **zero** requests reached any authority (no discovery, no JWKS).
4. Malformed tokens, each 401 and zero authority requests: not three segments, five segments, empty segments, non-base64 payload, payload not JSON, payload an array, `iss` missing, `iss` a number, `iss` an empty string, `iss` over 512 chars, duplicate top-level `iss` (`{"iss":"A","iss":"B"}`), `alg: none`, 20 000-character token, two `Authorization` header values.
5. Token signed with provider A's key but `iss` of provider B: 401. Authority B was asked for keys, authority A was not.
6. Same as 5 for every ordered pair in the five-provider host (theory).
7. Token with `iss` A and valid A signature but wrong audience (Auth0, Entra): 401.
8. A token with a Supabase-shaped `iss` and a Cognito-shaped body (`token_use`, `client_id`): 401; it is not accepted by Cognito.
9. A client id registered under provider X only: a token of provider Y carrying that client id is 401 (Cognito `client_id`, Auth0 `azp`, Google `aud`).
10. `token_use: id` in an Auth0 token (Auth0 rejects the claim): 401. An Entra token with a forged `scope` and `token_use`: stripped and rebuilt, so the scope check still applies.
11. Cognito pool removed from the registry (`host.Publish(...)`): its tokens 401 on the next call while the other provider's tokens still pass.
12. Authority A answers 404 for JWKS: provider A's tokens 401; provider B's tokens 200. Rotate B's key: B recovers on the unknown-`kid` refresh, A is unaffected.
13. Ambiguity: a host built with two matchers that both claim an issuer is rejected at startup (unit); a runtime two-match returns `unrouted` (router unit test).
14. Core entry point: the authority gRPC client adds `X-API-Key` once per call in a two-provider host (a `DelegatingHandler` counts the header).
15. Resolver end to end through `/whoami-linked`: Auth0 token and Google token with the same `sub` produce two different users; a Cognito Guid `sub` returns that Guid; an Entra token returns `oid` with `MicroZen:UserIdClaims = ["oid","sub"]`; a Supabase token returns its Guid.
16. Real `Program` (`MicroZenApiFactory`, no token behavior): `MicroZen:Providers:0=cognito`, `:1=auth0` plus the Auth0 keys starts and `GET /api/v1/client/1` is 401. A request with a valid `X-API-Key` on an API-key endpoint still succeeds (existing `APIKeyAuthenticationTests`, unchanged and run against a host with two providers listed).

### 9.3 Unit tests

- `HostProvidersTests`: absent key falls back to `MicroZen:Provider` and to `cognito`; list form; comma form; blank; case-insensitive; unknown name (message text); duplicate; both settings set; list of one equals single; `entra` accepted.
- `IssuerPeekTests`: every rule 1 to 8 of 3.3 with a table of inputs, including the exact boundary lengths (16 384 and 16 385; issuer 512 and 513).
- `IssuerRouterTests`: one provider answers its name for any issuer; two providers by exact and by Cognito shape; zero and two matches return null; startup overlap detection with a Supabase issuer that matches Cognito's shape.
- One matcher test class per package (`CognitoIssuerMatcherTests`, ...): matches its own issuers (both Entra versions, both Google spellings, Auth0 trailing slash), refuses lookalikes (case change, trailing slash, extra path, other tenant, `http`), and `ExactIssuers` is what the scheme accepts.
- `CallerIdentityResolverTests` additions: router maps the validated `iss` to Auth0 or Google; null router answer returns `null` (unmappable); no router keeps the config behavior.
- `UnroutedTokenHandlerTests`: no token is `NoResult`; token is `Fail`; challenge is 401 with the `Bearer` header.

### 9.4 Prove the tests are meaningful (done in each PR, results in the PR body)

For each, make the change in a scratch copy, run the named test, see it fail, restore, see it pass:

| Break                                                                            | Test that must fail                               |
| -------------------------------------------------------------------------------- | ------------------------------------------------- |
| Selector always returns the first provider's scheme                              | 9.2 #1, #5                                        |
| Unknown or malformed issuer forwards to the first provider instead of `unrouted` | 9.2 #3, #4 (authority request count)              |
| Router returns the first match when two match                                    | router unit test (two match)                      |
| Peek takes the last `iss` instead of rejecting duplicates                        | 9.2 #4 (duplicate `iss`)                          |
| Drop the token length check                                                      | `IssuerPeekTests` boundary, 9.2 #4 (20 000 chars) |
| Remove the startup overlap check                                                 | router unit test                                  |
| Resolver ignores the router and uses `MicroZen:Provider`                         | 9.2 #15 (Auth0 vs Google `sub`)                   |
| Core registers `AddMicroZenCore()` per provider                                  | 9.2 #14                                           |
| A provider registers under `Bearer` instead of its scheme                        | the two-provider host fails to start (9.2 #1)     |

### 9.5 Gate for every PR

`dotnet build` and `dotnet test` of the solution (the repo's own commands from `tech.md`), `dotnet format --verify-no-changes`, and `npx nx format:check`. Existing tests pass unchanged except the string noted in section 10. Build and test need a clean checkout (the CI workflow is authoritative where a local scratch clone cannot compile).

---

## 10. Work split (implementable code PRs, in order)

Each PR is green on its own and says `Part of #158`; the last says `Resolves #158`. PRs 1 to 3 change no runtime behavior of the API as deployed.

| PR  | Title (conventional)                                                             | Contents                                                                                                                                                                                                                                                                                           | Behavior change                                   |
| --- | -------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------- |
| 1   | `refactor(auth): let each provider package register under a named scheme (#158)` | `IMicroZenAuthProvider` gets the 4-argument method plus the default 3-argument one. Five packages thread `scheme` into `AddJwtBearer` and named options. One test per package under a non-default scheme. No `Program.cs` edit.                                                                    | None                                              |
| 2   | `refactor(core): share one MicroZenOAuth2State across providers (#158)`          | Cognito, Google, Entra, Supabase resolve the state from the host container (Auth0 pattern). Core hosted service starts the poll at boot. Test: a host with the packages registered builds exactly one state; the poll starts at host start.                                                        | None                                              |
| 3   | `feat(auth): add issuer matchers to the provider packages (#158)`                | `IIssuerMatcher` and `CreateIssuerMatcher` in Core and the five packages, plus per-package matcher tests. Nothing calls them yet.                                                                                                                                                                  | None                                              |
| 4   | `feat(core): route tokens to provider schemes by issuer (#158)`                  | `MicroZenSchemes`, `IssuerPeek`, `IProviderRouter`, `UnroutedTokenHandler`, `AddMicroZenAuth(IReadOnlyList<...>)` (single provider takes today's path), harness (9.1), all of 9.2 tests 1 to 14, `IssuerPeekTests`, `IssuerRouterTests`, `UnroutedTokenHandlerTests`. Not wired into `Program.cs`. | None                                              |
| 5   | `feat(api): host several identity providers with MicroZen:Providers (#158)`      | `HostProviders`, `Program.cs` uses it, the `MicroZen.Auth.Entra` project reference, resolver `ProviderOf(issuer)` with the router, `HostProvidersTests`, 9.2 tests 15 and 16, `ProviderSwitchTests` additions, docs (section 11). `Resolves #158`.                                                 | Yes (new config); `MicroZen:Provider` still works |

Notes:

- PR 1 and PR 2 touch the same `Flows/*Bearer` and `AuthorizationCode` files; PR 3 adds files. Keep them separate so each diff is mechanical.
- The one existing test string that changes is the unknown-provider message in `ProviderSwitchTests.UnknownProvider_FailsToStart` (`Use 'cognito', 'supabase', 'auth0' or 'google'.` becomes the five-name list). Edit it in PR 5 with the message change, and show it in the PR body.
- Dependencies on other specs: `identity-link` (4.3) left `ProviderOf(issuer)` for this issue; PR 5 fills it and the link table does not change. **#157** (shared plumbing) edits the same `*Bearer.cs` files: if it lands first, PR 1 rebases onto it and the extracted helper takes the `scheme` argument; if this lands first, #157 must keep the `scheme` parameter and the `CreateIssuerMatcher` contract. **#156** (NuGet publish) must come after PR 1 and PR 3 because the interface changes. **#155** (Okta) then adds one matcher, one `HostProviders` entry and one resolver mapping. No overlap with #145.
- `ecosystem.md` is kept in both repositories (MicroZen and MicroZen.Web). PR 5 edits the copy in this repo; the MicroZen.Web copy needs the same two sentences in a separate MicroZen.Web PR.

---

## 11. Documentation changes (in PR 5)

- `.kiro/steering/ecosystem.md`: lines "The Entra package is for consumer services and is not wired into the API host. A host that accepts several providers is #158." and "One provider per API host ... a multi-provider host is #158" become the new behavior.
- `docs/architecture.md` (the "host selects one with `MicroZen:Provider`" paragraph and the Entra note), `README.md` (the `MicroZen__Provider` sentence), `core/csharp/MicroZen.Auth.Auth0/README.md` line 110, `MicroZen.Auth.Google/README.md` line 55, `MicroZen.Auth.Supabase/README.md` line 109: replace "one provider per API host" with the `MicroZen:Providers` form, and add the Entra README host section.
- `.kiro/steering/product.md` and `tech.md`: wherever they list the hosted providers.
- A short "Running several providers" section in the Core README: config example, the `UserIdClaims` recipe (section 8, item 4), the trust note (section 8, item 5), and the one-entry-per-kind rule.
- `.env.example` gets a commented `MicroZen__Providers=cognito,auth0` line.

---

## 12. Risks

| #   | Risk                                                                                                                                 | Mitigation                                                                                                                                                              |
| --- | ------------------------------------------------------------------------------------------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| R1  | A policy scheme changes how challenge responses are produced.                                                                        | Single provider keeps `Bearer` direct. For several, `unrouted` and each package scheme produce the 401 and header; tests 9.2 #2 and #4 compare status and header word.  |
| R2  | PR 2 changes when the state is created.                                                                                              | Core hosted service resolves it at start; a test asserts the poll subscription exists at host start.                                                                    |
| R3  | Cross-provider Guid trust (section 8, item 5).                                                                                       | Documented, not changed here; follow-up issue (Q3).                                                                                                                     |
| R4  | Cognito issuers are dynamic, so the startup overlap check cannot cover them.                                                         | Prefix shape match plus a runtime two-match reject; Cognito's own pool check still decides.                                                                             |
| R5  | A package that later sets `OnMessageReceived` (token from a query string) would route on the header while validating another token.  | The peek reads the header only; a comment in `IssuerPeek` and a test that the five packages set no `OnMessageReceived` (reflection over registered `JwtBearerOptions`). |
| R6  | Interface change breaks outside implementers.                                                                                        | Default 3-argument method keeps old implementers compiling; the packages are unpublished (#156).                                                                        |
| R7  | #157 collides with PR 1 and PR 2 on the same files.                                                                                  | Order in section 10; whoever lands second rebases and keeps the `scheme` and matcher contract.                                                                          |
| R8  | The 16 KiB token limit rejects a real large token (Entra tokens with many claims).                                                   | Entra tokens are normally under 8 KiB (group overage); the limit is a constant, and Q2 asks Ben.                                                                        |
| R9  | Local `dotnet build` cannot run from a scratch clone on this machine (macOS provenance attribute denies Roslyn the `.editorconfig`). | CI is the authoritative build and test gate; implementers run what runs locally and read CI.                                                                            |

---

## 13. Open questions for Ben (each with a recommended default)

| Q   | Question                                                                                                                                                                      | Recommended default                                                                                                                                 |
| --- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------- |
| Q1  | `MicroZen:Providers` and `MicroZen:Provider` both set: error, or `Providers` wins?                                                                                            | **Startup error.** A silent override changes who may call the API. A layered config (appsettings plus env) must set one key.                        |
| Q2  | Maximum token length the router will peek at.                                                                                                                                 | **16 384 characters, a constant.** No config key until someone needs one.                                                                           |
| Q3  | Open follow-up issues now (each on the board, sub-issue of #77): (a) qualify the Guid path by provider; (b) Supabase should strip `token_use`; (c) Cognito `ValidAlgorithms`? | **Yes, three issues, not in this spec's PRs.**                                                                                                      |
| Q4  | Per-provider `UserIdClaims` instead of the global list?                                                                                                                       | **Defer.** The recipe `["oid","sub"]` covers Entra with the rest; add per-provider lists only when a real host needs them.                          |
| Q5  | Accept the one changed test string (supported-provider list in the unknown-provider message) in PR 5?                                                                         | **Yes.** It must list `entra`.                                                                                                                      |
| Q6  | Two Auth0 tenants, or two Google or other same-kind configurations, on one host?                                                                                              | **No in this issue.** One entry per kind; Auth0 reads one `Auth0:Domain`. Multi-tenant Auth0 belongs with #157.                                     |
| Q7  | Should Entra on the host also accept client-credentials (app-only) tokens?                                                                                                    | **No.** The host passes `AuthorizationCodeWithPKCE` for every provider today, and the Entra package forbids mixing user and app tokens in one host. |
| Q8  | One entry list with a single name: keep the direct `Bearer` wiring (no policy scheme)?                                                                                        | **Yes.** Single-provider hosts stay byte-for-byte on today's path; the policy scheme is exercised by the multi-provider tests.                      |
| Q9  | Reject reason on an unroutable token: nothing beyond today's 401, or a `WWW-Authenticate` description?                                                                        | **Nothing beyond today's 401.** A description would tell an attacker which issuers exist.                                                           |

---

## 14. Acceptance

- [ ] A host started with `MicroZen:Providers` of two or more of `cognito`, `supabase`, `entra`, `auth0`, `google` accepts each provider's valid user token at the same time.
- [ ] A token signed by provider A that claims provider B's issuer is rejected with 401.
- [ ] An unknown, missing, malformed, duplicate or oversized `iss` is rejected with the same 401 as today, and no discovery or JWKS request is made.
- [ ] Two listed providers whose issuers overlap, a duplicate name, an unknown name, or both config keys set stop the host at startup with a message naming the key.
- [ ] `MicroZen:Provider` alone (default `cognito`) behaves exactly as before; every existing test passes without edits (except the one string in section 10).
- [ ] The `X-API-Key` scheme and policy work unchanged on a multi-provider host.
- [ ] One `MicroZenOAuth2State` and one poll serve all providers.
- [ ] The identity resolver picks the provider from the validated issuer; Auth0 and Google users with the same `sub` are different users.
- [ ] Each package's own tests are green; each regression test in 9.4 is shown failing on the broken change and passing on the fix.
- [ ] Docs in section 11 updated; follow-up issues from Q3 created and boarded (if Ben says yes).
