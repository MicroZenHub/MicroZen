# Spec: #175 - Bind the Guid user-id path to the issuing provider

Issue: MicroZenHub/MicroZen [#175](https://github.com/MicroZenHub/MicroZen/issues/175) (sub-issue of epic [#77](https://github.com/MicroZenHub/MicroZen/issues/77)).
Found in: `.kiro/specs/multi-provider-host/spec.md` (#158) section 8, item 5.
Builds on: #154 (`.kiro/specs/identity-link/spec.md`, merged), #79 (`.kiro/specs/org-authorization/spec.md`, merged).
Related, not part of this issue: [#145](https://github.com/MicroZenHub/MicroZen/issues/145) roles, [#155](https://github.com/MicroZenHub/MicroZen/issues/155) Okta, [#158](https://github.com/MicroZenHub/MicroZen/issues/158) multi-provider host (PRs 1 to 4 in flight).
Base checked: `origin/main` @ `087463e`.
Scope: `core/csharp/MicroZen.Api` (+ tests, + docs). .NET only. No proto change. No new NuGet package. No schema migration in the recommended option.

> SPEC ONLY. This document contains no production code changes. Code in this file is shape, not final code.

> **Standing decisions (Ben).** The app is not live: clean-slate data, no backfill, no data migration (schema migrations are fine). No roles yet (#145): membership = full access. Another organization's data returns `PermissionDenied`. A caller that cannot be mapped (or is not linked) fails closed with `PermissionDenied`. Business logic lives in the BLL (API -> BLL -> Repo). No .NET type name ends in `Context` unless it is EF. No `FindAsync` on tenant or identity tables. Tokens, emails and full `sub` values are never logged.

---

## 1. Problem

`CallerIdentityResolver` takes the first present claim of `MicroZen:UserIdClaims` (default `["sub", NameIdentifier]`) and, when it is a Guid, returns it as the MicroZen user id. Nothing records which provider or issuer that Guid came from:

```csharp
// core/csharp/MicroZen.Api/Security/Identity/CallerIdentityResolver.cs
private async Task<CallerResolution> ResolveCoreAsync(ClaimsPrincipal principal, CancellationToken ct)
{
	// A Guid claim wins and the database is not touched (Cognito, Supabase, Entra oid, Auth0 UserIdClaims workaround).
	if (GetUserId(principal) is { } guid) return new CallerResolution(guid);
	...
}
```

`OrganizationUser.UserId` is that same Guid and the only key the tenant boundary uses:

```csharp
// core/csharp/MicroZen.Api/Security/Tenancy/TenantAccessService.cs
public IQueryable<int> OrganizationIdsOf(Guid userId) =>
	db.OrganizationUsers
		.Where(u => u.UserId == userId)
		.SelectMany(u => u.Organizations)
		.Select(o => o.Id);
```

With one provider the operator trusts one issuer set, so "the Guid in a validated token is the user" is acceptable. With several providers on one host (#158), anyone who can mint a validly signed token at **any** listed issuer (an Entra tenant admin, a Supabase project with a token hook, the owner of a registered Cognito pool) can set the Guid claim to an existing user's Guid and act as that user. Same-provider, different-issuer hosts (two Entra tenants, two Cognito pools, two Supabase projects) have the same hole today, without #158.

The issue title says "provider". The facts below show that a provider-only binding is not enough (see 2.3).

### 1.1 Facts read from the code (origin/main @ 087463e)

| Fact                                                                                                                                                                                                                                                                                                                                                                                            | Where                                                                             |
| ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------- |
| `OrganizationUser.UserId` is a `Guid`, `[EncryptColumn]`, with a unique index on live rows (`HasIndex(ou => ou.UserId).IsUnique().HasFilter("\"DeletedOn\" IS NULL")`).                                                                                                                                                                                                                         | `Entities/OrganizationUser.cs`                                                    |
| `OrganizationUserIdentity` already exists: `(Provider, Issuer, Subject)` text columns (max 512, not encrypted), FK to `OrganizationUser`, unique index on live rows. Query filter hides soft-deleted links and links of soft-deleted users.                                                                                                                                                     | `Entities/OrganizationUserIdentity.cs`, `Context/MicroZenContext.cs`              |
| `IdentityLinkService.FindUserIdAsync` / `EnsureUserAsync` already do lookup, first-login provision (server-generated `Guid.CreateVersion7()`), one retry on a unique-index race, and retirement of a stale link whose user was soft-deleted.                                                                                                                                                    | `Security/Identity/IdentityLinkService.cs`                                        |
| Today only Auth0 and Google reach that service: `_linkedProvider` maps only `"auth0"` and `"google"`; `ExternalIdentityOf` returns null for every other provider.                                                                                                                                                                                                                               | `CallerIdentityResolver` ctor, `ExternalIdentityOf`                               |
| `UpsertOrganization(Id == 0)` is the only RPC that may create a user: `who.UserId ?? (who.Unlinked is {} identity ? links.EnsureUserAsync(...) : throw NotRecognized())`, then `tenants.CreateOrganizationAsync(creator, email, request)`. For a Guid caller `CreateOrganizationAsync` finds or creates the `OrganizationUser` with `UserId = claim Guid` (this is the "first seen" bootstrap). | `Services/OrganizationsService.cs`, `Security/Tenancy/TenantAccessService.cs`     |
| `ProviderOf()` is the one place #154 left for #158 (`private Provider? ProviderOf() => _linkedProvider;`). #158 PR 5 turns it into a function of the validated issuer through `IProviderRouter`.                                                                                                                                                                                                | `CallerIdentityResolver`, `multi-provider-host/spec.md` 5.2                       |
| `Provider` enum values: `AWS = 0` (Cognito), `Azure = 1` (Entra), `Google = 2`, `Supabase = 3`, `Auth0 = 4`.                                                                                                                                                                                                                                                                                    | `Protos/client.proto`                                                             |
| Downstream code (`ITenantAccessService`, all gRPC services, `CreatedBy`/`ModifiedBy`) only ever sees the resolved `Guid`. `FakeCallerIdentityResolver` in `TenantTestKit` returns a fixed Guid.                                                                                                                                                                                                 | `Security/Tenancy/*`, `Services/*`, `MicroZen.Api.Test/Services/TenantTestKit.cs` |
| The dev seed adds an `OrganizationUser` whose `UserId` is `SeedDevData:UserId` ("your token's sub"). No link row.                                                                                                                                                                                                                                                                               | `Context/Functions.cs`                                                            |
| Machine tokens: Cognito (`TokenUse.cs`), Auth0 (`TokenKind.cs`) and Entra refuse the wrong token kind in their package; the resolver also drops `sub` ending in `@clients` and `gty=client-credentials` for the link path.                                                                                                                                                                      | provider packages, `CallerIdentityResolver.ExternalIdentityOf`                    |

### 1.2 What each provider puts in the Guid (and who controls it)

| Provider (enum) | Claim today                                                                        | Who can choose its value                                                                                                 | Issuer shape (exact, validated by the package)                                                                                       |
| --------------- | ---------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------ |
| Cognito (`AWS`) | `sub` (Guid)                                                                       | The pool assigns it. A pool owner can rewrite claims with a pre-token-generation Lambda.                                 | `https://cognito-idp.{region}.amazonaws.com/{poolId}`. One spelling. Pools come from the registry, so each pool is its own issuer.   |
| Supabase        | `sub` (Guid)                                                                       | The project assigns it. A project owner can rewrite claims with an Auth hook.                                            | Each entry of `MicroZen:Supabase:Issuers` (no trailing slash, exact).                                                                |
| Entra (`Azure`) | `oid` (Guid), via `MicroZen:UserIdClaims = ["oid","sub"]` on a multi-provider host | The tenant assigns it. `oid` is unique per tenant, not across tenants. A tenant admin controls their own tenant's users. | v2: `{instance}/{tenant}/v2.0`; v1: `https://sts.windows.net/{tenant}/`. Both can be accepted for one tenant (`EntraOptions.Match`). |
| Auth0           | `sub` is not a Guid. Workaround: a Guid claim named by `MicroZen:UserIdClaims`     | The tenant admin (Action or `app_metadata`).                                                                             | `https://{domain}/` (one spelling, normalized by the package).                                                                       |
| Google          | `sub` is not a Guid. Goes through the #154 link path.                              | Google. Nobody on the operator side.                                                                                     | `https://accounts.google.com` or `accounts.google.com`. The resolver already stores one spelling.                                    |

---

## 2. Options

Each option is judged against the same cases: a token from provider B names the Guid of a user who came through provider A (impersonation), a token from a second issuer of the same provider, a first-time caller whose Guid is already taken (squatting), and a host with one provider.

### 2.1 The options

**A. Record the issuer on the user (first-seen binding).**
Add `Provider` and `Issuer` columns to `OrganizationUser`. `UserId` stays equal to the claim Guid. At first login (`CreateOrganizationAsync`) the row records the caller's `(Provider, Issuer)`. On every request the resolver loads the user by Guid and returns it only if the recorded `(Provider, Issuer)` equals the token's.

- Data model: two new required columns on `OrganizationUsers` (schema migration; clean slate, no backfill).
- Existing users: none in production. Dev DBs are reset.
- Same Guid from two providers: the second provider's token is rejected for the existing user. But a caller at provider B can **create** the row first for a Guid it does not own (squatting, 3.3): the real owner at A then fails on every call (`PermissionDenied`) until an operator removes the row. This is a denial of service on one user by anyone who can mint at B and knows the Guid.
- Costs one DB read per Guid request (the claim alone no longer decides), so "Guid path touches no DB" is lost either way.

**B. Every user has an identity link; the Guid claim only names the subject (recommended).**
Use the #154 table for every provider. A token's identity is `(Provider, Issuer, Subject)` where `Subject` is the Guid claim text (canonical lowercase `D` form) for Cognito, Supabase and Entra, and the raw `sub` for Auth0 and Google. The resolver looks up the live link and returns its `OrganizationUser.UserId`. `OrganizationUser.UserId` becomes a server-generated Guid for **every** user (as it already is for Auth0 and Google users), so a claim Guid is never a MicroZen user id.

- Data model: none. `OrganizationUserIdentities` already exists with the right unique index. **No migration.**
- Existing users: none in production. Dev DBs are reset (and the dev seed adds a link, 3.7).
- Same Guid from two providers (or two issuers): two different links, therefore two different users with separate organizations. No impersonation, and no squatting, because the second user gets its own server Guid.
- One code path for all five providers. The Guid-first shortcut and the Auth0 `UserIdClaims` workaround go away.
- Costs one indexed read per request for Cognito, Supabase and Entra (Auth0 and Google already pay it). Memoized per request, no cross-request cache.

**C. Qualify the user key by provider (per-provider `UserIdClaims` + a provider part in the key).**
Two ways to do it:

- C1. The resolver derives the user id as a UUIDv5 over `(provider, issuer, claim Guid)`. No schema change, no DB read.
- C2. Make the key `(Provider, Issuer, UserId)` on `OrganizationUser` and pass that composite through `ITenantAccessService` (every method takes `Guid userId` today).

Neither needs a lookup for isolation, but: C1 makes the id one-way (cannot pre-provision a user, cannot attach a second identity, and an issuer respelling silently creates a new user; the same reasons #73 Q7 and #154 option E rejected hashing). C2 changes the signature of every tenant query and every service constructor. Both still need per-provider claim lists (the issue lists them) and a provider known at resolve time.

### 2.2 Comparison

| Concern                                                          | A: columns on user                            | B: link for every user (recommended)        | C1: derived Guid             | C2: composite key                 |
| ---------------------------------------------------------------- | --------------------------------------------- | ------------------------------------------- | ---------------------------- | --------------------------------- |
| Provider B token names provider A's Guid                         | Rejected                                      | Different user, sees nothing                | Different user, sees nothing | Different user, sees nothing      |
| Second issuer of the same provider                               | Rejected (issuer is bound)                    | Different user                              | Different user               | Different user                    |
| Squatting a Guid before its owner logs in                        | **Possible** (locks the owner out)            | Not possible                                | Not possible                 | Not possible                      |
| Schema change                                                    | 2 columns                                     | None                                        | None                         | Key change on `OrganizationUsers` |
| Code churn                                                       | Resolver, `CreateOrganizationAsync`, tests    | Resolver, `UpsertOrganization`, seed, tests | Resolver only                | Every tenant method and service   |
| One mechanism for all providers                                  | No (links for Auth0/Google, columns for rest) | **Yes**                                     | No (links for Auth0/Google)  | No                                |
| Can attach a second identity to a user later                     | Awkward                                       | Yes (the table already allows it)           | No                           | Awkward                           |
| Single-provider host, no extra setup                             | Yes                                           | Yes                                         | Yes                          | Yes                               |
| DB read per request for Guid providers                           | Yes                                           | Yes (one indexed lookup)                    | No                           | Yes                               |
| Reuses reviewed code (#154 tests, stale-link retire, race retry) | Partly                                        | **Fully**                                   | No                           | No                                |

### 2.3 Why provider alone is not enough

The binding key must include the **issuer**, not only the provider. One host can list several Entra tenants, Cognito pools or Supabase projects under one provider name, and `Provider.Azure` equals `Provider.Azure` for both tenants. A binding by provider would still let the admin of tenant 2 name a user of tenant 1. Option B keys the link on `(Provider, Issuer, Subject)`, which closes both cases. The `Provider` part is kept because it matches the existing column, the unique index and the #158 router, and it separates the five issuer spellings by kind.

### 2.4 Recommendation

**Option B.** It is the only option that has no schema change, no squatting case, one mechanism for all five providers, and full reuse of the #154 code and tests. Its costs are real and listed in section 9: one more indexed read per request for three providers, the user id is no longer the token Guid, first-time Cognito, Supabase and Entra callers get `PermissionDenied` (not an empty list) on read RPCs before their first organization (same as Auth0 and Google today, Q3), and a dev database must be reset.

---

## 3. Proposed fix (option B, exact shape)

### 3.1 Identity construction (new `ExternalIdentityReader`, API/BLL boundary)

Move `ExternalIdentityOf` out of `CallerIdentityResolver` into an internal class `ExternalIdentityReader` in `Security/Identity` (pure function of a validated `ClaimsPrincipal` and a provider; no I/O). The resolver keeps the memo and the DB step. This keeps the resolver thin and gives the unit tests one target. (No type name ends in `Context`.)

```csharp
// shape
internal sealed class ExternalIdentityReader(IConfiguration configuration)
{
	// Returns null when the caller is unmappable (fail closed).
	public ExternalIdentity? Read(ClaimsPrincipal principal, Provider provider);
}
```

Rules, in order. Every rule that fails returns null (the caller gets the standard `PermissionDenied`, same text for every cause):

1. `iss` present, non-blank, at most `MaxIdentityLength` (512). Never truncated.
2. Machine tokens are not users: subject ending in `@clients`, or `gty = client-credentials`, returns null (unchanged from #154).
3. Subject:
   - **Guid providers** (`AWS`, `Azure`, `Supabase`): the first present claim of `MicroZen:UserIdClaims` decides, exactly as `GetUserId` does today (a present non-Guid value is unmappable; later claims are not tried; `Guid.Empty` is unmappable). The subject string is the Guid in canonical lowercase `D` form (`id.ToString("D")`), so `ABC...` and `abc...` are one identity.
   - **Linkable providers** (`Auth0`, `Google`): the raw `sub` (fallback `NameIdentifier`), as in #154. `MicroZen:UserIdClaims` is **not read** for these providers (Q4). An Auth0 Action-set Guid claim therefore no longer decides anything.
4. Issuer, canonical form (the issuer is already validated by the provider package, so this only picks one spelling; it never widens trust):
   - Cognito, Supabase, Auth0: the validated `iss` as is.
   - Google: `accounts.google.com` becomes `https://accounts.google.com` (unchanged).
   - Entra: a strict anchored match of the two forms the package accepts, `https://login.microsoftonline.com/{tenant}/v2.0` and `https://sts.windows.net/{tenant}/`, where `{tenant}` is a Guid, maps to the v2 form with a lowercase tenant. Any other spelling (a sovereign instance, an unexpected shape) is **kept as is**. So the only effect of a failed match is that v1 and v2 tokens of one tenant become two users, never a wrong merge (Q5).
5. Return `new ExternalIdentity(provider, issuer, subject)`.

### 3.2 Provider from the issuer (the #158 seam)

```csharp
// CallerIdentityResolver
// shape: the one place #158 PR 5 changes. PR 1 of this issue gives it the issuer parameter now.
private Provider? ProviderOf(string issuer) => _linkedProvider;   // body replaced by #158 PR 5
```

`ProviderNames.ToProvider(string? name)` (new, `Security/Identity`) maps all five host names, case-insensitively: `cognito` to `AWS`, `entra` to `Azure`, `supabase` to `Supabase`, `auth0` to `Auth0`, `google` to `Google`; everything else is null. It replaces the private two-case switch in the constructor and is the function #158 PR 5 calls on `IProviderRouter.ProviderNameFor(issuer)` (that spec's `ProviderFromName`). The enum is the same one `OrganizationUserIdentity.Provider` already stores.

- **Single-provider host (today's path):** `_linkedProvider = ProviderNames.ToProvider(configuration["MicroZen:Provider"])`. A host that names `cognito` now gets `AWS`; before, it got null and skipped the link step. **No new configuration is needed.** If `MicroZen:Provider` is unset, `ProviderOf` is null and every caller is unmappable. (Today an unset provider fails at startup in `Program.cs`, so this is a unit-test-only case; it must stay fail closed.)
- **Multi-provider host (#158 PR 5):** `ProviderOf(issuer)` returns `ProviderNames.ToProvider(router.ProviderNameFor(issuer))`. The router is exact and fail-closed (ambiguous or unknown issuer is null), and the issuer it sees is the `iss` of an already validated principal.

Why the router's provider equals the scheme that validated the token (so the provider part of the key is not forgeable): #158 routes by the peeked `iss` to exactly one scheme, that scheme validates the signature and the exact issuer set of its own package, and the startup overlap check guarantees no two providers accept the same issuer. The router is then called with the validated `iss`, which is the string the peek routed on (the peek rejects a second top-level `iss`). So `(router(iss) -> provider)` and `(scheme that validated) -> provider` agree. PR 3 pins this with a test (section 6.3).

### 3.3 Resolver flow (replaces the Guid-first shortcut)

```csharp
// CallerIdentityResolver.ResolveCoreAsync (shape)
var principal = call.GetHttpContext().User;
if (_links is null || _reader is null) return new CallerResolution(null);
var issuer = principal.FindFirstValue("iss");
if (issuer is null || ProviderOf(issuer) is not { } provider) return new CallerResolution(null);
if (_reader.Read(principal, provider) is not { } identity) return new CallerResolution(null);
return await _links.FindUserIdAsync(identity, ct) is { } linked
	? new CallerResolution(linked)
	: new CallerResolution(null, identity);
```

- `GetUserId(ClaimsPrincipal?)` stays as a **private helper of `ExternalIdentityReader`** (the Guid parse and "first present claim decides" rule are kept verbatim; their tests move with it).
- `CallerResolution`, `ICallerIdentityResolver`, `RequireUserIdAsync`, `ITenantAccessService` and every gRPC service are **unchanged**. The resolved value is still `OrganizationUser.UserId` (now always a server Guid).
- A caller whose identity has no live link gets `CallerResolution(null, identity)`. Every RPC except `UpsertOrganization(Id == 0)` returns `PermissionDenied` ("Caller identity is not recognized."), and no row is created by a denied call.

### 3.4 Provisioning (BLL)

`UpsertOrganization(Id == 0)` already does `who.UserId ?? EnsureUserAsync(who.Unlinked)`. With B every first-time caller of every provider has `who.Unlinked`, so the existing branch handles them. Changes:

- `IdentityLinkService` is **not changed** in behavior: it already looks up by `(Provider, Issuer, Subject)`, retries once on the unique-index race, retires a stale link of a soft-deleted user, logs only `Provider` and an 8-hex hash of `issuer|subject`, and stores the caller's email for display only.
- `ITenantAccessService.CreateOrganizationAsync(Guid userId, string? email, ...)` keeps its signature. After PR 2 its find-or-create-the-user branch is not reached by production code (the user always exists after `EnsureUserAsync`). It stays as the defensive path the #79 tests use; it must **not** be reachable with a claim Guid. A test asserts that `UpsertOrganization` never passes a token claim value as `userId` (the id is always the one `EnsureUserAsync` returned). Removing the dead branch is a separate cleanup (Q8).
- `GetEmail` stays. Email is never used to find or link a user.

### 3.5 What the claim Guid is now

The claim Guid is never stored as `OrganizationUser.UserId`. It is stored once, as the link `Subject`, in the `OrganizationUserIdentities` table (plain text, because encrypted columns use a random IV and cannot be found by equality, as #154 already decided). `GetOrganizationUsers` returns the server Guid in `OrganizationUserMessage.UserId`. Any client that compared that field to a token `sub` must stop doing so (R3, Q2).

### 3.6 Config

No new config key. `MicroZen:UserIdClaims` keeps its meaning for the three Guid providers only (default `["sub", NameIdentifier]`; Entra hosts set `["oid","sub"]`). The #158 recipe for a multi-provider host with Entra stays valid: an Entra token has `oid`, a Cognito or Supabase token has no `oid` and falls to `sub`, and the provider kind now decides which of these two is read as the subject.

### 3.7 Dev seed

`MigrateAndSeedDevDataOnStart` adds the seeded `OrganizationUser` for `SeedDevData:UserId` with no link, so after PR 2 the seeded organization is invisible. The seed gains one `OrganizationUserIdentity` for that user:

- `Provider`: `ProviderNames.ToProvider(MicroZen:Provider)` (seed is skipped with the existing warning when it is null).
- `Issuer`: new key `SeedDevData:Issuer` (the developer's token `iss`, canonicalized by the same reader rule).
- `Subject`: `SeedDevData:UserId` in canonical form (the developer's token `sub` or `oid`).

`UserId` of the seeded user may stay the configured Guid (a dev-only convenience; no production path creates a user this way). The warning text changes to name both keys. `scripts/seed-db.sh` and `.kiro/specs/db-seed/spec.md` get the new key in their text.

### 3.8 No migration

`20261229174836_AddOrganizationUserIdentities` already holds the table and the unique index on live `(Provider, Issuer, Subject)`. Option B adds no column, index or constraint. `dotnet ef migrations has-pending-model-changes` (or the repo's equivalent check) must stay clean.

### 3.9 Behavior matrix

| Caller                                                             | Before                                            | After (B)                                                                                              |
| ------------------------------------------------------------------ | ------------------------------------------------- | ------------------------------------------------------------------------------------------------------ |
| Single-provider Cognito host, existing user, same token            | Resolves to the claim Guid, no DB read            | Looks up the `(AWS, issuer, sub)` link; resolves to the linked user (fresh DB: provision at first org) |
| Same, token from a second pool naming the first pool's `sub`       | Acts as the first pool's user                     | Different link; unlinked until it creates its own organization; sees nothing of the first pool's data  |
| Multi-provider host, Supabase token naming a Cognito user's Guid   | Acts as the Cognito user                          | Different link (`Supabase`); sees nothing                                                              |
| Entra v1 and v2 token of the same user                             | Same Guid (`oid`)                                 | Same canonical issuer, same link, same user                                                            |
| Auth0 token with an Action-set Guid claim                          | The claim Guid decides                            | `sub` and `iss` decide (link). The claim is ignored                                                    |
| Google, Auth0 users                                                | Link path                                         | Unchanged                                                                                              |
| First-time Cognito, Supabase or Entra user, any RPC but org create | Empty list or `PermissionDenied` by RPC           | `PermissionDenied` on every RPC (Q3)                                                                   |
| Soft-deleted user returns                                          | Same Guid gets a new live row, no old memberships | Stale link retired, new user with a new server Guid, no old memberships                                |

---

## 4. Rollout order against #158

#158's PRs and this issue touch one file in common: `CallerIdentityResolver` (`ProviderOf`).

| This issue's PR | Depends on                                   | Why                                                                                                                                                                                                                       |
| --------------- | -------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| PR 1            | nothing in #158                              | Behavior-neutral refactor: `ExternalIdentityReader`, `ProviderNames`, `ProviderOf(string issuer)` shape. Lands any time.                                                                                                  |
| PR 2            | PR 1. **Not** on #158 PRs 1 to 4             | Single-provider hosts use `MicroZen:Provider`, which exists. The impersonation test can use two issuers of one provider (Entra tenants, Supabase issuers) with today's harness, so it fails on today's code without #158. |
| PR 3            | #158 PR 4 (harness) and PR 5 (router wiring) | The two-provider impersonation tests need the multi-provider harness (#158 9.1) and the router-backed `ProviderOf`. PR 3 also adds the router-agreement test (3.2).                                                       |

Rules for the conductor:

1. **Merge this issue's PR 2 before #158 PR 5**, or at least before any host runs with two providers. #158 PR 5 is the change that makes the hole reachable with different provider kinds; the issue TODO says "plan before PR 5 ships to any real host".
2. #158 PRs 1 to 4 do not touch the resolver, so they do not conflict with PR 1 or PR 2.
3. #158 PR 5's resolver change is then one line: `ProviderOf(issuer)` becomes the router call, using `ProviderNames.ToProvider`. If #158 PR 5 lands **first**, PR 1 of this issue rebases onto it: `ProviderFromName` in that PR becomes `ProviderNames.ToProvider` (a rename plus three more cases), and `ProviderOf(issuer)` already has the parameter. In that order, the multi-provider host runs with the hole until PR 2 merges; it must not be deployed.
4. #158 PR 5's tests that mint Cognito, Supabase and Entra Guid tokens on one host and expect to reach data as those users (9.2 tests 15 and 16 in that spec) must create their users through `UpsertOrganization(Id == 0)` first once PR 2 has landed. If PR 2 lands first, the author of PR 5 must do this in PR 5. Note it in both PR bodies.
5. #157 (shared plumbing) and #156 (NuGet publish) do not touch this code. #155 (Okta) adds one `ProviderNames` case and one `Provider` enum value next to its own matcher.

---

## 5. Security analysis

### 5.1 Impersonation across providers and issuers

The tenant key is now the link's `OrganizationUser`, found by `(Provider, Issuer, Subject)`. A token from issuer X can only reach users whose link has issuer X (and the same provider kind). A token minted by the admin of issuer X can name any `sub` or `oid` **at X**; that is the trust the operator granted by listing X, and it exists for any single-provider host (an Entra tenant admin controls their tenant's users). It no longer extends to users of Y.

Not fixed by this issue, by design:

- An admin of issuer X can impersonate any user **of X**. That is inherent to trusting X as an identity provider.
- Two accepted spellings of one issuer (Supabase custom domain plus the default) create two users for one person. Operators should list one issuer per project (documented).

### 5.2 First-login race

Two concurrent first logins for one identity: the unique index on live `(Provider, Issuer, Subject)` fails the loser's insert, `EnsureUserAsync` clears the tracker and retries once, and the second pass returns the winner's user. This is the existing #154 path, now used for all providers. No new race exists: the user id is server-generated, so two different identities can never collide on `OrganizationUsers.UserId`.

### 5.3 Squatting (the case option A cannot close)

An attacker with a token at issuer B and knowledge of another person's Guid at issuer A can provision a user for `(B, issuerB, thatGuid)`. That is a separate user with a fresh server Guid. The real person's `(A, issuerA, guid)` link is unaffected, so there is nothing to lock out.

### 5.4 Provider re-binding

Nothing updates `Provider`, `Issuer` or `Subject` of an existing link. `IdentityLinkService` only inserts, and soft-deletes a stale link when its user is soft-deleted. There is no RPC to add or move an identity (#154 deferred explicit linking). When one is built, it must prove control of **both** identities, and the unique index already prevents two live users from holding the same identity. A test pins "no code path changes the key of a live link" by asserting the three columns after a second login and after a login that races the first.

Changing `MicroZen:Provider` on a single-provider host, or removing a provider or tenant from a multi-provider host, does not rebind anyone. Links of the old provider are inert (the token no longer validates, or maps to another `Provider` value). That is the intended behavior and is documented. Re-adding the provider makes the links live again.

### 5.5 Deleted users

`FindUserIdAsync` goes through the query filter that hides a link whose user is soft-deleted, so a deleted user's token resolves to "unlinked". At `UpsertOrganization(Id == 0)`, `RetireStaleLinkAsync` soft-deletes the old link so the identity can be linked to a new user, which has none of the old memberships. Unchanged from #154, now covered for Guid providers by new tests.

### 5.6 Other checks

- **Machine tokens** are not turned into users (3.1 rule 2). The provider packages already refuse the wrong token kind (Entra refuses mixed user and app-only hosts; Cognito `token_use`; Auth0 `gty`).
- **Supabase `token_use` gap and Cognito `ValidAlgorithms`** (multi-provider spec 8 items 6 and 7) are independent of this change and stay in their own follow-up.
- **Logging:** the reader and resolver log nothing. `IdentityLinkService` keeps its existing debug line (provider + 8-hex hash). No token, email or full `sub` is logged. A test asserts the log output of a provisioning call contains no part of the subject or issuer.
- **Oracle:** every failure returns the same `PermissionDenied` text. A token naming a user of another issuer is indistinguishable from an unknown user.
- **`FindAsync`:** not used. All lookups are LINQ queries with the filters on.
- **SQL:** parameterized by EF. Issuer and subject are length-capped at 512 before the query, never truncated.
- **Case and Unicode:** Guid subjects are canonicalized. Other subjects and issuers compare ordinally, as the unique index does (Postgres default collation, case-sensitive).

---

## 6. Test plan

All new tests follow the existing patterns: unit tests in `MicroZen.Api.Test/Services/Tenancy/` and `.../Security/Identity/`, integration tests with the fake JWKS harness (`JwtTestHost`, `FakeOidcAuthority`, `*ProviderUnderTest`).

### 6.1 Unit

`ExternalIdentityReaderTests` (replaces the Guid-parser cases of `CallerIdentityResolverTests`; the "first present claim decides" cases move over unchanged):

- Table-driven, one row per provider: given a principal and a provider, the identity is `(provider, canonical issuer, canonical subject)`. Rows: Cognito `sub`, Supabase `sub`, Entra `oid` with `UserIdClaims = ["oid","sub"]`, Auth0 `sub`, Google `sub`.
- Guid subject is lowercased; `Guid.Empty`, a non-Guid, an empty claim: null.
- Entra v1 and v2 issuers of one tenant give the same identity; a non-Guid tenant segment, an unexpected host and a sovereign host are kept as is (and are different identities from v2).
- Google both spellings give one issuer.
- Auth0: a Guid claim from `UserIdClaims` is **ignored**; `sub` is used.
- Missing `iss`, `iss` or subject over 512 characters, `@clients` subject, `gty=client-credentials`: null.
- `ProviderNames.ToProvider`: five names, case-insensitive, unknown and null give null.

`CallerIdentityResolverTests`:

- Resolver with no links service or no provider is unmappable (fail closed).
- A Guid-provider token with a live link resolves to the linked user; without a link it is `Unlinked` with the right identity.
- Memoized per request (one lookup per scope).

`IdentityLinkServiceTests` (add cases; existing ones stay):

- The same subject Guid at `(AWS, issuerA)`, `(Supabase, issuerB)` and `(AWS, issuerC)` gives three distinct users.
- Concurrent first logins for one Guid-provider identity produce one user (existing race test pattern).
- Soft-deleted user: the Guid-provider identity is unlinked, then re-provisioned as a new user without the old memberships.

### 6.2 Integration (today's harness, PR 2)

`GuidPathProviderBindingTests`, two issuers of one provider (Entra with two tenants, Supabase with two issuers; both are config lists the `*ProviderUnderTest` classes can set):

1. Victim at issuer 1 creates an organization with `UpsertOrganization(Id == 0)`; they can `GetOrganization` it.
2. **Cross-issuer impersonation:** a token at issuer 2 whose subject is the victim's Guid calls `GetOrganization(victim org)`: expect `PermissionDenied`; `GetOrganizations` before provisioning: `PermissionDenied`; after the attacker provisions their own organization, `GetOrganizations` returns only theirs; `GetClient`, `GetOrganizationUsers` and the other by-id routes of the cross-tenant list in #154 8.3 return `PermissionDenied` for the victim's ids.
3. **No squatting:** the attacker provisions first with the victim's Guid; the victim (issuer 1) still provisions and reads their own data.
4. Single-provider regression: one host, one issuer; a returning user's second token resolves to the same user and sees their organization.
5. Entra: a v1 and a v2 token of the same user reach the same organization.
6. Auth0 host with `MicroZen:UserIdClaims` set to a namespaced Guid claim: the claim does not change who the caller is.

### 6.3 Integration on the multi-provider harness (PR 3, after #158 PR 4 and 5)

- Cognito + Supabase on one host: victim at Cognito, attacker token at Supabase naming the victim's Guid: `PermissionDenied` on every route above; the attacker's own organization works.
- All five providers on one host: the same Guid minted at each provider yields five distinct users.
- **Router agreement:** for each provider, a token validated by scheme `Bearer:<name>` resolves with `Provider` equal to that name's enum (3.2).
- Single-provider config with `MicroZen:Provider` still works with no `MicroZen:Providers`.

### 6.4 Prove the new tests are meaningful (in each PR body)

Revert, run, restore, for each. Each must fail on the reverted code and pass on the fix:

| Revert                                                                     | Expected failing test                      |
| -------------------------------------------------------------------------- | ------------------------------------------ |
| **On unmodified `origin/main`** (no fix at all): run 6.2 test 2            | Fails: the attacker reads the victim's org |
| Build the link key from `Subject` only (drop provider and issuer)          | 6.1 distinct-users test, 6.2 test 2        |
| Drop the issuer from the key (keep provider)                               | 6.2 test 2 (two issuers of one provider)   |
| Stop canonicalizing the Guid subject                                       | 6.1 case test                              |
| Drop the Entra v1/v2 canonicalization                                      | 6.2 test 5, 6.1 Entra test                 |
| Make `ProviderNames.ToProvider` return null for the three Guid providers   | 6.2 test 4 (single-provider regression)    |
| Let the resolver return the claim Guid when `Unlinked`                     | 6.2 test 2 and 3                           |
| Have `UpsertOrganization` pass the token Guid to `CreateOrganizationAsync` | The "never a claim value" test (3.4)       |
| Read `UserIdClaims` for Auth0 again                                        | 6.2 test 6                                 |
| PR 3: make `ProviderOf(issuer)` ignore the router                          | 6.3 router agreement test                  |

The first row matters most: the cross-issuer impersonation test must be **red on today's code**.

### 6.5 Existing tests that change

- `CallerIdentityResolverTests`, `CallerIdentityTokenTests`, `EntraCallerIdentityTests`, `SupabaseCallerIdentityTokenTests`, `Auth0IdentityTests`, `IdentityLinkIntegrationTests`: the assertions "the Guid claim is the user id" become "the link's server Guid is the user id" (or assert the behavior through the data the caller can reach). Unit tests that use `FakeCallerIdentityResolver` do not change. Each changed assertion is listed in the PR body (do not weaken a test; if one only needs a provisioning step first, add the step).
- `IdentityAndBootstrapTests.CallerWithoutOrganizationUserRow_SeesEmptyLists...` uses the fake resolver and is unaffected.

### 6.6 Gate

`dotnet build`, `dotnet test core/csharp/MicroZen.Core.sln`, `npx nx reset` then `npx nx format:check`, `dotnet format --verify-no-changes`. CI is the authority (local builds from a scratch clone can fail on macOS xattrs).

---

## 7. Work split (implementable code PRs, in order)

Each PR is green on its own. Titles are conventional. Child PRs say `Part of #175`; the last says `Resolves #175`.

| PR  | Title                                                                                 | Content                                                                                                                                                                                                                                                                                                                                                            | Behavior change | Depends on               |
| --- | ------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | --------------- | ------------------------ |
| 1   | `refactor(api): extract external identity reading from the resolver (#175)`           | `ExternalIdentityReader` (today's `ExternalIdentityOf` and `GetUserId` moved, Guid-provider branch not enabled), `ProviderNames.ToProvider`, `ProviderOf(string issuer)` shape. All existing tests pass unmodified except for moved unit tests.                                                                                                                    | None            | none                     |
| 2   | `feat(api): bind every caller to its issuing provider through identity links (#175)`  | Resolver flow 3.3, reader rules 3.1 for the three Guid providers and the Auth0 change, dev seed 3.7, tests 6.1, 6.2, 6.5, regression proofs 6.4 (first row on unmodified `origin/main`), docs: README and `UserIdClaims` notes in the five provider packages, `.kiro/steering/{product,tech,structure}.md`, one pointer line each in the #79, #154 and #158 specs. | **Yes**         | PR 1                     |
| 3   | `test(api): prove cross-provider impersonation fails on a multi-provider host (#175)` | Tests 6.3, the router-agreement test, a line in the `MicroZen.Api` README about "one user per provider identity". `Resolves #175`.                                                                                                                                                                                                                                 | None            | PR 2, #158 PR 4 and PR 5 |

Notes:

- Merge PR 2 **before** #158 PR 5 (section 4, rule 1).
- PR 2 is one PR on purpose: enabling Cognito, Supabase and Entra in the link path without the provisioning and seed changes would lock those callers out.
- `ecosystem.md` is kept in two repositories. If it mentions that a user id is the token `sub`, MicroZen.Web's copy needs a matching edit in a MicroZen.Web PR (Q2).

---

## 8. Risks

| #   | Risk                                                                                                                                        | Mitigation                                                                                                                                            |
| --- | ------------------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------- |
| R1  | One more indexed read per request for Cognito, Supabase and Entra.                                                                          | Unique indexed lookup, per-request memo, same cost Auth0 and Google already pay. No cross-request cache, so a removed user is cut off at once.        |
| R2  | A dev or scratch database with existing `OrganizationUser` rows (no links) becomes unreachable.                                             | Not live, no backfill (Ben). Reset the DB (`scripts/seed-db.sh --reset`). The seed adds a link (3.7). PR 2 states this in the body and in the README. |
| R3  | `OrganizationUserMessage.UserId` is no longer the token Guid. A client that compares it to its own `sub` breaks.                            | Q2: grep MicroZen.Web before PR 2 merges. The field stays an opaque Guid string.                                                                      |
| R4  | First-time Cognito, Supabase and Entra callers get `PermissionDenied` instead of an empty list on read RPCs until their first organization. | Same as Auth0 and Google since #154. Q3 asks whether the dashboard needs an empty list instead.                                                       |
| R5  | An operator who accepts two spellings of one issuer (Supabase custom domain + default) gets two users for one person.                       | Documented. Entra v1/v2 is handled by canonicalization. No data corruption: the two users are separate.                                               |
| R6  | Switching `MicroZen:Provider` (or dropping a provider) orphans every user of the old provider.                                              | Intended and documented. A real migration needs the explicit-link feature (#154 option B), a separate issue.                                          |
| R7  | The Auth0 `UserIdClaims` workaround stops working (the claim is ignored).                                                                   | The link path already identifies Auth0 users by `sub`, so the workaround is no longer needed. README text changes. Q4.                                |
| R8  | A tenant-wide Guid collision between a link `Subject` and `UserId` (a server Guid equal to a claim Guid).                                   | None possible in effect: `Subject` is only ever compared in the link table, `UserId` only in `OrganizationUsers`. The two Guid spaces never meet.     |
| R9  | #158 PR 5 merges first and a host runs several providers with the hole.                                                                     | Section 4 rule 1 and 3. Nothing is live; the conductor holds PR 5 or does not deploy.                                                                 |
| R10 | The Entra issuer canonicalization merges two different tenants by mistake.                                                                  | Anchored match, tenant must be a Guid, only the two forms the package accepts; everything else is kept as is. Unit tests include near-miss spellings. |
| R11 | Self-serve user and organization creation by any holder of a valid token (#79 Q3, #154 R6) now also applies to the three Guid providers.    | Unchanged policy; a token that validates at a listed provider could already create a user via `CreateOrganizationAsync`. Rate limits later.           |

---

## 9. Open questions for Ben (each with a recommended default)

| #   | Question                                                                                                                                         | Recommended default                                                                                                                                               |
| --- | ------------------------------------------------------------------------------------------------------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Q1  | Option A (columns), B (a link for every user) or C (derived or composite key)?                                                                   | **B.** No schema change, no squatting, one mechanism, reuses #154.                                                                                                |
| Q2  | Is it acceptable that `OrganizationUser.UserId` is a server Guid for every user, not the token `sub`? Does MicroZen.Web rely on the match?       | **Yes.** I did not read MicroZen.Web for this spec; the PR 2 author greps it and reports before merge. If it relies on it, the fix is in the dashboard, not here. |
| Q3  | A first-time Cognito, Supabase or Entra caller gets `PermissionDenied` on read RPCs until their first organization (as Auth0 and Google do). OK? | **Yes**, one rule for all providers. If the dashboard needs an empty list, make that a separate change for all five providers, not a special case here.           |
| Q4  | Ignore `MicroZen:UserIdClaims` for Auth0 and Google (use `sub` only)?                                                                            | **Yes.** The Action-set Guid claim is what the tenant admin controls; `sub` + `iss` is what the link keys on.                                                     |
| Q5  | Canonicalize the Entra v1 and v2 issuer to one form (so one person is one user)?                                                                 | **Yes**, strict match, unknown shapes kept as is. If you prefer zero canonicalization, v1 and v2 tokens of one tenant become two users.                           |
| Q6  | Dev seed: add `SeedDevData:Issuer` and a link row?                                                                                               | **Yes.** Without it the seeded organization is invisible after PR 2.                                                                                              |
| Q7  | Merge PR 2 before #158 PR 5?                                                                                                                     | **Yes** (section 4).                                                                                                                                              |
| Q8  | Remove the now-dead "find or create the user" branch of `CreateOrganizationAsync`?                                                               | **Not in this issue.** Keep it for the #79 tests; track as a cleanup. A test guards that production never passes it a claim Guid.                                 |
| Q9  | Key the binding on `(Provider, Issuer)` (B), not provider alone?                                                                                 | **Yes** (2.3). Provider alone leaves two tenants or two pools of one provider able to impersonate each other.                                                     |
| Q10 | Defence in depth: have each provider scheme stamp the validated principal with its provider name and compare it with `ProviderOf(issuer)`?       | **No** for now. The router-agreement test (6.3) covers it. Add the stamp only if #158 grows a way for two schemes to accept one issuer.                           |

---

## 10. Acceptance

- [ ] On unmodified `origin/main`, a token from a second issuer (and, after #158 PR 4 and 5, from a second provider) that names an existing user's Guid reaches that user's data. After PR 2 it gets `PermissionDenied` on every route of the cross-tenant list, in the same test.
- [ ] Every first-time caller, of every provider, provisions their own user at `UpsertOrganization(Id == 0)` and reads only their own organization afterwards. A denied call creates no rows.
- [ ] The same Guid minted at two issuers (any providers) gives two different users. A caller cannot squat another person's Guid.
- [ ] A single-provider host (any of the five) works with no new configuration, and a returning user resolves to the same user on the next request.
- [ ] Entra v1 and v2 tokens of one tenant are one user.
- [ ] No migration, no column and no index is added; the model snapshot is unchanged.
- [ ] No token, email or full `sub` appears in any log line.
- [ ] Revert-run-restore proofs (6.4) are in the PR bodies, with the first row run on unmodified `origin/main`.
- [ ] `dotnet test core/csharp/MicroZen.Core.sln`, `npx nx format:check` and `dotnet format --verify-no-changes` pass; CI is green on every PR.
- [ ] #158 PR 5 merges after this issue's PR 2 (or no host runs several providers before it does).
