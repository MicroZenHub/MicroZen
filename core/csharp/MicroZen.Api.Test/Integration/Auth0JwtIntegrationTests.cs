extern alias MicroZenCore;
using System.Net;
using Microsoft.IdentityModel.Tokens;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using CoreProvider = MicroZenCore::MicroZen.Grpc.V1.Provider;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// #72: JWT validation and client access control for every Auth0 flow, end to end.
/// A real <c>TestServer</c> runs the real <c>Auth0AuthProvider</c> against an in-process fake OIDC authority
/// (<see cref="FakeOidcAuthority"/>). No network, no database. Every test runs once per flow; a flow only changes
/// which grant is wired and which token shape (user or machine) that grant yields.
/// </summary>
public class Auth0JwtIntegrationTests
{
	private const string Allowed = "client-allowed";
	private const string Stranger = "client-not-registered";
	private const string Api = Auth0ProviderUnderTest.Audience;
	private const string Userinfo = "https://" + Auth0ProviderUnderTest.Domain + "/userinfo";
	private const string Scope = "openid " + Auth0ProviderUnderTest.RequiredScope;
	private static readonly string Issuer = new Auth0ProviderUnderTest().IssuerFor(Auth0ProviderUnderTest.Client(Allowed));
	private static readonly long Hour = 3600;

	private static readonly Dictionary<string, (GrantType Grant, bool Machine, string? Gty)> Flows = new()
	{
		["AuthorizationCode"] = (GrantType.AuthorizationCode, false, "authorization_code"),
		["AuthorizationCodeWithPKCE"] = (GrantType.AuthorizationCodeWithPKCE, false, "authorization_code"),
		["ClientCredentials"] = (GrantType.ClientCredentials, true, "client-credentials"),
		["DeviceAuthorization"] = (GrantType.DeviceAuthorization, false, null),
		["RefreshToken"] = (GrantType.RefreshToken, false, "refresh_token"),
	};

	public static TheoryData<string> FlowNames() => new(Flows.Keys);

	private sealed class Fixture : IAsyncDisposable
	{
		public required JwtTestHost Host { get; init; }
		public required FakeOidcAuthority Authority { get; init; }
		public required bool Machine { get; init; }
		public string? Gty { get; init; }

		/// <summary>The claims of a default-profile access token for this flow.</summary>
		public Dictionary<string, object?> Claims() => new()
		{
			["sub"] = Machine ? Allowed + "@clients" : "auth0|abc123",
			["aud"] = Machine ? Api : new[] { Api, Userinfo },
			["azp"] = Allowed,
			["scope"] = Scope,
			["gty"] = Gty,
		};

		public string Mint(Action<Dictionary<string, object?>>? change = null, SecurityKey? key = null, IReadOnlyDictionary<string, object>? header = null)
		{
			var claims = Claims();
			change?.Invoke(claims);
			return Authority.MintRaw(Issuer, claims, key, header);
		}

		public string MintWithIssuer(string issuer, Action<Dictionary<string, object?>>? change = null)
		{
			var claims = Claims();
			change?.Invoke(claims);
			return Authority.MintRaw(issuer, claims);
		}

		public async Task<HttpStatusCode> StatusOf(string? token, string scheme = "Bearer") => (await Host.CallAsync(token, scheme)).StatusCode;
		public ValueTask DisposeAsync() => Host.DisposeAsync();
	}

	private static FakeOidcAuthority NewAuthority()
	{
		// Auth0's real discovery and JWKS live at https://{domain}/.well-known/..., so the authority has no trailing slash.
		var authority = new FakeOidcAuthority($"https://{Auth0ProviderUnderTest.Domain}");
		authority.AddKey();
		return authority;
	}

	private static async Task<Fixture> StartAsync(string flow, Auth0ProviderUnderTest? provider = null, params CoreProvider[] clientProviders)
	{
		var (grant, machine, gty) = Flows[flow];
		var authority = NewAuthority();
		var registrations = (clientProviders.Length == 0 ? [CoreProvider.Auth0] : clientProviders)
			.Select(p => Auth0ProviderUnderTest.Client(Allowed, p));
		var host = await JwtTestHost.StartAsync(provider ?? new Auth0ProviderUnderTest(), authority, registrations, grant);
		return new Fixture { Host = host, Authority = authority, Machine = machine, Gty = gty };
	}

