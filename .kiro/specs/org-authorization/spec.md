# Spec: #79 - Per-organization authorization for Clients, Organizations, OrganizationUsers

Issue: MicroZenHub/MicroZen [#79](https://github.com/MicroZenHub/MicroZen/issues/79)
Also follows: #144 (merged, PR #146: `X-API-Key` authentication and `IAPIKeyClientResolver`).
Follows: #47 (merged, PR #87: `[Authorize]` + auth middleware), #55 (merged, PR #96: soft-delete query filters), #136 (merged: explicit API key generation).
Supersedes: `.kiro/specs/must-fix-79/spec.md`. That draft predates #46 and #55 and assumes a fixed-IV cipher. Where the two disagree, this file wins. The old file should be deleted or marked superseded in the implementing PR.
Base checked: `origin/main` @ `ff2474a` (includes #146, the `X-API-Key` scheme). Spec updated 2026-12-23 to Ben's decisions (section 11).
Scope: `core/csharp/MicroZen.Api` (+ tests). .NET only. No `TargetFramework` change. No proto change.

> SPEC ONLY. This document contains no production code changes.

> **Decisions (Ben, 2026-12-23).** The app is not live: no backfill, no data migration, no deploy note, no lockout risk; data starts clean. No roles in #79: membership = full access (roles are issue [#145](https://github.com/MicroZenHub/MicroZen/issues/145)). Another organization's data returns `PermissionDenied`, not `NotFound`. 403 for Entra, Auth0 and Google is accepted. Q1 to Q9 are all decided (section 11).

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
2. **Nothing creates an `OrganizationUser`.** `grep "new OrganizationUser"` finds no non-test construction, `CreateOrganizationUser` / `UpdateOrganizationUser` / `RemoveOrganizationUser` exist in `organization-user.proto` but `OrganizationUsersService` overrides only `GetOrganizationUsers` (the others return gRPC `Unimplemented` from the base class), and `Functions.MigrateAndSeedDevDataOnStart` seeds an org + client with **no** members. Today there are zero memberships anywhere. Enforcing this check needs a bootstrap so a new user can create the first org. See 4.7. There is no existing data to migrate (the app is not live, Q1).
3. **The API only accepts user tokens.** `Program.cs` calls `AddMicroZenCognito(policies, OAuth2GrantType.AuthorizationCodeWithPKCE)`. `CognitoAuthProvider` routes that to `AddAuthorizationCodeJwtBearer` -> `LazyBearer.Configure(..., machineToken: false, ...)`, and `TokenUse.Require` rejects any token whose `sub` is empty or equals `client_id`. A Cognito client-credentials token never reaches a service method on this API.
4. **The `X-API-Key` path exists (since #144 / PR #146).** `Program.cs` registers `IAPIKeyClientResolver`, `APIKeyHandler` and the `APIKeyIdentity.Scheme` handler `APIKeyAuthenticationHandler`. `Constants.APIKeyAuthPolicy` uses that scheme. `GetAllowedOAuthClientCredentials` and `GetClientIdFromApiKey` carry `[Authorize(Policy = Constants.APIKeyAuthPolicy)]` and allow only the key's own client. `ClientsGrpcService` has no class-level `[Authorize]`; every other RPC has its own. These two RPCs are not tenant-scoped by user (there is no user). See 4.6.
5. **Soft delete.** `MicroZenContext` has `HasQueryFilter(e => e.DeletedOn == null)` on `Client`, `Organization`, `ClientAPIKey`, `OrganizationUser`. Filters apply to navigations inside a query, including `ou.Organizations`. `FindAsync` ignores them. `IgnoreQueryFilters()` turns them off for the whole query including navigations.
6. **No role model.** Membership is the only relation (join table `OrganizationUserOrganization`). `Permission` has five values but nothing assigns them. #79 therefore treats every member as having every permission (decided, Q4). Roles are tracked in issue #145; the places where a role check attaches are marked `// ROLES(#145)` in this spec.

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

| Provider                | `sub` shape                                                                   | Works in v1?    | Note                                                                                                                                                       |
| ----------------------- | ----------------------------------------------------------------------------- | --------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------- |
| AWS Cognito (user pool) | UUID, unique per user within a pool                                           | Yes             | Both ID and access tokens. M2M tokens: `sub` = client id, rejected earlier by `TokenUse` (fact 3).                                                         |
| Supabase (#70)          | UUID = `auth.users.id`                                                        | Yes             | Supabase user JWT. Its `anon` and `service_role` keys are also JWTs but carry no UUID `sub` (role claim only), so they map to "unmappable" and are denied. |
| Entra (#71)             | `sub` is pairwise per app, not a Guid for the user. `oid` is the stable Guid. | Needs a mapping | Provider package must expose the right claim (see 2.3).                                                                                                    |
| Auth0 (#72)             | `auth0\|<id>` string                                                          | Needs a mapping | Not a Guid.                                                                                                                                                |
| Google (#73)            | numeric string                                                                | Needs a mapping | Not a Guid.                                                                                                                                                |

### 2.3 Where the provider difference lives

`IMicroZenAuthProvider` (MicroZen.Core) gets no new method in this issue (keeps #79 off the package surface; #70 to #73 are in flight). Instead:

- `MicroZen.Api` defines one resolver, `ICallerIdentityResolver` (API layer, section 4.2), configured with an ordered list of claim names. Default `["sub", ClaimTypes.NameIdentifier]`.
- Config key `MicroZen:UserIdClaims` (array) may override it. Entra's package or deployment can set `["oid"]`. This is a shortcut: one claim list for all issuers, not per issuer.
- Providers with non-Guid subjects (Auth0, Google) need a link table (`OrganizationUserIdentity(Provider, Issuer, Subject) -> OrganizationUserId`). That is a later issue, specified in `.kiro/specs/identity-link/spec.md` (#154). #79 documents the limit and fails closed (unmappable caller, 403). Decided (Q9): 403 is acceptable for Entra, Auth0 and Google.

### 2.4 Issuer is not part of the key (known limit)

`OrganizationUser.UserId` stores a bare Guid. The pool/issuer that produced it is not stored. With Guid subjects from trusted issuers this is acceptable. If two allowed issuers could mint the same `sub`, they would share a membership. Cognito and Supabase generate random UUIDs and the issuer list comes from the MicroZen registry (`MicroZenOAuth2State`). Record as risk R4.

---

## 3. Rules per RPC

Definitions:

- `callerOrgs` = IQueryable of org ids from 2.1 (not materialized).
- "member of X" = `X.OrganizationId` is in `callerOrgs` (`ITenantAccessService.IsMemberAsync`).
- Two read shapes, both defined in 4.2:
  - **List** RPCs add the membership predicate to the query. Another tenant's rows are simply not in the result.
  - **By-id** RPCs load the row by id first (soft-delete filters on). No row -> `NotFound`. Row found but its organization is not in `callerOrgs` -> `PermissionDenied`. The check runs on the row that was loaded, before any change.
- Error words are final per section 6. Decided (Q8): another organization's data is `PermissionDenied`, never `NotFound`.
- Membership is the whole rule. There are no roles in #79 (Q4, issue [#145](https://github.com/MicroZenHub/MicroZen/issues/145)). Each RPC below has one marked place, `// ROLES(#145)`, where a role check attaches later.

### 3.1 `ClientsGrpcService`

Since #146 (merged), this class has no class-level `[Authorize]`. Each RPC has its own. #79 keeps that and adds no attribute changes.

| RPC                                | Auth today                                                              | Rule                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| ---------------------------------- | ----------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `GetManyClients`                   | `[Authorize]` (user token)                                              | List shape. Add `callerOrgs.Contains(c.OrganizationId)` to the existing `predicate`. `total` and the page both come from that same predicate, so paging (#51) stays correct and `NextUrl` is unchanged. Zero orgs -> empty list, `Total = 0`.                                                                                                                                                                                                                                                                                        |
| `GetClient`                        | `[Authorize]`                                                           | By-id shape. Not found -> `NotFound("Client not found.")`. Not a member of `client.OrganizationId` -> `PermissionDenied`.                                                                                                                                                                                                                                                                                                                                                                                                            |
| `GetAllowedOAuthClientCredentials` | `[Authorize(Policy = Constants.APIKeyAuthPolicy)]` (API key only, #146) | **Not changed by #79.** See 4.6. The key principal has no user and #146 already restricts it to its own client (`PermissionDenied` otherwise).                                                                                                                                                                                                                                                                                                                                                                                       |
| `GetClientIdFromApiKey`            | `[Authorize(Policy = Constants.APIKeyAuthPolicy)]` (#146)               | **Not changed by #79.** See 4.6.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| `CreateClient`                     | `[Authorize]`                                                           | `request.OrganizationId` must be in `callerOrgs`, else `PermissionDenied`. Checked before any insert. `OrganizationId == 0` and an organization that does not exist are denied by the same rule. Also stamp `CreatedBy = callerId`, `ModifiedBy = callerId`.                                                                                                                                                                                                                                                                         |
| `UpdateClient`                     | `[Authorize]`                                                           | By-id shape. Ignore `request.OrganizationId` (today it is not applied on update; keep it that way). A client cannot be moved between orgs through this RPC. Stamp `ModifiedBy`.                                                                                                                                                                                                                                                                                                                                                      |
| `AuthorizeClients`                 | `[Authorize]`                                                           | By-id shape on the client. Each `authorizedClient.Id` is loaded with `db.OAuth2ClientCredentials.FindAsync(id)`, which has no tenant check. Replace it with a query that also loads the credential's owning client. Credential missing -> `NotFound("Auth Credentials not found.")`. Credential owned by a client outside `callerOrgs` -> `PermissionDenied`. Reason: the credential's secret is later returned to whoever polls the allow-list, so allowing a foreign credential would leak another tenant's secret. (Q5, decided.) |
| `DisallowClients`                  | `[Authorize]`                                                           | By-id shape on the client. The removal already runs on that client's own list, so ids that are not on it are ignored.                                                                                                                                                                                                                                                                                                                                                                                                                |
| `DeleteClient`                     | `[Authorize]`                                                           | Replace `FindAsync` with `FirstOrDefaultAsync` (by-id shape). Stamp `DeletedBy = callerId` (resolves the existing `// TODO - Assign client.DeletedBy from User ID claims`).                                                                                                                                                                                                                                                                                                                                                          |

### 3.2 `OrganizationsService`

| RPC                                     | Today                                                    | Rule                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| --------------------------------------- | -------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `GetOrganization`                       | `FirstOrDefaultAsync` by id                              | By-id shape. No row -> `NotFound("Organization not found")`. Not a member -> `PermissionDenied`.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| `GetOrganizations`                      | all orgs + search                                        | List shape. Restrict to `o.Id` in `callerOrgs`. Search predicate unchanged and combined with AND.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `UpsertOrganization`, `request.Id == 0` | create                                                   | Create + bootstrap membership (4.7). Any authenticated, mappable caller may create an org (Q3, decided).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| `UpsertOrganization`, `request.Id != 0` | `AnyAsync(id)` then update, else falls through to create | By-id shape. Found and member -> update, stamp `ModifiedBy`. No row -> `NotFound`. Not a member -> `PermissionDenied`. **Behavior change:** a non-zero id that does not exist no longer silently creates a new org (today it creates one and ignores the id). Q6, decided: accepted.                                                                                                                                                                                                                                                                                                                                                                       |
| `DisableOrganization`                   | `FindAsync`                                              | Replace with `FirstOrDefaultAsync` (by-id shape). Stamp `DeletedBy`.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| `EnableOrganization`                    | `IgnoreQueryFilters()` by id                             | The org is soft-deleted, so the membership check cannot use the filtered navigation. Load: `db.Organizations.IgnoreQueryFilters().FirstOrDefaultAsync(o => o.Id == id)`; none -> `NotFound`. Then `IsMemberIncludingDeletedOrgAsync(callerId, id)`, which is `o.OrganizationUsers.Any(u => u.UserId == callerId && u.DeletedOn == null)` on the unfiltered org query. The explicit `u.DeletedOn == null` is required because `IgnoreQueryFilters()` also switches off the filter on `OrganizationUsers`; without it a soft-deleted user could re-enable an org. Not a member -> `PermissionDenied`. Stamp `ModifiedBy`, clear `DeletedOn` and `DeletedBy`. |

### 3.3 `OrganizationUsersService`

| RPC                                                                          | Rule                                                                                                                                                                                                                                                                                             |
| ---------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `GetOrganizationUsers`                                                       | `request.OrganizationId` must be in `callerOrgs`, else `PermissionDenied`. This includes an organization id that does not exist (nobody is a member of it). Users returned are those of that org with `DeletedOn == null`.                                                                       |
| `CreateOrganizationUser`, `UpdateOrganizationUser`, `RemoveOrganizationUser` | Not implemented today (base class returns `Unimplemented`). They stay unimplemented in #79. When they are built, each requires the target org in `callerOrgs` and must not let the last member remove themselves. Roles for members are tracked in #145. Out of scope here; list as a follow-up. |

### 3.4 `ClientApiKeysService` (the issue title omits it, the TODO comments in it point at the same gap)

Key secrecy alone is not a tenant boundary: `RequestClientApiKey` returns a usable key, and `Update` / `Disable` take the key string. These RPCs use user tokens (`[Authorize]`), not the `X-API-Key` scheme.

| RPC                   | Rule                                                                                                                                                                                                                                                                                                                       |
| --------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `RequestClientApiKey` | Load `request.ClientId`: none -> `NotFound("Client not found.")`. Client's org not in `callerOrgs` -> `PermissionDenied`. Today there is no client check at all and `ClientId` can point at a non-existent client. Stamp `CreatedBy` / `ModifiedBy`. Keeps the explicit `APIKeyGenerator.GenerateAPIKey()` call from #136. |
| `UpdateClientApiKey`  | Load the key with `WhereValid()` and `Include(k => k.Client)`: none -> `NotFound("API Key not found")`. `k.Client.OrganizationId` not in `callerOrgs` -> `PermissionDenied`. Stamp `ModifiedBy`.                                                                                                                           |
| `DisableClientApiKey` | Same load and check. Stamp `DeletedBy`.                                                                                                                                                                                                                                                                                    |

No new API key RPCs are added. There is still no "list keys" RPC.

### 3.5 What is not covered

- `GetClient` returns `ClientSecret` to any member (existing behavior; roles come with #145).
- Rate limiting and abuse of "any user can create an org" (Q3).
- Reads of `ClientAPIKey.ApiKey` by members after creation. Not changed.
- Existence of an id is visible to any caller (`NotFound` vs `PermissionDenied`). This is the accepted trade-off of Q8: the team does not rely on hiding that an id exists. The protection is the membership check, not secrecy.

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

Implementation reads the HTTP user the same way `APIKeyIdentity.GetClientId(ServerCallContext)` (from #146) does: `call.UserState["__HttpContext"]` as `HttpContext`, then `.User`. Use the claim list from 2.3. A principal that authenticated with the API-key scheme has no `sub`, so it resolves to null. Registered `AddSingleton`. Services take it by constructor injection. Tests inject a fake.

`MicroZen.Api/Security/Tenancy/ITenantAccessService.cs` (BLL):

```csharp
public interface ITenantAccessService
{
    IQueryable<int> OrganizationIdsOf(Guid userId);               // membership, DeletedOn filters respected
    IQueryable<Client> ClientsFor(Guid userId);                   // list shape only
    IQueryable<Organization> OrganizationsFor(Guid userId);       // list shape only
    Task<bool> IsMemberAsync(Guid userId, int organizationId, CancellationToken ct = default);
    // Enable only: org may be soft-deleted; user must not be.
    Task<bool> IsMemberIncludingDeletedOrgAsync(Guid userId, int organizationId, CancellationToken ct = default);
    Task<Organization> CreateOrganizationAsync(Guid userId, string? email, OrganizationMessage request); // 4.7
}
```

Rules for the implementation:

- `OrganizationIdsOf` and the list queries return `IQueryable`, never materialized ids, so Npgsql gets one SQL statement with a subquery. No `ToListAsync` of the id set.
- `OrganizationIdsOf`: `db.OrganizationUsers.Where(u => u.UserId == userId).SelectMany(u => u.Organizations).Select(o => o.Id)`. The default filters drop soft-deleted users and soft-deleted orgs.
- `IsMemberAsync` is `OrganizationIdsOf(userId).AnyAsync(id => id == organizationId)`.
- The BLL has no `Grpc.Core` types and throws nothing. The service turns `false` into `PermissionDenied` (section 6).
- The `// ROLES(#145)` marker sits at each `IsMemberAsync` call site. When roles exist, `IsMemberAsync` grows a required-role argument, or a sibling `HasRoleAsync` is added. Roles would live as a column on the join table. Nothing about roles is built in #79.

`ITenantAccessService` is registered `AddScoped` next to `MicroZenContext` in `Program.cs`, beside `IAPIKeyClientResolver` (also scoped, from #146).

### 4.3 Why not `[Policy(typeof(T), Permission.X)]`

- gRPC services are not MVC controllers. `PolicyFilter` (an MVC `IAsyncAuthorizationFilter`) never runs.
- Policy handlers and `[Authorize(Policy = ...)]` run before the request message is bound, so they cannot see `request.Id` / `request.OrganizationId`.
- A gRPC interceptor could see the request, but it would need a per-RPC map of "which field is which resource type". That is more code than the explicit calls above and hides the rule from the handler.
- Replace the dead code: delete `PolicyAttribute.cs`, `PolicyFilter.cs`, `IPolicy.cs`. Keep `Permission` (it is the likely vocabulary for #145); mark it unused with a one-line comment pointing at #145. Remove every `// TODO - Add [Policy...]` comment (the check is now in the method) and keep a one-line comment such as `// Tenant check: ITenantAccessService.IsMemberAsync` where a reader would look for the old TODO.

### 4.4 Service shape (illustrative; not final code)

```csharp
public class ClientsGrpcService(MicroZenContext db, ICallerIdentityResolver caller, ITenantAccessService tenants)
    : MicroZen.Grpc.V1.ClientsGrpcService.ClientsGrpcServiceBase
{
    [Authorize]
    public override async Task<ClientMessage> GetClient(ClientRequest request, ServerCallContext context)
    {
        var userId = caller.RequireUserId(context);               // throws RpcException(PermissionDenied) when unmappable
        var client = await db.Clients
            .Include(c => c.OAuth2Credentials)
            .Include(c => c.AllowedClientOAuth2Credentials)
            .FirstOrDefaultAsync(c => c.Id == request.Id)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "Client not found."));
        await tenants.RequireMemberAsync(userId, client.OrganizationId); // ROLES(#145): role check attaches here
        return client.ToMessage();
    }
}
```

`RequireUserId` and `RequireMemberAsync` are extension methods in the API layer. They call `GetUserId` / `IsMemberAsync` and throw `RpcException(PermissionDenied)`. The BLL never throws `RpcException`.

### 4.5 Constructor change

`new ClientsGrpcService(db)` is used in existing tests (`ClientsGrpcServiceTests`, `ClientsGrpcServiceUpdateClientTests`, `ClientsGrpcServiceGetManyClientsTests`, `OrganizationsServiceTests`, `SoftDeleteQueryFilterTests`, `ClientApiKeysServiceTests`). Each must be updated to pass a fake resolver plus a real `TenantAccessService(db)` and seed a member. `GetAllowedOAuthClientCredentialsTests` and `GetClientIdFromApiKeyTests` (rewritten by #146 around the API-key principal) need no tenant seed: those two RPCs are not tenant-scoped, but they still compile against the new constructor, so they pass the same fakes. No production "allow all" switch is added to ease this. Add a test helper `TenantTestKit` (seed org + `OrganizationUser` + fake resolver) so each existing test changes by about two lines.

### 4.6 Machine and API-key callers (service-to-service)

State on `origin/main` after #144 / PR #146 (read from code):

- `Program.cs` registers `IAPIKeyClientResolver` -> `APIKeyClientResolver` (scoped), `APIKeyHandler` as `IAuthorizationHandler`, and the authentication scheme `APIKeyIdentity.Scheme` ("APIKey") handled by `APIKeyAuthenticationHandler`. `Constants.APIKeyAuthPolicy` now uses that scheme.
- `APIKeyAuthenticationHandler` reads the `X-API-Key` header and calls `IAPIKeyClientResolver.ResolveClientIdAsync(apiKey)` (valid format and prefix, `WhereValid()`: not expired, not deleted). The principal carries one claim, `mcz_client_id` (`APIKeyIdentity.ClientIdClaim`).
- Only `GetAllowedOAuthClientCredentials` and `GetClientIdFromApiKey` use `[Authorize(Policy = Constants.APIKeyAuthPolicy)]`. Each allows only the key's own client; any other client or key -> `PermissionDenied`.

What #79 does about it:

- **No change to those two RPCs.** They authenticate a client, not a user, so they carry no org membership. The API key already scopes the caller to exactly one client.
- **Single identity source.** `IAPIKeyClientResolver` (documented in code as shared with #79) is the key-to-client mapping. #79 does not add a second one. `ICallerIdentityResolver` handles user tokens only and returns null for an API-key principal.
- **No cross-use.** User RPCs use `[Authorize]` (JWT). A request that carries only `X-API-Key` is rejected by the default policy before the service runs. A request with a user token is rejected by the API-key policy on the two key RPCs. Neither path is widened.
- **Client-credentials / M2M tokens** (Cognito and any provider) are not mapped to an org. The pipeline already rejects them (fact 3). If a deployment later enables `ClientCredentials` on this API, the token has no Guid `sub`, so `RequireUserId` returns 403 on every user RPC. Rationale: a client-credentials token authenticates a registered client, and a client is not a member of its own org.
- **Guard test from #146 stays.** #146 added a test that every RPC on `ClientsGrpcService` carries its own `[Authorize]` (there is no class-level attribute). #79 keeps every attribute as it is.
- Open question Q7 is closed by #144 (section 11).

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

- First member = the creating user. Every later member must be added by a member; the RPCs for that are not built (`CreateOrganizationUser` is `Unimplemented`). Until they are, an org has exactly one member. This is intended (Q1, decided: the app is not live, data starts clean). Member management is a follow-up.
- `OrganizationUser.Email` is `required` and encrypted. Cognito ID tokens carry `email`; Cognito access tokens do not; Supabase user JWTs do. If absent, store `string.Empty` (non-null, satisfies `required`) and do not fail the create. Q2, decided.
- Race: two concurrent first-time creates for the same user would insert two `OrganizationUser` rows. Add a unique index (section 7) so the second insert fails; the service retries once by re-reading the row.
- The user sees only orgs they created. There is no join-by-id path.

---

## 5. Soft-delete interaction (#55)

- Use `FirstOrDefaultAsync` (not `FindAsync`) for every by-id read and write. Remove the remaining `FindAsync` calls on tenant-owned tables: `OrganizationsService.DisableOrganization`, `ClientsGrpcService.DeleteClient`. (`db.OAuth2ClientCredentials.FindAsync` in `AuthorizeClients` is replaced by a query that loads the owning client in 3.1; that table has no filter, but it has no tenant check either.) `FindAsync` resolves from the change tracker and never applies query filters.
- A soft-deleted org drops out of `callerOrgs`, so its clients, API keys and member list become `PermissionDenied` to everyone (nobody is a member of an inactive org) until it is re-enabled. This matches the intent of #55. Add a test.
- A soft-deleted `OrganizationUser` loses all access. Test: caller whose row has `DeletedOn` set gets empty lists and `PermissionDenied` on by-id calls.
- `EnableOrganization` is the only path that uses `IgnoreQueryFilters()`. It re-applies the user filter by hand (3.2). Test the soft-deleted-user case explicitly.
- Write-then-read-back: audit every path that reads a row right after soft-deleting it (the #55 lesson). `DeleteClient` and `DisableOrganization` build their response from the in-memory entity, so they are fine. Tests that read a deleted row after the call must use `IgnoreQueryFilters()` and a fresh `MicroZenContext`.
- In tests, read through a fresh `MicroZenContext` per call so the change tracker does not satisfy a read that the filter or tenant predicate should have hidden (learned in #55).

---

## 6. Error semantics

Decided (Q8): another organization's data returns `PermissionDenied`, for every cross-tenant call. `NotFound` is only for an id that does not exist (or is soft-deleted and not reachable by that RPC).

| Situation                                                                                                       | Status                                                                                                    | Message                                                                                          |
| --------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------ |
| No/invalid token                                                                                                | `Unauthenticated` (401)                                                                                   | from the auth middleware, unchanged                                                              |
| Valid token, but no Guid `sub` (machine token, `anon`/`service_role`, Entra/Auth0/Google until mapped)          | `PermissionDenied` (403)                                                                                  | `"Caller identity is not recognized."`                                                           |
| By-id read/update/delete/enable/disable of a resource that exists in another tenant                             | `PermissionDenied`                                                                                        | `"Not a member of the organization."`                                                            |
| `CreateClient` or `GetOrganizationUsers` with an `OrganizationId` the caller is not in (or that does not exist) | `PermissionDenied`                                                                                        | `"Not a member of the organization."`                                                            |
| By-id call, resource id does not exist                                                                          | `NotFound`                                                                                                | existing per-RPC text (`"Client not found."`, `"Organization not found"`, `"API Key not found"`) |
| Valid, mappable caller, not in any org                                                                          | lists are empty; by-id calls on existing rows are `PermissionDenied`; create-in-org is `PermissionDenied` |                                                                                                  |
| Resource belongs to a soft-deleted org                                                                          | `PermissionDenied` (the org is outside everyone's `callerOrgs`) until it is re-enabled                    |                                                                                                  |

Order of checks for a by-id call: identity (403) -> row exists (`NotFound`) -> membership (`PermissionDenied`) -> action. Nothing is changed before the membership check passes.

Trade-off, accepted by Ben: a caller can tell "id exists in another org" from "id does not exist". The team does not want security through obscurity. Safety rests on the membership check, which has a test for every RPC (section 9).

Providers: Entra, Auth0 and Google users get 403 until each provider has a mapping to a Guid (2.3). Decided (Q9): accepted.

HTTP JSON transcoding maps these to 403 / 404 / 401. `MicroZen.Web` should treat 403 on a by-id read as "not yours". Not verified in this spec; confirm in the web repo before release.

---

## 7. Schema and data impact

Decided (Q1): the app is not live. There is no existing data to protect, so there is no backfill script, no data migration, no deploy note and no lockout plan. Data starts clean. The first organization comes from the bootstrap in 4.7.

- **Schema (the only change the model needs):** one migration. Add a unique index on `OrganizationUsers.UserId` filtered to `"DeletedOn" IS NULL` (Npgsql `HasFilter`). Reason: the bootstrap in 4.7 creates `OrganizationUser` rows and must not create duplicates for one Guid. `UserId` is a plain uuid so a plain index works. No pre-check query and no dedupe step: there are no rows to dedupe.
- **Query-only changes** (filters, scoped queries, by-id membership checks) need no migration.
- **Dev seed:** `MigrateAndSeedDevDataOnStart` seeds org 1 without a member, so a developer would not see it. Add an optional `SeedDevData:UserId` config value (a Guid, the developer's Cognito/Supabase `sub`) that seeds one `OrganizationUser` linked to org 1. When unset, log a warning that seeded data will be invisible, and the developer can create an org through the API instead. Update `scripts/seed-db.sh` and `.env.example` if they mention seeding. This is development convenience, not a data fix.
- **Audit columns:** `CreatedBy`/`ModifiedBy`/`DeletedBy` are `Guid?` on `BaseEntity` and already exist. No schema change.
- **Roles:** no column is added for roles in #79. See issue #145.
- **`MicroZen.Web` impact:** a new user lists zero clients and zero orgs until they create an org. The dashboard needs an empty state that offers "create organization". Track in the web repo; not part of this PR.

---

## 8. Rollout order

1. Land this spec (docs only).
2. Implementation PR (one PR, resolves #79): resolver + `TenantAccessService` + all RPC changes + tests + unique-index migration + dev-seed change + dead-policy deletion. Do not split the RPCs across PRs: a half-protected service is the worst state to merge. Targets `main`; CI (`scripts/check.sh`) green. #144 is merged, so nothing blocks the start.
3. After merge: smoke test with two real users in two orgs (one cross-tenant GET must return `PermissionDenied`).
4. Follow-ups (separate issues): roles for members (#145), member management RPCs (3.3), identity link table for non-Guid providers (2.3).

Dependencies / conflicts with other work:

- Builds on merged work: #47 (auth + `[Authorize]`), #55 (filters), #51 (paging), #50 (search), #136 (API key generation), #146 (X-API-Key scheme, `IAPIKeyClientResolver`).
- Touches the same service files as any open PR on `ClientsGrpcService`, `OrganizationsService`, `ClientApiKeysService`. Rebase on `main` at implementation time.
- #145 (roles) is the next consumer of the `// ROLES(#145)` markers. It depends on this spec; this spec does not depend on it.
- #70 (Supabase), #71 (Entra), #72 (Auth0), #73 (Google): each must produce a Guid-mappable claim (2.2). #70 needs no change to this spec if its tokens carry a UUID `sub`. Entra needs `MicroZen:UserIdClaims = ["oid"]` or its package must set it.
- `MicroZen.Web` (separate repo): empty-state UX and 403 handling (section 6, section 7).
- #74/#75 roadmap items are not affected.

---

## 9. Test plan

Conventions to match: xUnit, GIVEN / WHEN / THEN comments, EF Core InMemory with a unique database name and `EncryptionKey` set, fresh `MicroZenContext` per call, `Xunit.Assert` statics. Existing `ServiceAuthorizationTests` + `MicroZenApiFactory` for the end-to-end layer.

### 9.1 Unit tests (service level, `MicroZen.Api.Test/Services/Tenancy/`)

Seed: org A, org B; user U1 in A only; user U2 in B only; user U0 with no `OrganizationUser` row; a client, an OAuth2 credential, an API key in each org. A fake `ICallerIdentityResolver` returns the chosen caller Guid. Run each RPC as U1 against org B data (deny) and org A data (allow).

Cross-tenant denial, one test per RPC (all must fail on unfixed code, see 9.4):

- `GetClient(B)`, `GetAllowedOAuthClientCredentials(B)`, `UpdateClient(B)`, `DeleteClient(B)`, `AuthorizeClients(B)`, `DisallowClients(B)` -> `PermissionDenied`; and the B row is unchanged afterward (re-read through a fresh context: name, `DeletedOn`, allow-list).
- `GetAllowedOAuthClientCredentials` and `GetClientIdFromApiKey` are API-key RPCs (4.6). Their key-to-own-client tests from #146 stay as they are; #79 adds no tenant tests for them, and a test pins that a user token is rejected on both.
- `CreateClient(OrganizationId = B)` -> `PermissionDenied`, and no row inserted. `OrganizationId = 0` and a non-existent org id -> `PermissionDenied`.
- `AuthorizeClients(client in A, credential from B)` -> `PermissionDenied`, and A's allow-list is unchanged.
- `GetManyClients` as U1 -> only A's clients, `Total` equals A's count, paging (`page`, `skip`, `NextUrl`) computed over A only, search term does not surface B's clients.
- `GetOrganization(B)`, `UpsertOrganization(Id = B)`, `DisableOrganization(B)`, `EnableOrganization(B)` -> `PermissionDenied`; B unchanged. `EnableOrganization(B)` where B is soft-deleted -> `PermissionDenied`.
- `GetOrganizations` as U1 -> only A, with and without `SearchTerm`.
- `GetOrganizationUsers(B)` -> `PermissionDenied`. `GetOrganizationUsers(A)` -> A's members only.
- `RequestClientApiKey(client in B)`, `UpdateClientApiKey(B's key)`, `DisableClientApiKey(B's key)` -> `PermissionDenied`; B's key unchanged.

Owning-org allow (same caller, org A): every RPC above succeeds or returns its normal business result. `DeleteClient` sets `DeletedBy = U1`. `UpdateClient` sets `ModifiedBy = U1`.

Identity edge cases:

- Caller Guid not in any `OrganizationUser` (U0): lists empty, by-id calls on existing rows `PermissionDenied`, create-in-org `PermissionDenied`.
- Resolver returns null (no / non-Guid `sub`): every RPC -> `PermissionDenied` with the identity message.
- Caller's `OrganizationUser` has `DeletedOn` set: treated as no access.
- Caller is a member of org A, and A is soft-deleted: A's clients and users are `PermissionDenied`; `EnableOrganization(A)` succeeds and restores access; `EnableOrganization(A)` by a soft-deleted member -> `PermissionDenied`.

Bootstrap:

- U0 calls `UpsertOrganization(Id = 0)`: org created, an `OrganizationUser` row for U0 exists, linked to the org, and `GetOrganizations` as U0 now returns it. A second create by U0 reuses the same `OrganizationUser` (count stays 1).
- Missing `email` claim: row created with empty email; no exception.
- `UpsertOrganization(Id = 12345)` (non-existent, non-zero): `NotFound`, no org created (documents the behavior change, Q6).
- Missing ids stay `NotFound`: `GetClient(99999)`, `GetOrganization(99999)`, `UpdateClientApiKey("unknown")`, `RequestClientApiKey(ClientId = 99999)`. Pins the split in section 6.

`ICallerIdentityResolver` unit tests: `sub` Guid; `sub` non-Guid (null); only `NameIdentifier` present; `MicroZen:UserIdClaims = ["oid"]`; claim order wins.

`TenantAccessService` unit tests: `OrganizationIdsOf` / `IsMemberAsync` for 0, 1, 2 orgs; a soft-deleted org is excluded; a soft-deleted user is excluded; `IsMemberIncludingDeletedOrgAsync` excludes soft-deleted users. Assert the query is a single translatable `IQueryable` by composing it into another query (no `ToList()` inside the service).

### 9.2 Integration tests (`MicroZenApiFactory`, real pipeline)

`TestAuthHandler` today sets `NameIdentifier = "test-user"` for every authenticated request. Extend it: when a header `X-Test-Sub` is present, use that value as the `sub` / `NameIdentifier` claim. Keep the existing header so `ServiceAuthorizationTests` is unaffected.

- Over the JSON transcoding routes, two callers (sub A-user, sub B-user) against data seeded in the factory's InMemory DB: for every route in `ServiceAuthorizationTests.ProtectedEndpoints()` plus the routes added for the other RPCs (`PUT /api/v1/client/{id}`, `POST /api/v1/client/{id}/allow`, `POST /api/v1/client/{id}/disallow`, `PUT /api/v1/organization/{id}/enable`, `GET /api/v1/clients`, `GET /api/v1/organizations`, the three API-key routes; not the two `X-API-Key` routes, which #146 tests): A-user against B data -> 403 (or empty 200 for lists), A-user against a missing id -> 404, A-user against A data -> 2xx. This catches a service that was missed in DI wiring.
- Token with no UUID `sub` (including the Entra, Auth0 and Google shapes `auth0|abc`, a numeric string) -> 403.
- Existing tests (`UnauthenticatedCall_IsRejectedWith401`, `AuthenticatedCall_PassesAuthGate`) must still pass. `AuthenticatedCall_PassesAuthGate` uses `test-user` (not a Guid): it asserts "not 401", and 403 satisfies that, so it still passes. Keep it unchanged.

### 9.3 Cognito JWT integration tests (`CognitoJwtIntegrationTests`, `JwtTestHost`, `FakeOidcAuthority`)

Today these prove token validation only. Add a small group proving the **claim reaches the resolver** with a real validated token for the five flows in the existing `Flows` table:

- `TokenSpec.Subject` set to a Guid, a real Cognito-shaped ID token (`token_use = id`) and access token (`token_use = access`): the resolver on the request principal returns that Guid. (Host a minimal endpoint that echoes `ICallerIdentityResolver` output; do not use the real services here.)
- Client-credentials token (`Subject == ClientId`): rejected before the resolver (existing behavior), and the resolver returns null if one is ever fed directly. This pins fact 3 in a test.
- `DefaultInboundClaimTypeMap` is cleared in this host, so the raw `sub` is the claim: assert the resolver sees it without the fallback.

### 9.4 Prove the regression tests are meaningful

Required in the PR description and again in the PR's CI evidence:

1. After writing the tests, temporarily make `TenantAccessService` return unscoped sets (`ClientsFor => db.Clients`, `OrganizationIdsOf => all org ids`, `IsMemberAsync => true`). Run the new tests. Every cross-tenant test in 9.1 and 9.2 must fail; list the count that failed. If any cross-tenant test still passes, it is vacuous: fix it.
2. Mutation spot checks, each must be caught by at least one named test: remove the explicit `u.DeletedOn == null` in `IsMemberIncludingDeletedOrgAsync`; swap `DisableOrganization` back to `FindAsync`; remove the `RequireMemberAsync` call from one by-id RPC; drop the tenant predicate from `GetManyClients`' `total` query only (paging test must fail); drop the credential ownership check in `AuthorizeClients`; map a cross-tenant result to `NotFound` (the status assertion must fail).
3. Restore the fix and show the same tests pass.
4. Do not edit existing assertions to make them pass. Existing tests change only in how the service is constructed (4.5).

### 9.5 Gate

`scripts/check.sh` (`npx nx format:check`, `npx nx affected -t lint test build`, `dotnet test core/csharp/MicroZen.Core.sln`) green. Note from past runs: local `dotnet build` can be blocked in sandboxed scratch clones; CI on a clean checkout is the authoritative gate.

---

## 10. Risks

| #   | Risk                                                                                  | Mitigation                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| --- | ------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| R1  | ~~Lockout on deploy.~~ Removed: the app is not live and data starts clean (Q1).       | n/a                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| R2  | Under-blocking: a new RPC or a missed `db.Clients` read bypasses tenancy.             | Every by-id RPC calls `RequireMemberAsync` and every list RPC goes through `ITenantAccessService`; the 9.2 route-by-route integration test; code review checklist: no `db.Clients` / `db.Organizations` / `db.ClientAPIKeys` / `db.OAuth2ClientCredentials` read in `Services/*` that is not followed by a membership check or built on `ClientsFor` / `OrganizationsFor`. A cheap guard: an architecture test that scans `Services/*.cs` and fails when a user RPC has no `ITenantAccessService` call (shortcut; replaceable by an analyzer). The two API-key RPCs are on an explicit allow-list in that test. |
| R3  | Over-blocking: legitimate callers get `PermissionDenied`.                             | Owning-org tests (9.1); smoke test after merge (8.3).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| R4  | Membership keyed on bare Guid, not (issuer, sub).                                     | Acceptable for Cognito/Supabase UUIDs; revisit with the identity link table when non-Guid providers land.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| R5  | `IgnoreQueryFilters()` in `EnableOrganization` also disables the user filter.         | Explicit `u.DeletedOn == null` + a dedicated test + a mutation check (9.4).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| R6  | Any member can disable the org, rotate keys, read every client secret (no roles).     | Accepted for #79 (Q4). Roles are issue #145.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| R7  | Self-serve org creation lets any authenticated user create unlimited orgs.            | Accepted (Q3).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| R8  | Behavior change on `UpsertOrganization` with unknown non-zero id (no longer creates). | Accepted (Q6); test documents it.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                               |
| R9  | Constructor changes break ~8 existing test classes.                                   | `TenantTestKit` helper (4.5).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| R10 | Another tenant can learn that an id exists (`PermissionDenied` vs `NotFound`).        | Accepted by Ben (Q8, section 6). Not a data leak: no data is returned.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| R11 | N+1 / slow queries.                                                                   | One SQL statement via IQueryable subquery for lists; one extra indexed lookup per by-id call; unique index on `UserId`; the join table already has `OrganizationUserId` indexed.                                                                                                                                                                                                                                                                                                                                                                                                                                |

---

## 11. Decisions (Ben, 2026-12-23). No open questions remain.

Ben answered Q1, Q4, Q8, Q9 directly and posted them on #79. Q2, Q3, Q5, Q6 took the recommended default; Ben did not change them. Q7 was closed by #144.

| #   | Question                                                                                     | Status                       | Answer                                                                                                                                                                                                                                                                                         |
| --- | -------------------------------------------------------------------------------------------- | ---------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Q1  | Who owns existing orgs on rollout; is "creator becomes only member" enough?                  | **DECIDED** (Ben)            | The app is not live. No backfill, no data migration, no deploy note, no lockout risk. Data starts clean. The creator becomes the only member (4.7) until member-management RPCs exist.                                                                                                         |
| Q2  | `OrganizationUser.Email` is required. If the token has no `email` claim?                     | **DECIDED** (default)        | Create the row with an empty string; fill it in when member management arrives.                                                                                                                                                                                                                |
| Q3  | May any authenticated, mappable user create organizations?                                   | **DECIDED** (default)        | Yes (needed for bootstrap). Add per-user limits later if abused.                                                                                                                                                                                                                               |
| Q4  | Roles (owner / admin / member) now?                                                          | **DECIDED** (Ben)            | No. Membership = full access. Roles are issue [#145](https://github.com/MicroZenHub/MicroZen/issues/145), "Roles for organization members (owner / admin / member)". `// ROLES(#145)` markers show where they attach (3, 4.2, 4.4). The unused `Permission` enum stays as vocabulary for #145. |
| Q5  | May a client in org A allow-list a credential from org B?                                    | **DECIDED** (default)        | No. The credential's client must be in the caller's orgs, else `PermissionDenied` (3.1). A real sharing feature would need its own invitation flow.                                                                                                                                            |
| Q6  | Does anything rely on `UpsertOrganization` with a non-zero, non-existent id creating an org? | **DECIDED** (default)        | No. Non-zero unknown id -> `NotFound`. Check `MicroZen.Web` sends `Id = 0` for creates when implementing; a mismatch there is a web-side fix.                                                                                                                                                  |
| Q7  | Fix the API-key path for `MicroZen.Core` polling?                                            | **CLOSED by #144 / PR #146** | Done: `X-API-Key` scheme, `APIKeyAuthenticationHandler`, `IAPIKeyClientResolver`, `[Authorize(Policy = Constants.APIKeyAuthPolicy)]` on the two RPCs, each limited to the key's own client. #79 leaves them alone (4.6).                                                                       |
| Q8  | `NotFound` or `PermissionDenied` for cross-tenant by-id calls?                               | **DECIDED** (Ben)            | `PermissionDenied` for every cross-tenant call. No security through obscurity (section 6).                                                                                                                                                                                                     |
| Q9  | Entra, Auth0, Google: 403 until an identity link table exists?                               | **DECIDED** (Ben)            | Yes, 403 is acceptable. Separate issue per provider rollout (#71 to #73).                                                                                                                                                                                                                      |

---

## 12. Acceptance

Maps to the issue's acceptance list:

- [ ] A claims-reading convention: `ICallerIdentityResolver` reads the raw `sub` (config-overridable), parses a Guid, fails closed (`PermissionDenied`). Used by all four services. Audit fields (`CreatedBy`, `ModifiedBy`, `DeletedBy`) populated where the TODOs sit.
- [ ] A tenant mechanism: `ITenantAccessService` enforces the rules in section 3 on every user RPC of `ClientsGrpcService`, `OrganizationsService`, `OrganizationUsersService` and `ClientApiKeysService`: lists are scoped to the caller's org set, by-id calls return `NotFound` for a missing id and `PermissionDenied` for another organization's data. The two API-key RPCs are unchanged (4.6).
- [ ] Membership is the only rule: no roles. `// ROLES(#145)` markers sit at the check sites and the code or PR description points at issue #145.
- [ ] Issue blocker 3 closed with evidence: `UserId` is an unencrypted `uuid`; tests show the lookup works and is not keyed on any encrypted column.
- [ ] Dead `PolicyAttribute` / `PolicyFilter` / `IPolicy<T>` removed; every `// TODO - Add [Policy...]` comment removed or replaced.
- [ ] Soft-delete interactions behave as in section 5, each with a test, no `FindAsync` left on tenant-owned tables.
- [ ] Org-creation bootstrap (4.7), the unique-index migration (7) and the dev seed `SeedDevData:UserId`.
- [ ] Tests in section 9 pass; cross-tenant tests are shown to fail on the unscoped version (9.4) and the result is recorded in the PR.
- [ ] Entra, Auth0 and Google callers get 403, with a test for a non-Guid `sub`.
- [ ] Existing `#146` tests (API-key RPCs, per-RPC `[Authorize]` guard) still pass unchanged.
- [ ] CI gate green (`scripts/check.sh`).
- [ ] `.kiro/steering/structure.md` line "Per-organization tenant/ownership isolation is not yet implemented (follow-up issue #79)" updated to describe the new behavior.

No backfill script, deploy note or lockout plan is part of this work (Q1).
