![MicroZen Logo](../../../assets/microzen_color_logo.png)

# Supabase Provider

The Supabase provider validates Supabase Auth access tokens (JWTs) in your API. It checks the token against your
project's public signing keys. It never calls the Supabase API and never needs a Supabase secret.

## Install

```bash
dotnet add package MicroZen.Auth.Supabase
```

## Configuration

Tell the provider which Supabase project(s) to trust. The issuer is `https://<project-ref>.supabase.co/auth/v1`, your
custom domain with `/auth/v1`, or `https://<host>/auth/v1` for a self-hosted Supabase. This is configuration, not registry
data: the MicroZen registry has no place to store an issuer.

`appsettings.json` or `appsettings.{ASPNETCORE_ENVIRONMENT}.json` file

```json
{
  "MicroZen": {
    "Supabase": {
      "Issuers": ["https://your-project-ref.supabase.co/auth/v1"]
    }
  }
}
```

Environment variable example

```bash
MicroZen__Supabase__Issuers__0=https://your-project-ref.supabase.co/auth/v1
```

| Setting               | Default         | Meaning                                                                                                                              |
| --------------------- | --------------- | ------------------------------------------------------------------------------------------------------------------------------------ |
| `Issuers`             | (required)      | Trusted issuers, at least one. `https` only, no trailing `/`, no query. `http` is allowed only when `RequireHttpsMetadata` is false. |
| `Audience`            | `authenticated` | Required `aud`. Never blank.                                                                                                         |
| `AllowDirectSessions` | `true`          | Accept a user session that has no `client_id` (for example the dashboard's own sign-in).                                             |
| `AllowAnonymousUsers` | `false`         | Accept Supabase anonymous users (`is_anonymous: true`). They get a real user id and could create organizations.                      |
| `ImpliedScopes`       | `["api/read"]`  | Scopes added to a token that has no `scope` claim. Set one blank entry (`MicroZen__Supabase__ImpliedScopes__0=`) to turn it off.     |
| `JwksCacheDuration`   | 10 minutes      | How long the signing keys are reused. Supabase caches them for 10 minutes at its edge and asks apps not to cache longer.             |

The provider reads no secret. It never accepts the legacy JWT secret, the `anon` key, the publishable key or the secret
key, and has no setting for them.

## Usage

1. Add config values as specified above
2. [Follow instructions to get started with the MicroZen packages](../MicroZen.Core/README.md)
3. Register the provider:

```csharp
using MicroZen.Auth.Supabase;
using MicroZen.Core.Definitions;

builder.Services.AddMicroZenSupabase(null, OAuth2GrantType.AuthorizationCodeWithPKCE);
...
app.UseMicroZenSupabase(); // must run after app.UseCors()
```

## Supported OAuth2 grant types

Supabase Auth issues exactly two OAuth grants. The resource server only validates the token, so "supported" means the
package can validate the token that grant produces.

| `OAuth2GrantType`           | Supabase issues it? | This package                                                                                            |
| --------------------------- | ------------------- | ------------------------------------------------------------------------------------------------------- |
| `AuthorizationCodeWithPKCE` | Yes (always PKCE)   | Supported                                                                                               |
| `RefreshToken`              | Yes                 | Supported (same tokens, same handler)                                                                   |
| `AuthorizationCode`         | No                  | Throws `NotImplementedException` when it is the only grant; ignored when one of the above is also given |
| `ClientCredentials`         | No                  | Throws `NotImplementedException`. Machine callers use a MicroZen `X-API-Key`.                           |
| `DeviceAuthorization`       | No                  | Throws `NotImplementedException`                                                                        |

## What a token must have

- A valid signature from a key in `{issuer}/.well-known/jwks.json`. Only `RS256` and `ES256` are accepted. `HS256` is
  refused on purpose: holding the shared secret would let this service mint any user's token.
- `iss` in `Issuers`, `aud` equal to `Audience`, and a valid `exp`.
- `sub` present and `role` equal to `authenticated`. This rejects `anon` and `service_role` tokens. The Supabase `role` is a
  Postgres role. It is never mapped to a MicroZen permission.
- If the token has a `client_id`, that client must be registered in MicroZen with provider Supabase. When MicroZen removes
  the client, its tokens are denied at the next poll, even before they expire. Before the first poll, tokens with a
  `client_id` are denied.
- A token with no `client_id` is a direct session, accepted only when `AllowDirectSessions` is true.
- Scope: Supabase tokens carry no `scope` claim, so the provider adds `ImpliedScopes` (default `api/read`) to a token
  that has none. A `scope` claim the token already has, for example from a Custom Access Token Hook, is never changed.

The caller's id is the token's `sub`, which is the Supabase user UUID, so per-organization authorization works with no
extra mapping.

## Supabase-side notes

- **Asymmetric signing keys are required.** A project still on the legacy HS256 secret publishes an empty JWKS, so every
  token is rejected and the provider logs a warning. Migrate the project to asymmetric signing keys.
- **Key rotation lag.** Supabase caches the JWKS for up to 10 minutes at its edge. Publish the standby key and wait before
  you rotate. A revoked key can stay trusted here for up to that time plus `JwksCacheDuration`.
- **Revocation lag.** A signed-out or deleted user's access token stays valid until it expires (one hour by default).
- **Open sign-up.** The implied scope gives every authenticated user `api/read`. Data stays behind organization
  membership, but any caller can create an organization. If your project allows open sign-up, disable it, or set
  `ImpliedScopes` to a blank entry and add the scope with a Custom Access Token Hook.
- **Two projects, two people.** Membership is keyed on the user UUID only. One person with accounts in two trusted
  projects counts as two users. The default is one issuer.
- **Register public clients.** Supabase OAuth clients are created in the Supabase dashboard. MicroZen only catalogues the
  `client_id`. PKCE needs no secret, so register a public client.
- **One provider per API instance.** `MicroZen.Api` picks its provider with `MicroZen:Provider` (`cognito` by default, `supabase`,
  `auth0` or `google`).
