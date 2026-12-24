![MicroZen Logo](../../../assets/microzen_color_logo.png)

# Microsoft Entra Provider

The Microsoft Entra provider validates access tokens issued by Microsoft Entra ID (formerly Azure AD) in a service that uses MicroZen. The calling applications that are allowed come from MicroZen at runtime, so adding or removing one needs no redeploy.

MicroZen only validates tokens. It does not create Entra app registrations, app roles, consent or secrets. Do those in the Entra portal.

## Install

```bash
dotnet add package MicroZen.Auth.Entra
```

## Usage

```csharp
using MicroZen.Auth.Entra;
using MicroZen.Core.Definitions;

builder.Services.AddMicroZenEntra(grantTypes: OAuth2GrantType.AuthorizationCodeWithPKCE);
[...]
app.UseCors();
// Must be called AFTER app.UseCors()
app.UseMicroZenEntra();
```

Pick one kind of token per host:

| Grant types                                                                             | Accepts                                    |
| --------------------------------------------------------------------------------------- | ------------------------------------------ |
| `AuthorizationCode`, `AuthorizationCodeWithPKCE`, `DeviceAuthorization`, `RefreshToken` | User access tokens (they carry `scp`)      |
| `ClientCredentials`                                                                     | App-only access tokens (`roles`, no `scp`) |
| none, or a user grant together with `ClientCredentials`                                 | Startup throws `NotImplementedException`   |

A mixed host is refused on purpose. An app-only token has a GUID `oid`, so a host that accepted both could let a service principal pass for a user.

## Configuration

All keys are under `MicroZen:Entra`. None of them is secret. This package uses no Entra client secret.

| Key                                    | Required | Default                             | Meaning                                                                                              |
| -------------------------------------- | -------- | ----------------------------------- | ---------------------------------------------------------------------------------------------------- |
| `MicroZen:Entra:Tenants`               | Yes      | none                                | Tenant ids (GUIDs) whose tokens are accepted. Startup throws if empty or an entry is not a GUID.     |
| `MicroZen:Entra:Audiences`             | Yes      | none                                | What `aud` must be: this API's Application (client) ID and/or its Application ID URI (`api://<id>`). |
| `MicroZen:Entra:Instance`              | No       | `https://login.microsoftonline.com` | Authority host. National clouds are untested.                                                        |
| `MicroZen:Entra:AcceptedTokenVersions` | No       | `["1.0","2.0"]`                     | Which `ver` values are accepted.                                                                     |
| `MicroZen:RequiredScopes`              | No       | `api/read`                          | The scope (user token) or app role (app token) the token must carry.                                 |

`common`, `organizations`, `consumers` and domain names are rejected. There is no "accept any tenant" mode: list each tenant id.

```json
{
  "MicroZen": {
    "Entra": {
      "Tenants": ["11111111-1111-1111-1111-111111111111"],
      "Audiences": ["22222222-2222-2222-2222-222222222222", "api://22222222-2222-2222-2222-222222222222"]
    },
    "RequiredScopes": "access_as_user"
  }
}
```

Environment variables:

```bash
MicroZen__Entra__Tenants__0=11111111-1111-1111-1111-111111111111
MicroZen__Entra__Audiences__0=api://22222222-2222-2222-2222-222222222222
MicroZen__RequiredScopes=access_as_user
```

## Set up in the Entra portal

1. Register the API (App registrations). Note its Application (client) ID and Directory (tenant) ID.
2. Under "Expose an API", set the Application ID URI and add a scope (for user tokens). For app-only tokens, add an app role under "App roles" and have an admin grant consent.
3. Set `MicroZen:RequiredScopes` to the exact scope or role value you defined. The default `api/read` only works if you named it that.
4. Register each calling application in MicroZen with provider **Azure** and its Application (client) ID as the client id. The client secret field is not used.

A token is accepted when all of these hold:

- Its issuer is exactly `https://login.microsoftonline.com/{tenant}/v2.0` (v2.0 token) or `https://sts.windows.net/{tenant}/` (v1.0 token) for a listed tenant, and its `ver` and `tid` agree with that issuer.
- It is signed with RS256 by a key the tenant publishes, and it is not expired.
- `aud` is one of `Audiences`.
- The calling application (`azp` in v2.0, `appid` in v1.0) is a MicroZen client registered for Azure. This is checked on every request.
- It is a user token with `scp`, or an app token with `roles` and `sub` equal to `oid`, to match the grant types of the host. ID tokens are rejected.

The registry has no tenant field, so a client id registered once is allowed from every listed tenant.

## Identity and organizations

A user access token's `sub` is not a GUID, so MicroZen's per-organization authorization cannot map it to a user by default. Set the claims it reads so the Entra `oid` (a GUID) is used first, and `sub` stays as the fallback for other providers:

```bash
MicroZen__UserIdClaims__0=oid
MicroZen__UserIdClaims__1=sub
```

A first-time Entra user belongs to no organization. Organizations created through another provider are not shared with the same person's Entra sign-in.

Entra access tokens do not carry `email` unless you add the `email` optional claim to the API registration. Without it, the first organization membership row is created with an empty email.

[Follow instructions to get started with the MicroZen packages](../MicroZen.Core/README.md)
