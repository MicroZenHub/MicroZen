![MicroZen Logo](../../../assets/microzen_color_logo.png)

# Google Provider

The Google provider validates **Google ID tokens** for the Google OAuth clients registered in MicroZen.

## What it accepts

| Grant type                  | Supported                                                                                               |
| --------------------------- | ------------------------------------------------------------------------------------------------------- |
| `AuthorizationCode`         | Yes                                                                                                     |
| `AuthorizationCodeWithPKCE` | Yes                                                                                                     |
| `DeviceAuthorization`       | Yes (request the `openid` scope)                                                                        |
| `RefreshToken`              | Yes (a refresh returns an ID token when `openid` was granted)                                           |
| `ClientCredentials`         | **No.** Google OAuth clients have no such grant. Registering it alone throws `NotImplementedException`. |

> **Send the ID token, not the access token.** Google access tokens (`ya29...`) are opaque, not JWTs. They cannot be
> validated here and return 401. Request the `openid` scope and send the `id_token` as the Bearer token.

If you pass `ClientCredentials` together with a user grant, the user grant is used.

## Configuration

There is nothing Google-specific to configure and no Google secret. The issuer is fixed (`https://accounts.google.com`),
and the signing keys come from Google's discovery document.

1. In the Google Cloud console create an OAuth client: type Web application, or TVs and Limited Input devices for the device flow.
2. Register its client id in MicroZen with provider Google. Adding or removing a client needs no redeploy.
3. Set the MicroZen settings from the [Core README](../MicroZen.Core/README.md) (`MicroZen:AuthorityUrl`, `MicroZen:APIKey`, `MicroZen:Interval`).
   Set the API key through `MicroZen__APIKey`, never in a committed file.

## How a token is checked

- RS256 signature against Google's published keys (refetched on an unknown `kid`).
- `iss` is `https://accounts.google.com` or `accounts.google.com`.
- Not expired, not before its start time.
- Every `aud` is a client registered in MicroZen with provider Google. A client registered for another provider is rejected.
- `sub` is present and at most 255 characters.

A removed client is denied on the next request after the next poll (up to `MicroZen:Interval` minutes).

## Scopes

Google ID tokens carry no `scope` claim. They are exempt from the `MicroZen:RequiredScopes` check, the same as Cognito ID tokens.
The allowed-client (`aud`) check is the access gate, so `MicroZen:RequiredScopes` does not restrict Google callers.

## Identity

Use the token's `sub` as the user key. Never use `email` or `hd` as an identifier.
A service account ID token whose `aud` equals a registered client id is accepted; its holder already has permission to mint it.
`MicroZen.Api` itself needs a Guid user id, so it links the token's issuer (`https://accounts.google.com`) and `sub` to a MicroZen user ([#154](https://github.com/MicroZenHub/MicroZen/issues/154)).
The first organization a user creates (`UpsertOrganization` with Id 0) creates the user and the link. Every other user RPC before that returns `PermissionDenied` ("Caller identity is not recognized.").
The email claim is stored on the new user but is never used to match a person to a link.

To run the MicroZen API itself on Google ID tokens, set `MicroZen:Provider` to `google`. One provider per API host; see [#158](https://github.com/MicroZenHub/MicroZen/issues/158).

## Install

```bash
dotnet add package MicroZen.Auth.Google
```

## Usage

```csharp
using MicroZen.Auth.Google;
using MicroZen.Core.Definitions;

builder.Services.AddMicroZenGoogle(grantTypes: OAuth2GrantType.AuthorizationCodeWithPKCE);
[...]
app.UseCors();
app.UseMicroZenGoogle(); // after app.UseCors()
```

One provider per host. See the [Core README](../MicroZen.Core/README.md) to get started.
