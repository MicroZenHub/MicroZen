# Spec: #154 - Identity link table for non-Guid providers (Auth0, Google)

Issue: MicroZenHub/MicroZen [#154](https://github.com/MicroZenHub/MicroZen/issues/154) (sub-issue of epic [#77](https://github.com/MicroZenHub/MicroZen/issues/77)).
Follows: #79 (per-organization authorization, Q9), #72 Auth0, #73 Google, #71 Entra, #70 Supabase (all merged).
Related, not part of this issue: [#145](https://github.com/MicroZenHub/MicroZen/issues/145) roles, [#155](https://github.com/MicroZenHub/MicroZen/issues/155) Okta, [#158](https://github.com/MicroZenHub/MicroZen/issues/158) multi-provider host.
Base checked: `origin/main` @ `889e379`.
Scope: `core/csharp/MicroZen.Api` (+ tests, + two README paragraphs). .NET only. One new table, one schema migration. No proto change. No new NuGet package.

> SPEC ONLY. This document contains no production code changes. Code in this file is shape, not final code.

> **Standing decisions (Ben).** The app is not live: clean-slate data, no backfill, no data migration (schema migrations are fine). No roles yet (#145): membership = full access. Another organization's data returns `PermissionDenied`. A caller that cannot be mapped fails closed with `PermissionDenied`. Business logic lives in the BLL (API -> BLL -> Repo). No .NET type name ends in `Context` unless it is EF. `FindAsync` is not used on tenant tables.

---

## 1. Problem

`MicroZen.Api` decides what a caller may see from `OrganizationUser.UserId`, a `Guid`. `CallerIdentityResolver` reads the first present claim of `MicroZen:UserIdClaims` (default `["sub", NameIdentifier]`) and returns null unless the value is a Guid:

```csharp
// core/csharp/MicroZen.Api/Security/Identity/CallerIdentityResolver.cs
public Guid? GetUserId(ClaimsPrincipal? principal)
{
	if (principal is null) return null;
	foreach (var claimType in _userIdClaims)
	{
		var value = principal.FindFirstValue(claimType);
		if (string.IsNullOrWhiteSpace(value)) continue;
		return Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
	}
	return null;
}
```

```csharp
// core/csharp/MicroZen.Api/Security/Identity/CallerIdentityExtensions.cs
public static Guid RequireUserId(this ICallerIdentityResolver resolver, ServerCallContext call) =>
	resolver.GetUserId(call) ??
	throw new RpcException(new Status(StatusCode.PermissionDenied, "Caller identity is not recognized."));
```

Auth0 `sub` is `auth0|6553da60...` (or `google-oauth2|123`, `samlp|...`). Google `sub` is a decimal string up to 255 characters. Neither is a Guid, so every user RPC for these callers is `PermissionDenied`. The #79 spec (Q9) accepted that "until an identity link table exists". This issue builds the table.

Entra (`oid` is a Guid, set with `MicroZen:UserIdClaims = ["oid","sub"]`) and Supabase (`sub` is a Guid) already work and are not touched. Cognito is not touched.

### 1.1 Facts read from the code (origin/main @ 889e379)

1. `ICallerIdentityResolver` has two synchronous members, `GetUserId(ServerCallContext)` and `GetEmail(ServerCallContext)`. It is registered **singleton** in `Program.cs` (`builder.Services.AddSingleton<ICallerIdentityResolver, CallerIdentityResolver>()`). A database lookup needs a scoped service, so the lifetime changes.
2. Callers of `RequireUserId`: `ClientsGrpcService`, `ClientApiKeysService`, `OrganizationsService`, `OrganizationUsersService`. `OrganizationsService.UpsertOrganization` (Id 0) passes `caller.GetEmail(context)` to `ITenantAccessService.CreateOrganizationAsync(Guid userId, string? email, OrganizationMessage)`. That method creates the `OrganizationUser` row if missing (`UserId = userId`, `Email = email ?? string.Empty`), adds the organization, and retries once on `DbUpdateException` (unique index on live `OrganizationUsers.UserId`).
3. `OrganizationUser.UserId` is a plain `Guid` (`[EncryptColumn]` is a no-op on non-string properties, so the column is not encrypted). `Email`, `FirstName`, `LastName` are encrypted strings with a random IV, so they cannot be matched with `WHERE`. Only properties carrying `[EncryptColumn]` are encrypted (`ModelBuilderExtension.UseEncryption`).
4. `OrganizationUser` has a global filter `DeletedOn == null` and a unique index on `UserId` filtered to live rows (migration `20261224044213_AddOrganizationUserUniqueUserId`).
5. `OrganizationUsersService` overrides only `GetOrganizationUsers`. `CreateOrganizationUser`, `UpdateOrganizationUser` and `RemoveOrganizationUser` are `Unimplemented`. Nothing else creates an `OrganizationUser` except the org-creation bootstrap.
6. `Program.cs` switches on `MicroZen:Provider` and supports only `cognito` and `supabase`. The Auth0, Google and Entra packages exist (`MicroZen.Auth.Auth0|Google|Entra`) but no `case` hosts them in `MicroZen.Api` (their specs left `Program.cs` alone; #158 is the multi-provider host). See Q8.
7. The packages validate the token before the resolver sees it. Google (`GoogleBearer`) accepts `iss` `https://accounts.google.com` or `accounts.google.com`. Auth0 (`Auth0Bearer`) accepts exactly `https://{Auth0:Domain}/`. Both reject M2M-shaped tokens on a user host (`TokenKind`/`TokenUse`). The packages expose no provider or issuer property to the API; the validated `iss` claim is in the principal.
8. Test harness: `JwtTestHost` starts a real package against `FakeOidcAuthority` (fake JWKS) and exposes `/whoami`, which runs `new CallerIdentityResolver(config).GetUserId(http.User)`. `Auth0IdentityTests` and `GoogleCallerIdentityTests` pin "non-Guid sub => `null`". `TenantTestKit.FakeCallerIdentityResolver` implements the interface for unit tests. API tests use the EF InMemory provider, which does not enforce unique indexes.
9. Both provider READMEs say the link table does not exist yet and (Auth0) describe the `UserIdClaims` Guid workaround. That workaround must keep working.

---

## 2. Data model

New entity `OrganizationUserIdentity`, table `OrganizationUserIdentities`. Files: `Entities/OrganizationUserIdentity.cs` (entity + `IEntityTypeConfiguration`, same layout as `OrganizationUser.cs`), `DbSet<OrganizationUserIdentity> OrganizationUserIdentities` on `MicroZenContext`.

| Column               | Type                 | Notes                                                                                                                                                     |
| -------------------- | -------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Id`                 | `int` PK, identity   | Same key style as the other entities.                                                                                                                     |
| `OrganizationUserId` | `int` FK, required   | -> `OrganizationUsers.Id`. `ON DELETE CASCADE` (no hard delete exists today; a link is meaningless without its user).                                     |
| `Provider`           | `int`, required      | The proto `MicroZen.Grpc.V1.Provider` enum, same as `Client.Provider` (Google = 2, Auth0 = 4). Set from host configuration, never from a claim.           |
| `Issuer`             | `varchar(512)`, req. | The validated `iss`, normalized per 4.3. Plain text, not encrypted.                                                                                       |
| `Subject`            | `varchar(512)`, req. | The validated `sub`. Plain text, not encrypted. Google max is 255 ASCII; Auth0 ids are short. Longer values are rejected, never truncated (4.2).          |
| audit                | `BaseEntity` fields  | `CreatedOn`, `CreatedBy`, `ModifiedOn`, `ModifiedBy`, `DeletedOn`, `DeletedBy`. `CreatedBy` = the owning user's Guid (the caller creates their own link). |

Rules:

- **Unique index** `(Provider, Issuer, Subject)` with filter `"DeletedOn" IS NULL`, the same filter style as `IX_OrganizationUsers_UserId`. One live link per external identity. A soft-deleted link frees the identity.
- **Index** on `OrganizationUserId` (FK, not unique). One user may hold several links later (one per provider/issuer). This issue creates at most one per user.
- **Soft delete.** `HasQueryFilter(i => i.DeletedOn == null && i.OrganizationUser.DeletedOn == null)`. The second half keeps a link of a soft-deleted user from resolving and stops EF warning that a required navigation has a filtered principal. Registered in `OnModelCreating` next to the other four filters.
- **Not encrypted.** Encryption uses a random IV per write, so an encrypted column cannot be found by equality. `OrganizationUser.UserId` is plain for the same reason. `sub` is a pseudonymous id; the personal data (email, names) stays encrypted on `OrganizationUser`.
- **Entity base class.** `BaseEntity<TMessage>` needs a message type and there is no proto for this table. Use `BaseEntity<Google.Protobuf.WellKnownTypes.Empty>` with `ToMessage() => new Empty()`. The table is never returned over gRPC.
- **No `FindAsync`** on this table. All reads are LINQ queries so the filter applies.
- Naming: `OrganizationUserIdentity`, `IIdentityLinkService`, `IdentityLinkService`, `ExternalIdentity`. No type ends in `Context`.

Why a surrogate `int Id` and not a composite key: it matches every other entity and lets a later issue reference a link.

---

## 3. How an identity becomes linked

### 3.1 Options

| Option                                                             | Who creates the link, when                                                                               | Verdict                                                                                                                                       |
| ------------------------------------------------------------------ | -------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------- |
| A. First-login auto-provision at organization creation             | The caller's first `UpsertOrganization(Id = 0)`. The server makes a new `OrganizationUser` and the link. | **Recommended default.** Matches the existing Guid bootstrap (#79 4.7). Works with no member-management RPCs. No email trust.                 |
| B. Explicit link RPC called by an existing member                  | A member of an organization asks to attach a second identity.                                            | Deferred. Needs proof that the person also controls the second identity (a one-time code redeemed by a token of the new identity). Own issue. |
| C. Invite flow                                                     | A member invites an email; the invitee's first login redeems an invite token and links.                  | Deferred. Needs `CreateOrganizationUser`, invite storage and email delivery, all `Unimplemented`/absent. The table supports it unchanged.     |
| D. Link by email (match token `email` to `OrganizationUser.Email`) | Automatically at first login.                                                                            | **Rejected.** See 6.3. Also impossible by query: `Email` is encrypted with a random IV.                                                       |
| E. Derive a Guid from `iss`+`sub` (UUIDv5), no table               | Nobody.                                                                                                  | Rejected in the #73 spec (Q7) and by this issue's title: not reversible, cannot be pre-provisioned, cannot carry two identities per user.     |

### 3.2 Recommended default (A), exact behavior

For a caller whose token is a linkable user token (4.1) and whose Guid claim path gave nothing:

1. Look up a live link by `(Provider, Issuer, Subject)`. Found -> the linked `OrganizationUser.UserId` is the caller. Done, on every RPC.
2. Not found, and the RPC is **`UpsertOrganization` with `Id == 0`** -> provision: create one `OrganizationUser` with a **server-generated Guid** `UserId` (`Guid.CreateVersion7()`; unrelated to `sub`), `Email = email-claim ?? string.Empty`, `CreatedBy = ModifiedBy = the new Guid`, and one `OrganizationUserIdentity` for the caller's identity, in one `SaveChangesAsync`. Then the existing `CreateOrganizationAsync(userId, email, request)` runs as today and adds the organization to that user.
3. Not found on any other RPC -> `PermissionDenied`, message `Caller identity is not recognized.` (same text as today; it does not reveal whether a link exists).

So a Google or Auth0 person starts exactly like a Cognito person: they cannot see anything until they create their first organization, which makes them its only member. Every later member needs member management (still `Unimplemented`), which is separate.

### 3.3 What `OrganizationUser.Email` and the bootstrap (#79 4.7) become

- `Email` = the token's `email` claim if present, else `string.Empty` (#79 Q2, unchanged). Auth0 access tokens carry no `email` unless an Action adds it; Google ID tokens carry it with the `email` scope. It is stored for display only. It is never used to find, match or link a user (6.3), and it is not refreshed on later logins in this issue.
- `UserId` for a non-Guid user is the server-generated Guid. `GetOrganizationUsers` returns that Guid string in `OrganizationUserMessage.UserId`; nothing else changes on the wire.
- The #79 4.7 bootstrap still means "the creator becomes the first member". Its first step "find or create the `OrganizationUser`" becomes "resolve the user: Guid claim, or live link, or provision (3.2)". The org-authorization spec gets a one-line pointer to this spec in the implementing PR; its 2.3 and Q9 text stays as history.
- Member-management RPCs stay `Unimplemented`. When they are built, they create `OrganizationUser` rows with a Guid up front and attach links through option B or C. They must not create a second `OrganizationUser` for an identity that already has a live link (the unique index enforces it).

---

## 4. The resolver

### 4.1 Which callers the lookup applies to

The lookup runs only when all of these hold; otherwise the caller is unmappable (null, `PermissionDenied`) as today:

1. The existing Guid path found nothing (4.4).
2. The host's `MicroZen:Provider` is `auth0` or `google` (a fixed set in code, `LinkedProviders`; #155 adds Okta, #158 makes provider per issuer). Entra, Supabase and Cognito never use the link: they either have a Guid or fail closed.
3. The principal has a non-empty `sub` and a non-empty `iss`.
4. The token is a **user** token: `sub` does not end in `@clients` and `gty` is not `client-credentials`. The package already rejects M2M tokens on a user host; this is defense in depth so a machine token can never provision a user.
5. `Subject` and `Issuer` fit their columns (4.2).

### 4.2 Claim names

| Provider | Subject claim | Issuer claim | Notes                                                                                             |
| -------- | ------------- | ------------ | ------------------------------------------------------------------------------------------------- |
| Auth0    | `sub`         | `iss`        | `auth0\|id`, `google-oauth2\|id`, `samlp\|id`. `iss` = `https://{domain}/` (trailing slash kept). |
| Google   | `sub`         | `iss`        | Decimal string, max 255. Never `email` or `hd`.                                                   |

Claims are read raw (`"sub"`, `"iss"`); `AddMicroZenAuth` already clears the inbound claim map. `MicroZen:UserIdClaims` does **not** change the link subject: it only controls the Guid path.

Over-length `Subject` or `Issuer` (> 512) -> unmappable. Never truncate: truncation could make two identities collide.

### 4.3 Provider and issuer reach the API call

- **Provider** comes from host configuration (`MicroZen:Provider`), mapped `auth0` -> `Provider.Auth0`, `google` -> `Provider.Google`. It is not a claim. A token cannot choose its own provider.
- **Issuer** is the `iss` of the principal the package already validated (signature, issuer, audience, lifetime, allowed client). The resolver does not re-validate; it normalizes: Google's two forms (`accounts.google.com`, `https://accounts.google.com`) both become `https://accounts.google.com`. Auth0 is stored exactly as validated. Comparison is ordinal (case-sensitive), in code and in Postgres.
- No package change. No new property on `IMicroZenAuthProvider`.
- Under #158 (several providers on one host) provider becomes a function of the issuer. The resolver keeps that in one private method (`ProviderOf(issuer)`), so #158 changes one place.

### 4.4 Ordering against the existing Guid path

1. Run the existing claim logic (`MicroZen:UserIdClaims`, first present claim decides, Guid or null). A Guid wins and the database is not touched. This keeps Cognito, Supabase, Entra (`oid`) and the Auth0 `app_metadata` Guid workaround working with zero extra queries.
2. Else, if 4.1 holds, look up the link.
3. Else null.

The existing rule "first present claim decides, a non-Guid does not fall through to the next claim" is unchanged. The link lookup is a separate step and uses `sub`, so an operator who set `UserIdClaims` to a namespaced Guid claim that is absent from a token still gets a link lookup by `sub` (the existing `UserIdClaimsConfigured_ClaimAbsent_...` test pins only the pure Guid parser, which does not change; see 8.1).

### 4.5 Interface change (async)

```csharp
// Security/Identity/ICallerIdentityResolver.cs  (proposed shape)
public interface ICallerIdentityResolver
{
	/// Guid from the token claims, else the user of a live identity link, else Unlinked (4.1), else neither.
	Task<CallerResolution> ResolveAsync(ServerCallContext call, CancellationToken ct = default);

	/// The caller's email claim if present. Display data only; never used to identify.
	string? GetEmail(ServerCallContext call);
}

public readonly record struct CallerResolution(Guid? UserId, ExternalIdentity? Unlinked);

public sealed record ExternalIdentity(Provider Provider, string Issuer, string Subject);
```

```csharp
// Security/Identity/CallerIdentityExtensions.cs  (proposed shape)
public static async Task<Guid> RequireUserIdAsync(this ICallerIdentityResolver resolver, ServerCallContext call, CancellationToken ct = default) =>
	(await resolver.ResolveAsync(call, ct)).UserId ?? throw NotRecognized();
```

- The synchronous `GetUserId(ServerCallContext)` is removed from the interface so no call site can skip the lookup. The concrete `CallerIdentityResolver` keeps the pure `public Guid? GetUserId(ClaimsPrincipal?)`, because `JwtTestHost` and the existing `*IdentityTests` call it. The pure parser stays dependency-free.
- `CallerIdentityResolver` becomes **scoped** and takes `IConfiguration` plus `IIdentityLinkService`. `Program.cs`: `AddSingleton` -> `AddScoped`. It memoizes its result for the lifetime of the scope, so one RPC does at most one lookup even if `RequireUserIdAsync` is called twice.
- Every `caller.RequireUserId(context)` call site (about 20 across the four services) becomes `await caller.RequireUserIdAsync(context)`. `UpsertOrganization` (Id 0) uses the full resolution (4.6).
- `TenantTestKit.FakeCallerIdentityResolver` gets the new shape; `CallerResolution(userId, null)` keeps every existing tenancy test unchanged in meaning.
- **No process-wide cache.** A link soft-delete (user removed) must take effect on the next request. One indexed lookup per request is cheap, and it happens only for non-Guid callers.

### 4.6 BLL methods

```csharp
// Security/Identity/IIdentityLinkService.cs  (BLL; never throws gRPC types)
public interface IIdentityLinkService
{
	/// UserId of the live OrganizationUser linked to this identity, or null.
	Task<Guid?> FindUserIdAsync(ExternalIdentity identity, CancellationToken ct = default);

	/// The linked user's id; creates the OrganizationUser and the link in one SaveChanges when none exists.
	Task<Guid> EnsureUserAsync(ExternalIdentity identity, string? email, CancellationToken ct = default);
}
```

`FindUserIdAsync`:

```csharp
db.OrganizationUserIdentities
  .Where(i => i.Provider == p && i.Issuer == iss && i.Subject == sub)   // filters drop deleted links and deleted owners
  .Select(i => (Guid?)i.OrganizationUser.UserId)
  .FirstOrDefaultAsync(ct);
```

`EnsureUserAsync`:

1. `FindUserIdAsync`; found -> return.
2. Stale link: with `IgnoreQueryFilters`, find a **live** link row for the same identity whose owner is soft-deleted (the filter hides it, but the unique index still sees it). Soft-delete it (`DeletedOn`, `DeletedBy` = null/system) so the identity can be re-linked. The new user gets a fresh `OrganizationUser` and none of the old memberships, the same rule as #79 for a returning soft-deleted user.
3. Add `OrganizationUser { UserId = Guid.CreateVersion7(), Email = email ?? string.Empty, Organizations = [], CreatedBy = ModifiedBy = UserId }` and the link; one `SaveChangesAsync`.
4. On `DbUpdateException` (two concurrent first logins won the unique index) on the first attempt: `ChangeTracker.Clear()` and re-run from step 1; the loser then finds the winner's row. Same retry shape as `TenantAccessService.CreateOrganizationAsync`. A second failure propagates.

`ITenantAccessService` and `TenantAccessService` do not change: `CreateOrganizationAsync(Guid userId, ...)` is called with the id from `EnsureUserAsync`. The two steps are not one transaction; a crash between them leaves a user with a link and no organization, which the next create call completes.

API layer, `OrganizationsService.UpsertOrganization`:

```csharp
// shape only
if (request.Id == 0)
{
	var who = await caller.ResolveAsync(context);
	var userId = who.UserId
		?? (who.Unlinked is { } ext ? await links.EnsureUserAsync(ext, caller.GetEmail(context)) : throw CallerIdentityResolver.NotRecognized());
	return (await tenants.CreateOrganizationAsync(userId, caller.GetEmail(context), request)).ToMessage();
}
```

(Final placement of the "resolve or provision" lines may move into a small BLL method so the service stays thin; the rule is that the service contains no lookup SQL.)

### 4.7 New RPCs

None in this issue. No proto change, no REST route. Linking is a side effect of creating the first organization (option A). The proto messages for options B and C are future work and are not reserved here.

---

## 5. Migration plan

- One schema migration `AddOrganizationUserIdentities`, generated with `dotnet ef migrations add` from `core/csharp/MicroZen.Api` (updates `MicroZenContextModelSnapshot`). The file header and namespace match `20261224044213_AddOrganizationUserUniqueUserId`.
- `Up`: `CreateTable OrganizationUserIdentities` (columns in section 2, PK, FK to `OrganizationUsers` with `onDelete: Cascade`), `CreateIndex IX_OrganizationUserIdentities_OrganizationUserId`, `CreateIndex IX_OrganizationUserIdentities_Provider_Issuer_Subject` (`unique: true`, `filter: "\"DeletedOn\" IS NULL"`).
- `Down`: `DropTable`.
- No data migration, no backfill, no seed. The app is not live, so the table starts empty. Existing Guid users are unaffected (they never need a link).
- Dev seed (`SeedDevData:UserId`) is unchanged: it seeds a Guid member.
- The model is edited in one PR and the migration is generated in that same PR; the snapshot diff is reviewed so only this table appears.

---

## 6. Security

### 6.1 Account takeover and tenant isolation

- The only way to gain a membership is to be the validated `(Provider, Issuer, Subject)` of a live link, or to create a new user (which has no memberships). A new link never attaches to an existing `OrganizationUser`, so there is no path from a new login to someone else's organizations. All tenant queries still go through `ITenantAccessService` with the resolved Guid, so tenant isolation code is unchanged.
- Cross-tenant calls stay `PermissionDenied`; a non-existent id stays `NotFound` (#79 Q8). An unlinked or unmappable caller is `PermissionDenied`, "Caller identity is not recognized." The text is identical for "no link", "bad claims", "machine token" and "too long", so it does not act as an oracle.

### 6.2 Issuer spoofing, and `sub` reuse

- Issuer comes from the validated token, never from a request field, header or metadata. Provider comes from host configuration. The key includes both, so the same `sub` string from another issuer (another Auth0 tenant, a look-alike domain) is a different identity.
- The package accepts one Auth0 issuer (`https://{Auth0:Domain}/`) and Google's two forms. The Google forms are normalized to one value so a user is not split in two by `iss` spelling.
- Case: comparison is ordinal; no lowercasing, so two subjects that differ only in case stay distinct.
- Google documents `sub` as never reused. Auth0 user ids are not reused by Auth0. If an IdP did recycle a `sub` after deleting the account, the new holder would inherit the old live link. Mitigation: removing a user (when member management exists) soft-deletes the user's links in the same `SaveChanges`, and `EnsureUserAsync` step 2 retires a link whose owner was soft-deleted. Residual risk R4.
- A link cannot be pointed at a different user later by the identity holder: there is no update RPC.

### 6.3 Email-based linking is not done

`email` is not an identifier. Google says so; for Auth0 it depends on the connection and on whether the address is verified (a database connection can accept an unverified address, which allows pre-account hijacking). `hd` is the Google Workspace domain, not a user. Matching a token `email` to `OrganizationUser.Email` could hand one person another person's memberships. The code never reads `email` to decide who someone is; test 8.2 pins it.

### 6.4 Machine tokens and API keys

Machine tokens (`{client_id}@clients`, `gty = client-credentials`) never link or provision (4.1). The `X-API-Key` path is a separate scheme with no `sub` or `iss` and does not reach the resolver lookup. Both unchanged.

### 6.5 Logging

No secret exists in this flow. Do not log the bearer token, `email`, or full `sub`. A debug log on link creation may log `Provider`, a SHA-256 prefix of `Issuer|Subject` (first 8 hex chars) and the new `OrganizationUser.Id`. The `PermissionDenied` message carries no identity.

### 6.6 Abuse

Any holder of a valid token for a registered client can create a user and an organization (#79 Q3, accepted). Rate limiting is out of scope.

---

## 7. Dependencies on other specs

- **#79 `org-authorization/spec.md`** (2.3, 4.7, Q9): this spec fulfills the "later issue" in 2.3 and extends the 4.7 bootstrap. No behavior in #79 for Guid callers changes.
- **#145 roles:** `// TODO(#145)` markers stay. Auto-provision makes the creator the only member; with roles they become owner. Linking carries no role.
- **#158 multi-provider host:** the resolver's `ProviderOf(issuer)` seam (4.3). If #158 lands first, 4.3 uses its issuer map; the table does not change.
- **#155 Okta:** add `Provider.Okta` to `LinkedProviders` and its issuer rules; no schema change.
- **Provider specs (#70 to #73):** they reference this issue and keep their text. The Auth0 and Google README sections that say "403 until #154" are updated in the last PR.
- **Member management** (separate, not filed): must call `EnsureUserAsync`-style linking or option B/C; must soft-delete links when it removes a user.

---

## 8. Test plan

Existing conventions: xUnit, EF InMemory (`TenantFixture`), `TenantTestKit`, `JwtTestHost` + `FakeOidcAuthority` for real package validation, `TenantIsolationIntegrationTests` for the gRPC/REST pipeline.

### 8.1 Unit (`MicroZen.Api.Test/Services/Tenancy/` and `.../Security/Identity/`)

`IdentityLinkServiceTests`:

- `Find_NoLink_ReturnsNull`; `Find_LiveLink_ReturnsOwnerUserId`.
- `Find_SoftDeletedLink_ReturnsNull`; `Find_OwnerSoftDeleted_ReturnsNull`.
- `Find_SameSubjectOtherIssuer_ReturnsNull`; `Find_SameSubjectOtherProvider_ReturnsNull`; `Find_SubjectDiffersByCase_ReturnsNull`.
- `Ensure_NoLink_CreatesUserAndLink_WithServerGuid` (the Guid is not derived from `sub`; `Email` = claim or empty; audit fields set; no organizations).
- `Ensure_ExistingLink_ReturnsSameUser_NoNewRows` (call twice, one `OrganizationUser`, one link).
- `Ensure_OwnerSoftDeleted_RetiresStaleLink_CreatesFreshUser_NoOldMemberships`.
- `Ensure_TwoIdentitiesSameEmail_CreatesTwoUsers` (email never links).
- **Uniqueness race.** InMemory does not enforce indexes (see `OrganizationUser_UserId_HasUniqueIndexOverLiveRows` for the existing workaround). Two tests: (a) pin the model: unique index on `(Provider, Issuer, Subject)` with filter `"DeletedOn" IS NULL`; (b) `Ensure_LosesRace_RetriesAndReturnsWinner`: an EF `SaveChangesInterceptor` on the first `SavingChangesAsync` inserts the winner through a second context and throws `DbUpdateException`; `Ensure` must return the winner's `UserId` and leave one user and one link. A second consecutive failure must propagate.

`CallerIdentityResolverTests` (resolver with a fake `IIdentityLinkService`, principals built by hand):

- Guid `sub` -> `UserId`, link service never called.
- `UserIdClaims = ["oid","sub"]` with Entra-shaped principal -> `oid`, link service never called (Entra regression).
- Auth0 `sub` + `iss`, host `auth0`, link exists -> `UserId` from the link.
- Same, no link -> `Unlinked = (Auth0, iss, sub)`, `UserId` null.
- Google, `iss = accounts.google.com` and `iss = https://accounts.google.com` -> same normalized `Issuer`.
- Host `cognito`, `supabase`, `entra` with a non-Guid `sub` -> null, link service never called.
- `sub` = `abc@clients`, and `gty = client-credentials` -> null.
- Missing `iss`, missing `sub`, `sub` 513 chars, `iss` 513 chars -> null.
- Memoization: two calls in one scope -> one link lookup.
- Existing `IdentityAndBootstrapTests` pure-parser cases still pass unchanged (`GetUserId(ClaimsPrincipal)`).

`OrganizationsServiceLinkTests`:

- Unlinked Google caller, `UpsertOrganization(Id = 0)` -> organization created, caller is its only member, one link exists, a second call by the same caller creates a second org for the same user (no second user).
- Unlinked Google caller on `GetOrganization`, `GetClient`, `GetOrganizationUsers`, `DisableOrganization` -> `PermissionDenied`, and **no** `OrganizationUser` or link row is created.
- Unlinked caller `UpsertOrganization(Id = 5)` (non-zero) -> `PermissionDenied`, nothing created.

### 8.2 Integration with the fake JWKS harness

Extend `JwtTestHost` (test code only) with an optional scoped InMemory `MicroZenContext` + the real `CallerIdentityResolver` and `IdentityLinkService`, and a `/provision` and `/whoami-linked` pair that call `ResolveAsync` / `EnsureUserAsync` on the validated principal. Keep the existing `/whoami` pure endpoint for the old tests.

- `Auth0LinkIntegrationTests`: a really validated Auth0 token (`FakeOidcAuthority`, `sub = auth0|abc123`) -> `/whoami-linked` returns "unlinked"; after `/provision` it returns the new Guid; a second token with a new `jti` and the same `sub` returns the same Guid; a token with `sub = auth0|other` returns a different Guid; same `sub` from a second authority with a different issuer is a different user (issuer spoofing).
- `GoogleLinkIntegrationTests`: the same with a 21-digit `sub`, and both `iss` spellings resolve to one user.
- Email never links: a Google token with `email` equal to an existing member's stored email and a new `sub` -> new user, no access to that member's organizations.
- Machine token on an Auth0 `ClientCredentials` host (`sub = client@clients`) -> 401 from the package before the resolver; resolver unit test covers the in-process case.
- Guid workaround unchanged: Auth0 host with `MicroZen:UserIdClaims:0` = namespaced claim and the claim present -> that Guid, no link row written.
- Regression for `Auth0IdentityTests.UserToken_Auth0Subject_ResolverReturnsNull` and `GoogleCallerIdentityTests`: the pure `/whoami` still returns `"null"` (the Guid parser did not start accepting non-Guid values).

### 8.3 Cross-tenant denial end to end (`MicroZenApiFactory`, real pipeline)

`TenantIsolationIntegrationTests` gets a variant with two non-Guid callers (Google A, Auth0 B), each provisioned via `UpsertOrganization(Id = 0)`:

- A creates org A and a client; B creates org B and a client.
- B calling A's `GetOrganization`, `GetClient`, `UpdateClient`, `DeleteClient`, `GetClientApiKeys`, `GetOrganizationUsers` -> `PermissionDenied` on every route in `CrossTenantRoutes()`.
- A reading its own data works. A non-existent id is `NotFound`.
- An unprovisioned third non-Guid caller gets `PermissionDenied` on every route and sees no data.

### 8.4 Prove the new tests are meaningful

For each, revert the guard, run only that test, confirm it fails, restore:

1. Remove `Issuer` from the `FindUserIdAsync` predicate -> issuer-spoofing and `SameSubjectOtherIssuer` tests fail.
2. Remove the `OrganizationUser.DeletedOn == null` half of the identity filter -> `Find_OwnerSoftDeleted_ReturnsNull` fails.
3. Make the resolver fall back to `email` to find an `OrganizationUser` -> the email test fails.
4. Skip the `@clients`/`gty` check -> the machine-token resolver test fails.
5. Remove the retry in `EnsureUserAsync` -> `Ensure_LosesRace_RetriesAndReturnsWinner` fails.
6. Let `RequireUserIdAsync` return a default Guid for `Unlinked` -> the "no row created on denied RPC" tests fail.
7. Remove the stale-link retirement step -> `Ensure_OwnerSoftDeleted_RetiresStaleLink...` fails (unique violation in the interceptor-based variant, or a duplicate-live-link assertion).

### 8.5 Gate

`dotnet build`, `dotnet test core/csharp/MicroZen.Core.sln`, `npx nx format:check`, `dotnet format --verify-no-changes`. CI is the authority (local builds from a scratch clone can fail on macOS xattrs).

---

## 9. Work split (implementable code PRs)

Order matters; each PR is green on its own. All carry a conventional-commit title and are linked to the issue before merge (the closing keyword goes on the PR that lands the last piece, or on the epic PR; child PRs into a non-default branch do not link).

| PR  | Title (conventional)                                                              | Content                                                                                                                                                                                                       | Depends on             |
| --- | --------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ---------------------- |
| 1   | `feat(api): add OrganizationUserIdentity table and migration (#154)`              | Entity, config, `DbSet`, query filter, migration + snapshot, model tests (index, filter, FK, no encryption).                                                                                                  | none                   |
| 2   | `refactor(api): make caller identity resolution async (#154)`                     | `ResolveAsync`, `CallerResolution`, `RequireUserIdAsync`, scoped registration, all call sites, test fakes. No behavior change; every existing test passes unmodified except the fake and `await`.             | none (parallel with 1) |
| 3   | `feat(api): resolve and provision non-Guid callers through identity links (#154)` | `IIdentityLinkService` + implementation, resolver link step, `UpsertOrganization` provisioning, unit tests, harness extension, integration tests, cross-tenant tests, regression proofs (8.4).                | 1, 2                   |
| 4   | `docs(all): lift the 403 note for Auth0 and Google, wire hosting (#154)`          | README paragraphs in `MicroZen.Auth.Auth0` and `MicroZen.Auth.Google`, one-line pointer in the #79 spec, and (Q8) the `auth0` and `google` cases in `Program.cs` with `ProviderSwitchTests`. `Resolves #154`. | 3                      |

PR 2 touches the same four services as any in-flight #145 role work; rebase accordingly.

---

## 10. Risks

| #   | Risk                                                                                                                      | Mitigation                                                                                                                                       |
| --- | ------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------ |
| R1  | Resolver becomes async and scoped; a missed call site keeps the old sync behavior.                                        | Remove the sync member from the interface (compile error at every site). PR 2 is behavior-neutral and reviewed alone.                            |
| R2  | One extra indexed query per request for non-Guid callers.                                                                 | Indexed unique lookup; Guid callers pay nothing; per-scope memoization. No cross-request cache so revocation is immediate.                       |
| R3  | Two concurrent first logins.                                                                                              | Unique indexes on link and on live `OrganizationUsers.UserId` + one retry (8.1 race test).                                                       |
| R4  | An IdP recycles a `sub` and the new holder inherits a live link.                                                          | Providers document non-reuse; user removal retires links; stale-link retirement. Residual and accepted.                                          |
| R5  | A user who logs in through Google and later through Auth0 becomes two separate users with separate organizations.         | Accepted. Joining accounts needs option B (explicit link with proof of both identities), a separate issue.                                       |
| R6  | Self-serve user and organization creation by any holder of a valid token (#79 Q3).                                        | Accepted. Rate limits later.                                                                                                                     |
| R7  | `Guid.CreateVersion7()` availability.                                                                                     | .NET 9+ API; the project targets .NET 10. Use `Guid.NewGuid()` if the target is lower.                                                           |
| R8  | Without Q8 wiring, no `MicroZen.Api` host can run Auth0 or Google, so the feature is untestable end to end in production. | PR 4 adds the two `Program.cs` cases (Q8). Tests use `JwtTestHost` regardless.                                                                   |
| R9  | Link rows in an existing scratch/dev database from earlier local migrations.                                              | None needed; migration is additive. Dev databases are disposable.                                                                                |
| R10 | A token-claim Guid wins over the link (4.4), so an IdP that lets users edit that claim allows impersonation.              | Not new (the Auth0 README already says use `app_metadata`, never `user_metadata`). Link path uses only `sub` and `iss`, which users cannot edit. |

---

## 11. Open questions for Ben (each with a recommended default)

| #   | Question                                                                                                         | Recommended default                                                                                                                                                                               |
| --- | ---------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Q1  | How is an identity linked first: auto-provision at first org create (A), explicit link RPC (B), invite (C)?      | **A.** B and C are separate issues that reuse the table.                                                                                                                                          |
| Q2  | Should a new login with no link be allowed to create a user at any RPC, or only at `UpsertOrganization(Id = 0)`? | **Only org creation.** Every other RPC is `PermissionDenied` and creates nothing.                                                                                                                 |
| Q3  | Should a person be able to join a Google and an Auth0 identity to one user now?                                  | **No.** Two identities are two users until option B exists. The schema already allows several links per user.                                                                                     |
| Q4  | Auto-provision is open to any holder of a valid token for a registered client. Add a limit now?                  | **No** (same as #79 Q3).                                                                                                                                                                          |
| Q5  | Cache links across requests?                                                                                     | **No.** Per-scope memo only, so a removed user is cut off at once.                                                                                                                                |
| Q6  | Column width for `Issuer` and `Subject`.                                                                         | **512 each**, longer values rejected as unmappable.                                                                                                                                               |
| Q7  | `ON DELETE` for the link FK.                                                                                     | **Cascade.** No hard deletes exist; soft delete is the normal path.                                                                                                                               |
| Q8  | Add `auth0` and `google` cases to the `Program.cs` provider switch in PR 4 so a host can run them?               | **Yes, minimal single-provider cases in PR 4.** Without them the feature has no production host. If you prefer to wait for #158, PR 4 becomes docs only and the link code stays inert until #158. |
| Q9  | Update `OrganizationUser.Email` from the token on later logins?                                                  | **No** in this issue. Store at creation only; member management owns profile data.                                                                                                                |
| Q10 | Entity base class for a table with no proto message: `BaseEntity<Empty>`, or a new message-free base?            | **`BaseEntity<Empty>`.** No change to `BaseEntity` for one entity.                                                                                                                                |

---

## 12. Acceptance

- [ ] A validated Auth0 user token and a validated Google ID token, each with a non-Guid `sub`, can call `UpsertOrganization(Id = 0)`, get a new `OrganizationUser` (server Guid) and a live `OrganizationUserIdentity`, and then read and change only their own organization's data.
- [ ] The same callers before provisioning get `PermissionDenied` on every other RPC, and no rows are created by a denied call.
- [ ] Another organization's data is `PermissionDenied` for these callers on every route in the cross-tenant list; a missing id is `NotFound`.
- [ ] Unique index `(Provider, Issuer, Subject)` filtered to live rows exists in the migration and the model; soft-deleted links and links of soft-deleted users do not resolve.
- [ ] The same `sub` under another issuer or provider is a different identity; Google's two `iss` spellings are one identity.
- [ ] `email` is never used to find or link a user; machine tokens never link or provision.
- [ ] Guid callers (Cognito, Supabase, Entra with `oid`, Auth0 with a `UserIdClaims` Guid) behave as before and cause no link query.
- [ ] `ICallerIdentityResolver` lookup is async; `Program.cs` registers it scoped; no `RequireUserId` sync call remains.
- [ ] The uniqueness race is covered (model pin + interceptor retry test), and each regression test in 8.4 was shown to fail on broken code.
- [ ] No backfill or data migration; no new NuGet package; no proto change; no `FindAsync` on the new table; no type named `*Context` except EF.
- [ ] `dotnet test core/csharp/MicroZen.Core.sln`, `npx nx format:check` and CI are green.
