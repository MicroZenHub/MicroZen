# Spec: #79 - Per-organization authorization for Clients, Organizations, OrganizationUsers

Issue: MicroZenHub/MicroZen [#79](https://github.com/MicroZenHub/MicroZen/issues/79)
Follows: #47 (merged, PR #87: `[Authorize]` + auth middleware), #55 (merged, PR #96: soft-delete query filters), #136 (merged: explicit API key generation).
Supersedes: `.kiro/specs/must-fix-79/spec.md`. That draft predates #46 and #55 and assumes a fixed-IV cipher. Where the two disagree, this file wins. The old file should be deleted or marked superseded in the implementing PR.
Base checked: `origin/main` @ `16d19ee`.
Scope: `core/csharp/MicroZen.Api` (+ tests). .NET only. No `TargetFramework` change. No proto change.

> SPEC ONLY. This document contains no production code changes.

---

## 1. Problem

After #47 every Client / Organization / OrganizationUser RPC needs an authenticated, in-scope caller. It does not check that the caller belongs to the organization that owns the data. Any valid token can read, change or delete any org's clients, OAuth2 secrets, API keys and member list.

Quoted from current code (nothing reads a claim anywhere in `MicroZen.Api`):

```csharp
// ClientsGrpcService.cs
// TODO - Add [Policy(typeof(Client), Permission.Read)] attribute to block access if user is not in the organization for this client
public override async Task<ClientMessage> GetClient(ClientRequest request, ServerCallContext context) =>
    (await db.Clients.Include(c => c.OAuth2Credentials).Include(c => c.AllowedClientOAuth2Credentials)
        .FirstOrDefaultAsync(c => c.Id == request.Id))?.ToMessage() ?? throw new RpcException(...NotFound...);
```

```csharp
// OrganizationUsersService.cs
// TODO - Add [Policy(typeof(OrganizationUsers), Permission.Read)] attribute ...
.Where(ou => ou.Organizations.Any(o => o.Id == request.OrganizationId))   // any caller, any org id
```

What exists today for the "policy" idea (the issue says it does not exist; a stub does, and it cannot work):

- `Security/Policies/Permission.cs`: enum `Manage, Read, Update, Create, Delete`.
- `Security/Policies/PolicyAttribute.cs` + `PolicyFilter<T>`: an MVC `TypeFilterAttribute` / `IAsyncAuthorizationFilter`. MVC filters do not run for gRPC service methods. The filter also looks up an `IPolicy<T>` service, and `IPolicy<T>` is an empty interface with no implementation registered. It is dead code.
- Decision: do not revive the `[Policy(...)]` attribute. The check needs the resource id from the request body, which a declarative attribute cannot see. See 4.3.

Facts checked in code that shape the design:

1. **`OrganizationUser.UserId` is NOT encrypted.** The entity says `[EncryptColumn] public Guid UserId`, but `ModelBuilderExtension.UseEncryption` skips every property whose `ClrType != typeof(string)`. The model snapshot has `b.Property<Guid>("UserId")`. So `UserId` is a plain `uuid` column and equality lookups work. Issue blocker 3 does not apply. Do not hand-roll an encrypted-lookup path. `Email`, `FirstName`, `LastName` are encrypted strings with a random IV (#46), so they cannot be queried by equality. Never key tenancy on them.
2. **Nothing creates an `OrganizationUser`.** `grep "new OrganizationUser"` finds no non-test construction, `CreateOrganizationUser` / `UpdateOrganizationUser` / `RemoveOrganizationUser` exist in `organization-user.proto` but `OrganizationUsersService` overrides only `GetOrganizationUsers` (the others return gRPC `Unimplemented` from the base class), and `Functions.MigrateAndSeedDevDataOnStart` seeds an org + client with **no** members. Today there are zero memberships anywhere. Enforcing this check without a bootstrap and a data backfill locks every user out. See 4.7 and section 8.
3. **The API only accepts user tokens.** `Program.cs` calls `AddMicroZenCognito(policies, OAuth2GrantType.AuthorizationCodeWithPKCE)`. `CognitoAuthProvider` routes that to `AddAuthorizationCodeJwtBearer` -> `LazyBearer.Configure(..., machineToken: false, ...)`, and `TokenUse.Require` rejects any token whose `sub` is empty or equals `client_id`. A Cognito client-credentials token never reaches a service method on this API.
4. **The `X-API-Key` path to the authority is not wired.** `MicroZen.Core.Initialization.AddMicroZenCore` sends only an `X-API-Key` header when it polls `GetClientIdFromApiKey` and `GetAllowedOAuthClientCredentials`. Program.cs registers `Constants.APIKeyAuthPolicy` ("APIKey"), but no service or method uses `[Authorize(Policy = ...)]`, `APIKeyHandler` is never registered with DI, and `[Authorize]` on each service applies the default policy (JWT bearer + scope `api/read`). A package consumer that has only an API key therefore cannot pass auth on those two RPCs today. This is outside #79, but #79 must not make it worse or hide it. See 4.6.
5. **Soft delete.** `MicroZenContext` has `HasQueryFilter(e => e.DeletedOn == null)` on `Client`, `Organization`, `ClientAPIKey`, `OrganizationUser`. Filters apply to navigations inside a query, including `ou.Organizations`. `FindAsync` ignores them. `IgnoreQueryFilters()` turns them off for the whole query including navigations.
6. **No role model.** Membership is the only relation (join table `OrganizationUserOrganization`). `Permission` has five values but nothing assigns them. v1 therefore treats every member as having every permission.

---

## 2. Identity -> organization mapping

### 2.1 Rule

```
JWT  --(sub, parsed as Guid)-->  callerId  --(OrganizationUser.UserId == callerId, DeletedOn == null)-->  OrganizationUser
     --(OrganizationUserOrganization)-->  Organizations where DeletedOn == null  =  caller's org set
```

- Claim: the raw `sub`. `Initialization.AddMicroZenAuth` runs `JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.Clear()`, so `sub` arrives as `"sub"`. Fall back to `ClaimTypes.NameIdentifier` because `TokenUse.IsExpectedKind` already accepts both and `MicroZenApiFactory.TestAuthHandler` uses `NameIdentifier`.
- Parse with `Guid.TryParse`. Missing or unparsable -> caller is "unmappable" (see 6).
- Same `sub` appears on both Cognito ID tokens and access tokens, so either token type maps to the same user.
- Authorization never looks at `email`, `cognito:username`, `cognito:groups` or `custom:*` claims.

### 2.2 Per provider

| Provider | `sub` shape | Works in v1? | Note |
| --- | --- | --- | --- |
| AWS Cognito (user pool) | UUID, unique per user within a pool | Yes | Both ID and access tokens. M2M tokens: `sub` = client id, rejected earlier by `TokenUse` (fact 3). |
| Supabase (#70) | UUID = `auth.users.id` | Yes | Supabase user JWT. Its `anon` and `service_role` keys are also JWTs but carry no UUID `sub` (role claim only), so they map to "unmappable" and are denied. |
| Entra (#71) | `sub` is pairwise per app, not a Guid for the user. `oid` is the stable Guid. | Needs a mapping | Provider package must expose the right claim (see 2.3). |
| Auth0 (#72) | `auth0\|<id>` string | Needs a mapping | Not a Guid. |
| Google (#73) | numeric string | Needs a mapping | Not a Guid. |

### 2.3 Where the provider difference lives

`IMicroZenAuthProvider` (MicroZen.Core) gets no new method in this issue (keeps #79 off the package surface; #70 to #73 are in flight). Instead:

- `MicroZen.Api` defines one resolver, `ICallerIdentityResolver` (API layer, section 4.2), configured with an ordered list of claim names. Default `["sub", ClaimTypes.NameIdentifier]`.
- Config key `MicroZen:UserIdClaims` (array) may override it. Entra's package or deployment can set `["oid"]`. This is a shortcut: one claim list for all issuers, not per issuer.
- Providers with non-Guid subjects (Auth0, Google) need a link table (`OrganizationUserIdentity(Provider, Issuer, Subject) -> OrganizationUserId`). That is a later issue. v1 documents the limit and fails closed (unmappable caller, 403).

### 2.4 Issuer is not part of the key (known limit)

`OrganizationUser.UserId` stores a bare Guid. The pool/issuer that produced it is not stored. With Guid subjects from trusted issuers this is acceptable. If two allowed issuers could mint the same `sub`, they would share a membership. Cognito and Supabase generate random UUIDs and the issuer list comes from the MicroZen registry (`MicroZenOAuth2State`). Record as risk R4.

---

## 3. Rules per RPC

Definitions:

- `callerOrgs` = IQueryable of org ids from 2.1 (not materialized).
- "member of X" = `X.OrganizationId` in `callerOrgs`.
- "Scoped load" = a query that already includes the membership predicate, so a row in another tenant is simply not found (404 behavior, no existence signal).
- Error words are final per 6.

### 3.1 `ClientsGrpcService`

| RPC | Today | Rule |
| --- | --- | --- |
| `GetManyClients` | all clients of `Type` + search | Add `callerOrgs.Contains(c.OrganizationId)` to the existing `predicate`. `total` and the page both come from that same predicate, so paging (#51) stays correct and `NextUrl` is unchanged. Zero orgs -> empty list, `Total = 0`. |
| `GetClient` | by id | Scoped load. Not found or not member -> `NotFound("Client not found.")`. |
| `GetAllowedOAuthClientCredentials` | by id, returns secrets | Scoped load, same error. See 4.6 for the machine/API-key caller. |
| `GetClientIdFromApiKey` | key -> client id, 0 if none | User caller: after the key lookup, return the id only if the key's client is in `callerOrgs`, else `0` (same as "unknown key", so no signal). See 4.6 for the machine caller. |
| `CreateClient` | creates in `request.OrganizationId` | `request.OrganizationId` must be in `callerOrgs`, else `PermissionDenied`. Checked before any insert. `OrganizationId == 0` is denied by the same rule. Also stamp `CreatedBy = callerId`, `ModifiedBy = callerId`. |
| `UpdateClient` | by `request.Id` | Scoped load. Ignore `request.OrganizationId` (today it is not applied on update; keep it that way). A client cannot be moved between orgs through this RPC. Stamp `ModifiedBy`. |
| `AuthorizeClients` | adds credential ids to client's allow-list | Scoped load of the client. Each `authorizedClient.Id` is loaded with `db.OAuth2ClientCredentials.FindAsync(id)`, which has no tenant check. Default: the credential must belong to a client in `callerOrgs`, else `NotFound("Auth Credentials not found.")`. Reason: `GetAllowedOAuthClientCredentials` returns `ClientSecret` for every allowed credential, so allowing a foreign credential would leak another tenant's secret to the caller's service. Open question Q5. |
| `DisallowClients` | removes ids from allow-list | Scoped load of the client. The removal already runs on that client's own list, so ids that are not on it are ignored. |
| `DeleteClient` | `FindAsync` + soft delete | Replace `FindAsync` with a scoped `FirstOrDefaultAsync`. Not found / not member -> `NotFound`. Stamp `DeletedBy = callerId` (resolves the existing `// TODO - Assign client.DeletedBy from User ID claims`). |

### 3.2 `OrganizationsService`

| RPC | Today | Rule |
| --- | --- | --- |
| `GetOrganization` | `FirstOrDefaultAsync` by id | Add `o.OrganizationUsers.Any(u => u.UserId == callerId && u.DeletedOn == null)`. Not found or not member -> `NotFound("Organization not found")`. |
| `GetOrganizations` | all orgs + search | Restrict to `o.Id` in `callerOrgs`. Search predicate unchanged and combined with AND. |
| `UpsertOrganization`, `request.Id == 0` | create | Create + bootstrap membership (4.7). Any authenticated, mappable caller may create an org (Q3). |
| `UpsertOrganization`, `request.Id != 0` | `AnyAsync(id)` then update, else falls through to create | Scoped load. Found -> update, stamp `ModifiedBy`. Not found or not member -> `NotFound`. **Behavior change:** a non-zero id that does not exist no longer silently creates a new org (today it creates one and ignores the id). This is needed so a foreign id and a missing id look the same. Q6 asks whether anything relies on the old behavior. |
| `DisableOrganization` | `FindAsync` | Replace with scoped `FirstOrDefaultAsync`. Not found / not member -> `NotFound`. Stamp `DeletedBy`. |
| `EnableOrganization` | `IgnoreQueryFilters()` by id | The org is soft-deleted, so the membership check cannot use the filtered navigation. Query: `db.Organizations.IgnoreQueryFilters().Where(o => o.Id == id && o.OrganizationUsers.Any(u => u.UserId == callerId && u.DeletedOn == null))`. The explicit `u.DeletedOn == null` is required because `IgnoreQueryFilters()` also switches off the filter on `OrganizationUsers`; without it a soft-deleted user could re-enable an org. Not found / not member -> `NotFound`. Stamp `ModifiedBy`, clear `DeletedOn` and `DeletedBy`. |

### 3.3 `OrganizationUsersService`

| RPC | Rule |
| --- | --- |
| `GetOrganizationUsers` | `request.OrganizationId` must be in `callerOrgs`, else `NotFound("Organization not found")`. (Same message as `GetOrganization`.) Users returned are those of that org with `DeletedOn == null`. |
| `CreateOrganizationUser`, `UpdateOrganizationUser`, `RemoveOrganizationUser` | Not implemented today (base class returns `Unimplemented`). They stay unimplemented in #79. When they are built, each requires the target org (`CreateOrganizationUser`/`UpdateOrganizationUser`: the org(s) in the message; `RemoveOrganizationUser`: the org membership being removed) in `callerOrgs`, and must not let the last member remove themselves (lockout). Out of scope here; list as a follow-up. |

### 3.4 `ClientApiKeysService` (the issue title omits it, the TODO comments in it point at the same gap)

Key secrecy alone is not a tenant boundary: `RequestClientApiKey` returns a usable key, and `Update` / `Disable` take the key string.

| RPC | Rule |
| --- | --- |
| `RequestClientApiKey` | Scoped load of `request.ClientId` (client must be in `callerOrgs`) else `NotFound("Client not found.")`. Today there is no client check at all and `ClientId` can point at a non-existent client. Stamp `CreatedBy` / `ModifiedBy`. |
| `UpdateClientApiKey` | Load key with `WhereValid()` **and** `k.Client.OrganizationId` in `callerOrgs`. Else `NotFound("API Key not found")`. Stamp `ModifiedBy`. |
| `DisableClientApiKey` | Same scoped load. Stamp `DeletedBy`. |

No new API key RPCs are added. There is still no "list keys" RPC.

### 3.5 What is not covered

- `GetClient` and `GetAllowedOAuthClientCredentials` return `ClientSecret` to any member (existing behavior; roles are Q4).
- Rate limiting and abuse of "any user can create an org" (Q3).
- Reads of `ClientAPIKey.ApiKey` by members after creation. Not changed.

---

## 4. Where the logic lives

Follow Grpc/HTTP API -> BLL -> Repo. The repo has no BLL or Repo folder today; `Services/*` use `MicroZenContext` directly and `Client.ApplyOAuth2Credentials` is the only "domain" method (on the entity). This spec adds a small BLL and does not introduce a Repo layer (shortcut: the BLL uses `MicroZenContext` like the services do; a Repo layer is out of scope).

Naming: no .NET type ends in `Context` unless it is EF. The existing `MicroZenContext` stays. Use `Resolver`, `Service`, `Scope`.

### 4.1 Layers

```
gRPC service (API)   : reads ServerCallContext -> ClaimsPrincipal, calls BLL, maps result/exception to RpcException
BLL  (Tenancy)       : takes Guid callerId + ids, returns scoped IQueryable / success / "not allowed". No Grpc.Core types.
Data (MicroZenContext): unchanged
```

### 4.2 New types

All under `MicroZen.Api` (namespaces follow folders).

`MicroZen.Api/Security/Identity/ICallerIdentityResolver.cs` (API layer):

```csharp
public interface ICallerIdentityResolver
{
    /// Returns the caller's user Guid from the token, or null when absent/unparsable.
    Guid? GetUserId(ServerCallContext call);
    /// Email claim if present (used only to bootstrap an OrganizationUser row).
    string? GetEmail(ServerCallContext call);
}
```

Implementation reads `call.GetHttpContext().User` and the claim list from 2.3. Registered `AddSingleton`. Services take it by constructor injection. Tests inject a fake (no dependency on how Grpc.AspNetCore stores the HttpContext, and `TestServerCallContext` stays as is).

`MicroZen.Api/Security/Tenancy/ITenantAccessService.cs` (BLL):

```csharp
public interface ITenantAccessService
{
    IQueryable<int> OrganizationIdsOf(Guid userId);               // membership, DeletedOn filters respected
    IQueryable<Client> ClientsFor(Guid userId);                   // db.Clients where OrganizationId in OrganizationIdsOf
    IQueryable<Organization> OrganizationsFor(Guid userId);       // filtered query (soft-deleted excluded)
    IQueryable<Organization> OrganizationsForIncludingDeleted(Guid userId); // for Enable only; adds explicit u.DeletedOn == null
    IQueryable<ClientAPIKey> ApiKeysFor(Guid userId);             // WhereValid + client org in set
    Task<bool> IsMemberAsync(Guid userId, int organizationId, CancellationToken ct = default);
    Task<Organization> CreateOrganizationAsync(Guid userId, string? email, OrganizationMessage request); // 4.7
}
```

Rules for the implementation:

- Returns `IQueryable`, never materialized ids, so Npgsql gets one SQL statement with a subquery. No `ToListAsync` of the id set.
- `OrganizationIdsOf`: `db.OrganizationUsers.Where(u => u.UserId == userId).SelectMany(u => u.Organizations).Select(o => o.Id)`. The default filters drop soft-deleted users and soft-deleted orgs.
- Callers always build on these queries, so a future new RPC cannot forget the filter if it uses `ClientsFor` instead of `db.Clients`.

`ITenantAccessService` is registered `AddScoped` next to `MicroZenContext` in `Program.cs`.

### 4.3 Why not `[Policy(typeof(T), Permission.X)]`

- gRPC services are not MVC controllers. `PolicyFilter` (an MVC `IAsyncAuthorizationFilter`) never runs.
- Policy handlers and `[Authorize(Policy = ...)]` run before the request message is bound, so they cannot see `request.Id` / `request.OrganizationId`.
- A gRPC interceptor could see the request, but it would need a per-RPC map of "which field is which resource type". That is more code than the 15 explicit calls above and hides the rule from the handler.
- The scoped-query approach folds the check into the data read, which also removes the check-then-load race.
- Replace the dead code: delete `PolicyAttribute.cs`, `PolicyFilter.cs`, `IPolicy.cs`. Keep `Permission` only if Q4 decides roles are next; otherwise delete it too. Remove every `// TODO - Add [Policy...]` comment (the check is now in the method) and keep a one-line comment such as `// Tenant check: ITenantAccessService.ClientsFor` where a reader would look for the old TODO.

### 4.4 Service shape (illustrative; not final code)

```csharp
public class ClientsGrpcService(MicroZenContext db, ICallerIdentityResolver caller, ITenantAccessService tenants)
    : MicroZen.Grpc.V1.ClientsGrpcService.ClientsGrpcServiceBase
{
    public override async Task<ClientMessage> GetClient(ClientRequest request, ServerCallContext context)
    {
        var userId = caller.RequireUserId(context);               // throws RpcException(PermissionDenied) when unmappable
        return (await tenants.ClientsFor(userId)
                .Include(c => c.OAuth2Credentials)
                .Include(c => c.AllowedClientOAuth2Credentials)
                .FirstOrDefaultAsync(c => c.Id == request.Id))?.ToMessage()
            ?? throw new RpcException(new Status(StatusCode.NotFound, "Client not found."));
    }
}
```

`RequireUserId` is an extension method in the API layer that calls `GetUserId` and throws. The BLL never throws `RpcException`.

### 4.5 Constructor change

`new ClientsGrpcService(db)` is used in existing tests (`ClientsGrpcServiceTests`, `ClientsGrpcServiceUpdateClientTests`, `ClientsGrpcServiceGetManyClientsTests`, `GetAllowedOAuthClientCredentialsTests`, `GetClientIdFromApiKeyTests`, `OrganizationsServiceTests`, `SoftDeleteQueryFilterTests`, `ClientApiKeysServiceTests`). Each must be updated to pass a fake resolver plus a real `TenantAccessService(db)` and seed a member. No production "allow all" switch is added to ease this. Add a test helper `TenantTestKit` (seed org + `OrganizationUser` + fake resolver) so each existing test changes by about two lines.

### 4.6 Machine and API-key callers (service-to-service)

- **Client-credentials / M2M tokens (Cognito and any provider):** exempt? **No. They act as nothing.** The pipeline already rejects them (fact 3). If a deployment later enables `ClientCredentials` on this API, the token has no Guid `sub`, so `RequireUserId` returns 403 on every RPC in section 3. Machine tokens are never mapped to an org by this issue. Rationale: a client-credentials token authenticates a registered client, and a client is not a member of its own org.
- **The two authority RPCs that MicroZen.Core polls with an API key** (`GetClientIdFromApiKey`, `GetAllowedOAuthClientCredentials`): these are the only RPCs a machine legitimately calls. They are blocked by fact 4 today (the API-key policy is not attached). #79 does not fix that, and does not add org membership as a precondition for the machine path. Recommended follow-up (Q7): attach `Constants.APIKeyAuthPolicy` to those two RPCs by name, register `APIKeyHandler` and `IHttpContextAccessor`, and in those two methods treat the API-key principal as "acting for the key's own client": `GetAllowedOAuthClientCredentials` allowed only when `request.Id == apiKey.ClientId`, `GetClientIdFromApiKey` only for the caller's own key. Until then, #79 implements the user-token rule for both RPCs and leaves the API-key path as it is (denied).
- **Order of work matters:** if #79 ships before Q7 is decided, nothing regresses (the machine path is already not authorized). If someone fixes the API-key path first, they must not do it by adding `[AllowAnonymous]` or by dropping the tenant check.

### 4.7 Org-creation bootstrap (who is the first member)

Problem: a brand-new user has no `OrganizationUser` row (fact 2), so their `callerOrgs` is empty, so they could not even create an org they could then see.

Rule for `UpsertOrganization` with `request.Id == 0`:

1. Resolve `callerId` (required) and `email` (optional claim `email`).
2. In one `SaveChangesAsync` (one DB transaction):
   - Find the caller's `OrganizationUser` (`UserId == callerId`). If none, create it: `UserId = callerId`, `Email = email ?? string.Empty`, `Organizations = []`.
   - Create the `Organization` and add it to that user's `Organizations`.
   - Stamp `CreatedBy`/`ModifiedBy` on the org.
3. Return the org message as today.

Notes:

- First member = the creating user. Every later member must be added by a member; the RPCs for that are not built (`CreateOrganizationUser` is `Unimplemented`). Until they are, an org has exactly one member. This is intended and listed in section 9 (Q1) because Bo may want invite flow before rollout.
- `OrganizationUser.Email` is `required` and encrypted. Cognito ID tokens carry `email`; Cognito access tokens do not; Supabase user JWTs do. If absent, store `string.Empty` (non-null, satisfies `required`) and do not fail the create. Q2.
- Race: two concurrent first-time creates for the same user would insert two `OrganizationUser` rows. Add a unique index (section 7) so the second insert fails; the service retries once by re-reading the row.
- The user sees only orgs they created. There is no join-by-id path.

---

## 5. Soft-delete interaction (#55)

- Use `FirstOrDefaultAsync` on the scoped queryables for every by-id read and write. Remove the remaining `FindAsync` calls on tenant-owned tables: `OrganizationsService.DisableOrganization`, `ClientsGrpcService.DeleteClient`. (`db.OAuth2ClientCredentials.FindAsync` in `AuthorizeClients` is replaced by a scoped query in 3.1; that table has no filter, but it has no tenant check either.) `FindAsync` resolves from the change tracker and never applies filters or the tenant predicate.
- A soft-deleted org drops out of `callerOrgs`, so its clients, API keys and member list become `NotFound` to everyone until it is re-enabled. This matches the intent of #55. Add a test.
- A soft-deleted `OrganizationUser` loses all access. Test: caller whose row has `DeletedOn` set gets empty lists and `NotFound`.
- `EnableOrganization` is the only path that uses `IgnoreQueryFilters()`. It re-applies the user filter by hand (3.2). Test the soft-deleted-user case explicitly.
- Write-then-read-back: audit every path that reads a row right after soft-deleting it (the #55 lesson). `DeleteClient` and `DisableOrganization` build their response from the in-memory entity, so they are fine. Tests that read a deleted row after the call must use `IgnoreQueryFilters()` and a fresh `MicroZenContext`.
- In tests, read through a fresh `MicroZenContext` per call so the change tracker does not satisfy a read that the filter or tenant predicate should have hidden (learned in #55).

---

## 6. Error semantics

| Situation | Status | Message |
| --- | --- | --- |
| No/invalid token | `Unauthenticated` (401) | from the auth middleware, unchanged |
| Valid token, but no Guid `sub` (machine token, `anon`/`service_role`, Auth0/Google until mapped) | `PermissionDenied` (403) | `"Caller identity is not recognized."` |
| Valid, mappable caller, but not in any org | normal flow: lists are empty, by-id calls are `NotFound`, create-in-org is `PermissionDenied` | |
| By-id read/update/delete/enable/disable on a resource in another tenant | **`NotFound`** | same text as a missing id |
| Resource id does not exist | `NotFound` | same text |
| `CreateClient` with an `OrganizationId` the caller is not in (or does not exist) | `PermissionDenied` | `"Not a member of the organization."` |

Why `NotFound` for by-id: the response must not tell a caller whether id 7 exists in someone else's tenant. A guess-the-id probe then sees the same answer for "exists elsewhere" and "does not exist". The older spec offered either; this one picks `NotFound`.

The create case is the exception: the caller supplied an org id, not a resource id, and the same `PermissionDenied` is returned whether or not that org exists, so existence still does not leak.

HTTP JSON transcoding maps these to 404 / 403 / 401. `MicroZen.Web` must treat 404 on a by-id read as "gone or not yours" (not verified in this spec; confirm in the web repo before release).

Cost of choosing `NotFound`: the issue's acceptance wording says "cannot read/modify org B's data". `NotFound` satisfies it. Tests assert `NotFound` (or empty list), not `PermissionDenied`, for every by-id cross-tenant case.

---

## 7. Migration and data impact

- **Schema:** one migration. Add a unique index on `OrganizationUsers.UserId` filtered to `"DeletedOn" IS NULL` (Npgsql `HasFilter`). Reason: the bootstrap in 4.7 creates `OrganizationUser` rows and must not create duplicates for one Guid. `UserId` is a plain uuid so a plain index works. Before applying in a shared DB: `SELECT "UserId", count(*) FROM "OrganizationUsers" WHERE "DeletedOn" IS NULL GROUP BY 1 HAVING count(*) > 1;` must return nothing. If it does, dedupe first. Back up the DB before the migration, per the project rules.
- **Query-only changes** (filters, scoped queries) need no migration.
- **Existing data:** no code path ever created a membership (fact 2). On the day this ships, every existing organization has zero members and is invisible to everyone. The rollout must include a one-off backfill (section 8, step 4): insert the intended owner's `OrganizationUser` (`UserId` = their token `sub`) and link rows in `OrganizationUserOrganization` for each existing org. Provide this as a documented SQL script in the PR description or `scripts/`, not as a startup side effect. Owner mapping is Q1.
- **Dev seed:** `MigrateAndSeedDevDataOnStart` seeds org 1 without a member. Add an optional `SeedDevData:UserId` config value (a Guid, the developer's Cognito/Supabase `sub`) that seeds one `OrganizationUser` linked to org 1. When unset, log a warning that seeded data will be invisible. Update `scripts/seed-db.sh` and `.env.example` if they mention seeding.
- **Audit columns:** `CreatedBy`/`ModifiedBy`/`DeletedBy` are `Guid?` on `BaseEntity` and already exist. No schema change. Existing rows stay null.
- **`MicroZen.Web` impact:** a new user now lists zero clients and zero orgs until they create an org. The dashboard needs an empty state that offers "create organization". Track in the web repo; not part of this PR.

---

## 8. Rollout order

1. Land this spec (docs only).
2. Decide Q1 to Q7 (section 9).
3. Implementation PR (one PR, resolves #79): resolver + `TenantAccessService` + all RPC changes + tests + migration + seed change + dead-policy deletion. Do not split the RPCs across PRs: a half-protected service is the worst state to merge. Targets `main`; CI (`scripts/check.sh`) green.
4. Before deploying to any shared environment: run the backfill (section 7), then deploy. If deployed first, the dashboard shows nothing until the backfill runs. Rollback path: revert the PR; no data is lost (the new index and any new `OrganizationUser` rows are harmless to the old code).
5. After deploy: smoke test with two real users in two orgs (one cross-tenant GET must return 404).
6. Follow-ups (separate issues): member management RPCs (3.3), roles/permissions (Q4), API-key path for MicroZen.Core (Q7), identity link table for non-Guid providers (2.3).

Dependencies / conflicts with other work:

- Touches the same service files as any open PR on `ClientsGrpcService`, `OrganizationsService`, `ClientApiKeysService`. Rebase on `main` at implementation time. Merged work this builds on: #55 (filters), #51 (paging), #50 (search), #136 (API key generation).
- #70 (Supabase), #71 (Entra), #72 (Auth0), #73 (Google): each must produce a Guid-mappable claim (2.2). #70 needs no change to this spec if its tokens carry a UUID `sub`. Entra needs `MicroZen:UserIdClaims = ["oid"]` or its package must set it.
- `MicroZen.Web` (separate repo): empty-state UX and 404 handling (section 6, section 7).
- #74/#75 roadmap items are not affected.

---

## 9. Test plan

Conventions to match: xUnit, GIVEN / WHEN / THEN comments, EF Core InMemory with a unique database name and `EncryptionKey` set, fresh `MicroZenContext` per call, `Xunit.Assert` statics. Existing `ServiceAuthorizationTests` + `MicroZenApiFactory` for the end-to-end layer.

### 9.1 Unit tests (service level, `MicroZen.Api.Test/Services/Tenancy/`)

Seed: org A, org B; user U1 in A only; user U2 in B only; user U0 with no `OrganizationUser` row; a client, an OAuth2 credential, an API key in each org. A fake `ICallerIdentityResolver` returns the chosen caller Guid. Run each RPC as U1 against org B data (deny) and org A data (allow).

Cross-tenant denial, one test per RPC (all must fail on unfixed code, see 9.4):

- `GetClient(B)`, `GetAllowedOAuthClientCredentials(B)`, `UpdateClient(B)`, `DeleteClient(B)`, `AuthorizeClients(B)`, `DisallowClients(B)` -> `NotFound`; and the B row is unchanged afterward (re-read through a fresh context: name, `DeletedOn`, allow-list).
- `GetClientIdFromApiKey(B's key)` -> `0`.
- `CreateClient(OrganizationId = B)` -> `PermissionDenied`, and no row inserted. `OrganizationId = 0` and a non-existent org id -> `PermissionDenied`.
- `AuthorizeClients(client in A, credential from B)` -> `NotFound`, and A's allow-list is unchanged.
- `GetManyClients` as U1 -> only A's clients, `Total` equals A's count, paging (`page`, `skip`, `NextUrl`) computed over A only, search term does not surface B's clients.
- `GetOrganization(B)`, `UpsertOrganization(Id = B)`, `DisableOrganization(B)`, `EnableOrganization(B)` -> `NotFound`; B unchanged. `EnableOrganization(B)` where B is soft-deleted -> `NotFound`.
- `GetOrganizations` as U1 -> only A, with and without `SearchTerm`.
- `GetOrganizationUsers(B)` -> `NotFound`. `GetOrganizationUsers(A)` -> A's members only.
- `RequestClientApiKey(client in B)`, `UpdateClientApiKey(B's key)`, `DisableClientApiKey(B's key)` -> `NotFound`; B's key unchanged.

Owning-org allow (same caller, org A): every RPC above succeeds or returns its normal business result. `DeleteClient` sets `DeletedBy = U1`. `UpdateClient` sets `ModifiedBy = U1`.

Identity edge cases:

- Caller Guid not in any `OrganizationUser` (U0): lists empty, by-id `NotFound`, create-in-org `PermissionDenied`.
- Resolver returns null (no / non-Guid `sub`): every RPC -> `PermissionDenied` with the identity message.
- Caller's `OrganizationUser` has `DeletedOn` set: treated as no access.
- Caller is a member of org A, and A is soft-deleted: A's clients and users are `NotFound`; `EnableOrganization(A)` succeeds and restores access; `EnableOrganization(A)` by a soft-deleted member -> `NotFound`.

Bootstrap:

- U0 calls `UpsertOrganization(Id = 0)`: org created, an `OrganizationUser` row for U0 exists, linked to the org, and `GetOrganizations` as U0 now returns it. A second create by U0 reuses the same `OrganizationUser` (count stays 1).
- Missing `email` claim: row created with empty email; no exception.
- `UpsertOrganization(Id = 12345)` (non-existent, non-zero): `NotFound`, no org created (documents the behavior change, Q6).

`ICallerIdentityResolver` unit tests: `sub` Guid; `sub` non-Guid (null); only `NameIdentifier` present; `MicroZen:UserIdClaims = ["oid"]`; claim order wins.

`TenantAccessService` unit tests: `OrganizationIdsOf` for 0, 1, 2 orgs; a soft-deleted org is excluded; a soft-deleted user is excluded; `OrganizationsForIncludingDeleted` excludes soft-deleted users. Assert the query is a single translatable `IQueryable` by composing it into another query (no `ToList()` inside the service).

### 9.2 Integration tests (`MicroZenApiFactory`, real pipeline)

`TestAuthHandler` today sets `NameIdentifier = "test-user"` for every authenticated request. Extend it: when a header `X-Test-Sub` is present, use that value as the `sub` / `NameIdentifier` claim. Keep the existing header so `ServiceAuthorizationTests` is unaffected.

- Over the JSON transcoding routes, two callers (sub A-user, sub B-user) against data seeded in the factory's InMemory DB: for every route in `ServiceAuthorizationTests.ProtectedEndpoints()` plus the routes added for the other RPCs (`PUT /api/v1/client/{id}`, `POST /api/v1/client/{id}/allow`, `POST /api/v1/client/{id}/disallow`, `PUT /api/v1/organization/{id}/enable`, `GET /api/v1/clients`, `GET /api/v1/organizations`, `GET /api/v1/clients/api-key/{value}`, `GET /api/v1/client/{id}/allowed-clients`, the three API-key routes): A-user against B data -> 404 (or empty 200 for lists), A-user against A data -> 2xx. This catches a service that was missed in DI wiring.
- Token with no UUID `sub` -> 403.
- Existing tests (`UnauthenticatedCall_IsRejectedWith401`, `AuthenticatedCall_PassesAuthGate`) must still pass. `AuthenticatedCall_PassesAuthGate` uses `test-user` (not a Guid): it asserts "not 401", and 403 satisfies that, so it still passes. Keep it unchanged.

### 9.3 Cognito JWT integration tests (`CognitoJwtIntegrationTests`, `JwtTestHost`, `FakeOidcAuthority`)

Today these prove token validation only. Add a small group proving the **claim reaches the resolver** with a real validated token for the five flows in the existing `Flows` table:

- `TokenSpec.Subject` set to a Guid, a real Cognito-shaped ID token (`token_use = id`) and access token (`token_use = access`): the resolver on the request principal returns that Guid. (Host a minimal endpoint that echoes `ICallerIdentityResolver` output; do not use the real services here.)
- Client-credentials token (`Subject == ClientId`): rejected before the resolver (existing behavior), and the resolver returns null if one is ever fed directly. This pins fact 3 in a test.
- `DefaultInboundClaimTypeMap` is cleared in this host, so the raw `sub` is the claim: assert the resolver sees it without the fallback.

### 9.4 Prove the regression tests are meaningful

Required in the PR description and again in the PR's CI evidence:

1. After writing the tests, temporarily make `TenantAccessService` return unscoped sets (`ClientsFor => db.Clients`, `OrganizationIdsOf => all org ids`, `IsMember => true`). Run the new tests. Every cross-tenant test in 9.1 and 9.2 must fail; list the count that failed. If any cross-tenant test still passes, it is vacuous: fix it.
2. Mutation spot checks, each must be caught by at least one named test: remove the explicit `u.DeletedOn == null` in `OrganizationsForIncludingDeleted`; swap `Disable`'s scoped query back to `FindAsync`; drop the tenant predicate from `GetManyClients`' `total` query only (paging test must fail); drop the credential ownership check in `AuthorizeClients`.
3. Restore the fix and show the same tests pass.
4. Do not edit existing assertions to make them pass. Existing tests change only in how the service is constructed (4.5).

### 9.5 Gate

`scripts/check.sh` (`npx nx format:check`, `npx nx affected -t lint test build`, `dotnet test core/csharp/MicroZen.Core.sln`) green. Note from past runs: local `dotnet build` can be blocked in sandboxed scratch clones; CI on a clean checkout is the authoritative gate.

---

## 10. Risks

| # | Risk | Mitigation |
| --- | --- | --- |
| R1 | **Lockout on deploy.** No memberships exist anywhere (fact 2). | Backfill script before deploy (7, 8). Q1 decides owners. |
| R2 | Under-blocking: a new RPC or a missed `db.Clients` read bypasses tenancy. | RPCs read through `ITenantAccessService`; the 9.2 route-by-route integration test; code review checklist: no `db.Clients` / `db.Organizations` / `db.ClientAPIKeys` / `db.OAuth2ClientCredentials` in `Services/*` except through the service. A cheap guard: an architecture test that scans `Services/*.cs` source for those four `db.X` accesses and fails (shortcut; replaceable by an analyzer). |
| R3 | Over-blocking: legitimate callers get 404. | Owning-org tests (9.1); smoke test after deploy (8.5). |
| R4 | Membership keyed on bare Guid, not (issuer, sub). | Acceptable for Cognito/Supabase UUIDs; revisit with the identity link table when non-Guid providers land. |
| R5 | `IgnoreQueryFilters()` in `EnableOrganization` also disables the user filter. | Explicit `u.DeletedOn == null` + a dedicated test + a mutation check (9.4). |
| R6 | Any member can disable the org, rotate keys, read every client secret (no roles). | Documented. Q4. |
| R7 | Self-serve org creation lets any authenticated user create unlimited orgs. | Documented. Q3. |
| R8 | Behavior change on `UpsertOrganization` with unknown non-zero id (no longer creates). | Q6; test documents it. |
| R9 | Constructor changes break ~8 existing test classes. | `TenantTestKit` helper (4.5). |
| R10 | Consumers of `MicroZen.Core` that poll with only an API key stay blocked (fact 4). | Not caused by #79; tracked as Q7. |
| R11 | N+1 / slow queries. | One SQL statement via IQueryable subquery; unique index on `UserId`; the join table already has `OrganizationUserId` indexed. Add a `Where(UserId)` index check to review. |

---

## 11. Open questions for Bo (each with a recommended default)

| # | Question | Recommended default |
| --- | --- | --- |
| Q1 | Who owns the existing orgs on rollout, and is "creator becomes only member" enough until member-management RPCs exist? | Operator supplies a list of (org id -> owner `sub`) and runs the backfill. Ship #79 first; build member management next. If the dashboard needs invite before release, hold the deploy, not the merge. |
| Q2 | `OrganizationUser.Email` is required. If the token has no `email` claim, create the row with empty email or reject the org create? | Create with empty string; fill it in when member management arrives. |
| Q3 | May any authenticated, mappable user create organizations? | Yes in v1 (needed for bootstrap). Add per-user limits later if abused. |
| Q4 | Do we need roles (owner / admin / member) now? | No. Membership = full access in v1. The `Permission` enum stays only if roles are the next issue; otherwise delete it with the dead policy code. Roles then become a column on the join table. |
| Q5 | May a client in org A allow-list a credential that belongs to org B (cross-org service calls)? | No in v1: credential must be in the caller's orgs. A real cross-org sharing feature would need an explicit invitation flow, because allow-listing exposes the other org's client secret through `GetAllowedOAuthClientCredentials`. |
| Q6 | Does anything rely on `UpsertOrganization` with a non-zero, non-existent id creating a new org? | No (the id is ignored on create). Confirm against `MicroZen.Web` before merge; if it does rely, send `Id = 0` there. |
| Q7 | Fix the API-key path for `MicroZen.Core` polling (attach `APIKeyAuthPolicy`, register `APIKeyHandler`, restrict to the key's own client) in this PR or as its own issue? | Own issue, filed before #79 ships, because it needs a product decision on whether package consumers authenticate with an API key or a bearer token. #79 does not make it worse (4.6). |
| Q8 | Is `NotFound` (not `PermissionDenied`) for cross-tenant by-id calls acceptable to the dashboard and to anyone reading the issue? | Yes (section 6). |
| Q9 | For Entra, Auth0, Google: accept "403 until an identity link table exists", or add the link table to #79? | Accept 403; separate issue per provider rollout (#71 to #73). |

---

## 12. Acceptance

Maps to the issue's acceptance list:

- [ ] A claims-reading convention: `ICallerIdentityResolver` reads the raw `sub` (config-overridable), parses a Guid, fails closed. Used by all four services. Audit fields (`CreatedBy`, `ModifiedBy`, `DeletedBy`) populated where the TODOs sit.
- [ ] A tenant mechanism: `ITenantAccessService` (scoped `IQueryable` approach) enforces the rules in section 3 on every RPC of `ClientsGrpcService`, `OrganizationsService`, `OrganizationUsersService` and `ClientApiKeysService`. List endpoints are scoped to the caller's org set.
- [ ] Issue blocker 3 closed with evidence: `UserId` is an unencrypted `uuid`; tests show the lookup works and is not keyed on any encrypted column.
- [ ] Dead `PolicyAttribute` / `PolicyFilter` / `IPolicy<T>` removed; every `// TODO - Add [Policy...]` comment removed or replaced.
- [ ] Soft-delete interactions behave as in section 5, each with a test, no `FindAsync` left on tenant-owned tables.
- [ ] Org-creation bootstrap (4.7) and the unique-index migration (7), dev seed `SeedDevData:UserId`.
- [ ] Tests in section 9 pass; cross-tenant tests are shown to fail on the unscoped version (9.4) and the result is recorded in the PR.
- [ ] Backfill script + deploy note included for existing data.
- [ ] CI gate green (`scripts/check.sh`).
- [ ] `.kiro/steering/structure.md` line "Per-organization tenant/ownership isolation is not yet implemented (follow-up issue #79)" updated to describe the new behavior.
