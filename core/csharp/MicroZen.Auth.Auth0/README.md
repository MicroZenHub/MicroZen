![MicroZen Logo](../../../assets/microzen_color_logo.png)

# Auth0 Provider

The Auth0 provider validates Auth0 JWT access tokens in a service, and lets only the OAuth2 clients you manage in MicroZen call it.

It covers Auth0 only. Okta is tracked in [#155](https://github.com/MicroZenHub/MicroZen/issues/155).

## Install

```bash
dotnet add package MicroZen.Auth.Auth0
```

## Configuration

The service that needs protecting reads two Auth0 settings, plus the usual MicroZen settings.

### JSON format

`appsettings.json` or `appsettings.{ASPNETCORE_ENVIRONMENT}.json` file

```json
{
  "Auth0": {
    "Domain": "acme.us.auth0.com",
    "Audience": "https://api.acme.example"
  },
  "MicroZen": {
    "AuthorityUrl": "https://microzen.example",
    "APIKey": "<your MicroZen API key>",
    "RequiredScopes": "read:clients"
  }
}
```

### Environment Variable Example

```bash
Auth0__Domain=acme.us.auth0.com
Auth0__Audience=https://api.acme.example
MicroZen__RequiredScopes=read:clients
```

| Setting          | Meaning                                                                                                                         |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------- |
| `Auth0:Domain`   | Your tenant or custom domain, as a bare host name. No `https://`, no path, no port. The host does not start without it.         |
| `Auth0:Audience` | The API Identifier of the Auth0 API this service stands for. Tokens must carry it in `aud`. The host does not start without it. |

The token `iss` must be `https://{Auth0:Domain}/`, with the trailing slash. With a custom domain, set `Auth0:Domain` to the domain your clients request tokens from. One domain per service.

No client secret is read, stored or logged by this package.

## Usage

```csharp
builder.Services.AddMicroZenAuth0(null, OAuth2GrantType.AuthorizationCodeWithPKCE);
// ...
app.UseCors();
app.UseMicroZenAuth0();
```

1. Add the config values as above.
2. [Follow instructions to get started with the MicroZen packages](../MicroZen.Core/README.md)
3. Register the clients that may call the service in MicroZen with provider `Auth0`. The `ClientId` must be the Auth0 application's client id.

A service takes either user tokens or machine tokens, not both. If you pass user grants and `ClientCredentials`, the user handler is used.

| Grant type                                                                              | Token your service sees                                                                |
| --------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------- |
| `AuthorizationCode`, `AuthorizationCodeWithPKCE`, `DeviceAuthorization`, `RefreshToken` | A user access token. `sub` is the user, `azp` is the client.                           |
| `ClientCredentials`                                                                     | A machine access token. `sub` is `{client_id}@clients`, `gty` is `client-credentials`. |

## What is checked

- The signature (RS256 only), the issuer, the audience and the lifetime.
- The client in `azp` (or `client_id`) is a MicroZen client registered for Auth0. When you remove a client in MicroZen, its tokens are denied after the next poll (`MicroZen:Interval`, default 5 minutes).
- The token kind: a user token is denied on a machine service and the other way round.
- The scopes, by MicroZen.Core, from the space-separated `scope` claim.
- Until the first poll of MicroZen succeeds, every token is denied.

ID tokens are not accepted: they are for the client app, and their `aud` is the client id.

## Scopes

1. Set `MicroZen:RequiredScopes` to a permission that exists on your Auth0 API, for example `read:clients`. The default `api/read` is a Cognito name and may not exist in Auth0.
2. The client app must request that scope. A token without it is denied with 403.

The `permissions` claim is not read. Only `scope` counts.

## Troubleshooting

- **401 on every call.** The client app did not send an `audience`. Auth0 then issues an opaque token, which is not a JWT and is rejected. Request the API Identifier as `audience`.
- **401 right after start.** MicroZen has not been polled yet, so no client is allowed. Wait for the first poll.
- **401 with a good token.** Check that `iss` equals `https://{Auth0:Domain}/` exactly, and that the client is registered in MicroZen with provider `Auth0`.
- **`PermissionDenied` on a user RPC of the MicroZen API itself.** The user has no link yet; see the next section.

## User ids and organizations

Auth0 `sub` looks like `auth0|6553da60a54af58e29493993`, which is not a Guid. The MicroZen API needs a Guid user id for its per-organization rules, so it keeps a link table ([#154](https://github.com/MicroZenHub/MicroZen/issues/154)) from the token's issuer and `sub` to a MicroZen user. A service that only uses this package to validate tokens is not affected.

How a new Auth0 user gets in:

1. The first call that creates an organization (`UpsertOrganization` with Id 0) creates the MicroZen user and the link, and makes the caller the first member.
2. Every other user RPC before that returns `PermissionDenied` ("Caller identity is not recognized.").
3. Later calls find the link by the token's issuer and `sub`, so the same user always gets the same MicroZen user.

The email claim is stored on the new user but is never used to match a person to a link. A different Auth0 tenant, or a changed `sub`, is a different user. Machine tokens (`{client_id}@clients`) are never linked.

To run the MicroZen API itself on Auth0, set `MicroZen:Provider` to `auth0` together with `Auth0:Domain` and `Auth0:Audience`. One provider per API host; hosting several is [#158](https://github.com/MicroZenHub/MicroZen/issues/158).

A Guid claim still wins and skips the link table. If you prefer to supply the Guid yourself:

1. An Auth0 Action stores a Guid in the user's `app_metadata` (never `user_metadata`, which the user can edit) and adds it to the access token as a namespaced claim, for example `https://microzen.io/user_id`.
2. On the MicroZen API host, set `MicroZen:UserIdClaims` to `["https://microzen.io/user_id"]`.

Auth0 `org_id` is not read and is not a MicroZen organization.

## Not in this package yet

Publishing to NuGet ([#156](https://github.com/MicroZenHub/MicroZen/issues/156)), hosting several providers in one service ([#158](https://github.com/MicroZenHub/MicroZen/issues/158)) and the dashboard provider lists ([MicroZen.Web #23](https://github.com/MicroZenHub/MicroZen.Web/issues/23)).