	// ---- Should be allowed --------------------------------------------------------------

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ValidToken_FromAllowedClient_IsAccepted(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint()));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task Token_SignedByRotatedKey_IsAcceptedAfterJwksRefresh(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint())); // JWKS is now cached with the old key.

		f.Authority.Rotate();
		var newToken = f.Mint();

		// An unknown key id triggers a JWKS refresh. BlockingJwksRefresh makes it finish inside this request.
		Equal(HttpStatusCode.OK, await f.StatusOf(newToken));
		True(f.Authority.JwksRequests >= 2, "The new key should have been fetched from JWKS.");
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task AudienceArrayContainingApi_IsAccepted(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(c => c["aud"] = new[] { Userinfo, Api })));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task Rfc9068Profile_IsAccepted(string flow)
	{
		await using var f = await StartAsync(flow);
		// client_id instead of azp, no gty, a jti, and the at+jwt header type.
		var token = f.Mint(c =>
		{
			c.Remove("azp");
			c["gty"] = null;
			c["client_id"] = Allowed;
			c["jti"] = Guid.NewGuid().ToString();
			c["sub"] = f.Machine ? Allowed : "auth0|abc123";
		}, header: new Dictionary<string, object> { ["typ"] = "at+jwt" });
		Equal(HttpStatusCode.OK, await f.StatusOf(token));
	}

	[Fact]
	public async Task MachineToken_SubEqualsClientIdAtClients_IsAccepted()
	{
		await using var f = await StartAsync("ClientCredentials");
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(c => { c["sub"] = Allowed + "@clients"; c["gty"] = null; })));
	}

	// ---- Should be denied ---------------------------------------------------------------

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ExpiredToken_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		// 2h old and expired 1h ago; well past the default 5 minute clock skew.
		var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		var token = f.Mint(c => { c["iat"] = now - 2 * Hour; c["nbf"] = now - 2 * Hour; c["exp"] = now - Hour; });
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task NotYetValidToken_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		var token = f.Mint(c => { c["nbf"] = now + Hour; c["exp"] = now + 2 * Hour; });
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenWithoutExpiration_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c["exp"] = null)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task BadSignature_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(key: f.Authority.ForgedKey())));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task WrongIssuer_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.MintWithIssuer("https://other-tenant.us.auth0.com/")));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task IssuerWithoutTrailingSlash_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.MintWithIssuer($"https://{Auth0ProviderUnderTest.Domain}")));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task WrongAudience_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c["aud"] = "https://some-other-api.example")));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c["aud"] = new[] { "https://some-other-api.example", Userinfo })));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c["aud"] = null)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task IdToken_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		// An ID token is for the client app: aud is the client id, there is no API scope.
		var token = f.Mint(c => { c["aud"] = Allowed; c["scope"] = null; c["azp"] = null; c["gty"] = null; });
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
		// Even with a scope and the client in azp, aud = client id is not the API.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c["aud"] = Allowed)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task AlgNone_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		var token = FakeOidcAuthority.MintUnsigned(new TokenSpec { Issuer = Issuer, ClientId = Allowed, Subject = "auth0|abc123" });
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task WrongAlgorithm_Es256_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		var ec = f.Authority.AddEcKey(); // published in JWKS, so the signature itself is valid
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(key: ec)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task Hs256SignedWithClientSecret_IsDenied(string flow)
	{
		// The attacker knows the client secret MicroZen stores. Make it a key the validator would accept,
		// so only the RS256-only rule stops the token.
		var secret = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(Auth0ProviderUnderTest.Client(Allowed).ClientSecret))
		{
			KeyId = "key-1",
		};
		await using var f = await StartAsync(flow, new Auth0ProviderUnderTest { ExtraSigningKey = secret });
		var token = f.Authority.Mint(new TokenSpec
		{
			Issuer = Issuer,
			ClientId = Allowed,
			OmitCognitoClaims = true,
			Audience = Api,
			Subject = f.Machine ? Allowed + "@clients" : "auth0|abc123",
			Scope = Scope,
			Algorithm = SecurityAlgorithms.HmacSha256,
			Claims = new Dictionary<string, object?> { ["azp"] = Allowed, ["gty"] = f.Gty },
		}, secret);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ValidToken_FromUnregisteredClient_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		var token = f.Mint(c =>
		{
			c["azp"] = Stranger;
			if (f.Machine) c["sub"] = Stranger + "@clients";
		});
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ValidToken_FromClientOfAnotherProvider_IsDenied(string flow)
	{
		// MicroZen holds this client id, but registered for AWS Cognito. It is not an Auth0 client.
		await using var f = await StartAsync(flow, null, CoreProvider.Aws);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint()));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ClientRemovedAfterIssuance_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		var token = f.Mint();
		Equal(HttpStatusCode.OK, await f.StatusOf(token));
		f.Host.Publish([]); // MicroZen state refresh: the client is gone.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenWithDisagreeingAzpAndClientId_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c["client_id"] = Stranger)));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(c => c["client_id"] = Allowed)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenWithoutAnyClientClaim_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c.Remove("azp"))));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task MissingAuthorizationHeader_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(null));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task MalformedAuthorizationHeader_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		var valid = f.Mint();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf("not-a-jwt"));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf("a.b.c"));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(valid, scheme: "Basic")); // right token, wrong scheme
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(valid[..^4])); // truncated signature
	}

	// ---- Scope (Core's policy, MicroZen:RequiredScopes = read:clients) -------------------

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenWithMissingScope_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(c => c["scope"] = null)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenWithInsufficientScope_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(c => c["scope"] = "write:clients")));
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(c => c["scope"] = "read:clients-only"))); // not a prefix match
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(c => c["scope"] = "")));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenWithRequiredScopeAmongOthers_IsAccepted(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(c => c["scope"] = "openid write:clients read:clients")));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenCarryingTokenUseId_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		// Core skips the scope check for token_use = id. A tenant Action could add that claim; it must never get through.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => { c["token_use"] = "id"; c["scope"] = null; })));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c["token_use"] = "access")));
	}

	// ---- User versus machine --------------------------------------------------------------

	[Fact]
	public async Task UserTokenOnMachineApi_IsDenied()
	{
		await using var f = await StartAsync("ClientCredentials");
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => { c["sub"] = "auth0|abc123"; c["gty"] = null; })));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task MachineTokenOnUserApi_IsDenied(string flow)
	{
		if (flow == "ClientCredentials") return; // the machine API is the other half of this pair
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => { c["sub"] = Allowed + "@clients"; c["gty"] = "client-credentials"; })));
		// RFC 9068 shape: no gty, sub is the client id.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => { c["sub"] = Allowed; c["gty"] = null; })));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenWithMissingSubject_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c.Remove("sub"))));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c["sub"] = "")));
	}

	// ---- Startup and the JWKS host ---------------------------------------------------------

	[Fact]
	public async Task RealStartup_WithNoStateYet_StillRegistersBearerScheme()
	{
		var provider = new Auth0ProviderUnderTest();
		var authority = NewAuthority();
		await using var host = await JwtTestHost.StartAsync(provider, authority, [], GrantType.AuthorizationCodeWithPKCE);
		host.Publish([Auth0ProviderUnderTest.Client(Allowed)]);
		var token = authority.MintRaw(Issuer, new Dictionary<string, object?>
		{
			["sub"] = "auth0|abc123",
			["aud"] = Api,
			["azp"] = Allowed,
			["scope"] = Scope,
		});
		Equal(HttpStatusCode.OK, (await host.CallAsync(token)).StatusCode);
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task RealStartup_BeforeStateLoads_FailsClosed(string flow)
	{
		var (grant, machine, _) = Flows[flow];
		var authority = NewAuthority();
		await using var host = await JwtTestHost.StartAsync(new Auth0ProviderUnderTest(), authority, [], grant);
		var token = authority.MintRaw(Issuer, new Dictionary<string, object?>
		{
			["sub"] = machine ? Allowed + "@clients" : "auth0|abc123",
			["aud"] = Api,
			["azp"] = Allowed,
			["scope"] = Scope,
		});
		Equal(HttpStatusCode.Unauthorized, (await host.CallAsync(token)).StatusCode);
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task JwksHostDown_NothingCached_IsDenied(string flow)
	{
		var (grant, machine, _) = Flows[flow];
		// The authority answers for another host, so discovery for the configured domain is a 404 and no key is ever cached.
		var elsewhere = new FakeOidcAuthority("https://elsewhere.example");
		var key = elsewhere.AddKey();
		await using var host = await JwtTestHost.StartAsync(new Auth0ProviderUnderTest(), elsewhere, [Auth0ProviderUnderTest.Client(Allowed)], grant);
		var token = elsewhere.MintRaw(Issuer, new Dictionary<string, object?>
		{
			["sub"] = machine ? Allowed + "@clients" : "auth0|abc123",
			["aud"] = Api,
			["azp"] = Allowed,
			["scope"] = Scope,
		}, key);
		Equal(HttpStatusCode.Unauthorized, (await host.CallAsync(token)).StatusCode);
	}
}
