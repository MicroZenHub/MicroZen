extern alias MicroZenCore;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.IdentityModel.Tokens;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;
using GrpcProvider = MicroZenCore::MicroZen.Grpc.V1.Provider;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// #73: Google ID token validation and client access control for every supported flow, end to end.
/// A real <c>TestServer</c> runs the real <c>GoogleAuthProvider</c> against an in-process fake authority
/// that plays accounts.google.com. No network, no database. Every flow yields the same token shape (an ID token).
/// </summary>
public class GoogleJwtIntegrationTests
{
	private const string Allowed = "1234567890-allowed.apps.googleusercontent.com";
	private const string Stranger = "1234567890-stranger.apps.googleusercontent.com";
	private const string AwsClient = "aws-client-id";
	private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

	private static readonly Dictionary<string, GrantType> Flows = new()
	{
		["AuthorizationCode"] = GrantType.AuthorizationCode,
		["AuthorizationCodeWithPKCE"] = GrantType.AuthorizationCodeWithPKCE,
		["DeviceAuthorization"] = GrantType.DeviceAuthorization,
		["RefreshToken"] = GrantType.RefreshToken,
	};

	public static TheoryData<string> FlowNames() => new(Flows.Keys);

	private sealed class Fixture : IAsyncDisposable
	{
		public required JwtTestHost Host { get; init; }
		public required FakeOidcAuthority Authority { get; init; }

		public string Mint(Action<Dictionary<string, object?>>? change = null, string issuer = GoogleProviderUnderTest.Issuer, SecurityKey? key = null) =>
			GoogleTokens.Mint(Authority, Allowed, issuer, change, key);

		public async Task<HttpStatusCode> StatusOf(string? token, string scheme = "Bearer") => (await Host.CallAsync(token, scheme)).StatusCode;
		public ValueTask DisposeAsync() => Host.DisposeAsync();
	}

	private static async Task<Fixture> StartAsync(string flow, bool withState = true)
	{
		var provider = new GoogleProviderUnderTest();
		var authority = new FakeOidcAuthority(GoogleProviderUnderTest.Issuer);
		authority.AddKey();
		var registrations = withState
			? [GoogleProviderUnderTest.Client(Allowed), GoogleProviderUnderTest.Client(AwsClient, GrpcProvider.Aws)]
			: Array.Empty<MicroZenCore::MicroZen.Grpc.V1.OAuth2Credentials>();
		var host = await JwtTestHost.StartAsync(provider, authority, registrations, Flows[flow]);
		return new Fixture { Host = host, Authority = authority };
	}

	// ---- Should be allowed --------------------------------------------------------------

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ValidIdToken_FromAllowedClient_IsAccepted(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint()));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ValidIdToken_WithIssuerWithoutScheme_IsAccepted(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(issuer: "accounts.google.com")));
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
	public async Task IdToken_WithoutScopeClaim_IsAccepted(string flow)
	{
		// Google ID tokens never carry a scope; the aud check is the access gate.
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(c => c.Remove("scope"))));
	}

	[Fact]
	public async Task IdToken_CarryingItsOwnTokenUse_DoesNotChangeTheScopeExemption()
	{
		// A token that says token_use=access would be scope-checked (and denied: no scope) if the package trusted it.
		await using var f = await StartAsync("AuthorizationCode");
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(c => c["token_use"] = "access")));
	}

	[Fact]
	public async Task IdToken_WithSubjectOf255Characters_IsAccepted()
	{
		await using var f = await StartAsync("AuthorizationCode");
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(c => c["sub"] = new string('1', 255))));
	}

	// ---- Should be denied: the token itself ---------------------------------------------

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ExpiredToken_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		// Issued 2h ago, expired 1h ago; well past the default 5 minute clock skew.
		var token = f.Mint(c =>
		{
			c["iat"] = GoogleTokens.Unix(Now.AddHours(-2));
			c["nbf"] = GoogleTokens.Unix(Now.AddHours(-2));
			c["exp"] = GoogleTokens.Unix(Now.AddHours(-1));
		});
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task NotYetValidToken_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		var token = f.Mint(c =>
		{
			c["nbf"] = GoogleTokens.Unix(Now.AddHours(1));
			c["exp"] = GoogleTokens.Unix(Now.AddHours(2));
		});
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task BadSignature_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(key: f.Authority.ForgedKey())));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task AlgNone_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(GoogleTokens.Unsigned(Allowed)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task Hs256WithUnknownSecret_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(GoogleTokens.Hs256(Allowed, f.Authority.CurrentKey.KeyId)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task Es256Token_FromAPublishedKey_IsDenied(string flow)
	{
		// Google signs with RS256 only. A validly signed ES256 token must not pass, even with a key the JWKS publishes.
		await using var f = await StartAsync(flow);
		var ecKey = f.Authority.AddEcKey();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(key: ecKey)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task WrongIssuer_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(issuer: "https://accounts.google.com/")));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(issuer: "https://accounts.google.com.evil.example")));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(issuer: "https://cognito-idp.us-east-1.amazonaws.com/us-east-1_OTHERPOOL")));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenWithoutSubject_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c.Remove("sub"))));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenWithSubjectOf256Characters_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c["sub"] = new string('1', 256))));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task CognitoShapedToken_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		// An access token: no aud, the client in client_id, token_use=access.
		var token = f.Mint(c =>
		{
			c.Remove("aud");
			c.Remove("azp");
			c["client_id"] = Allowed;
			c["token_use"] = "access";
			c["scope"] = "api/read";
		});
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	// ---- Should be denied: the client ---------------------------------------------------

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ValidToken_FromUnregisteredClient_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(GoogleTokens.Mint(f.Authority, Stranger)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ValidToken_FromClientRegisteredWithAnotherProvider_IsDenied(string flow)
	{
		// Correctly signed and in date, and the client is in state, but it is an AWS registration, not a Google one.
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(GoogleTokens.Mint(f.Authority, AwsClient)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task AudienceArray_WithOneUnknownValue_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(c => c["aud"] = new[] { Allowed, Stranger })));
	}

	[Fact]
	public async Task ClientRemovedAfterIssuance_IsDenied()
	{
		await using var f = await StartAsync("AuthorizationCode");
		var token = f.Mint();
		Equal(HttpStatusCode.OK, await f.StatusOf(token));
		f.Host.Publish([]); // MicroZen state refresh: the client is gone.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Fact]
	public async Task ClientAddedAfterStartup_IsAcceptedWithoutRestart()
	{
		await using var f = await StartAsync("AuthorizationCode", withState: false);
		var token = f.Mint();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token)); // no state yet: fail closed
		f.Host.Publish([GoogleProviderUnderTest.Client(Allowed)]);
		Equal(HttpStatusCode.OK, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task BeforeStateLoads_FailsClosed(string flow)
	{
		await using var f = await StartAsync(flow, withState: false);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint()));
	}

	// ---- Should be denied: the request --------------------------------------------------

	[Theory, MemberData(nameof(FlowNames))]
	public async Task OpaqueAccessToken_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf("ya29.test-access-token-is-not-a-jwt"));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf("not-a-jwt"));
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
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf("a.b.c"));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(valid, scheme: "Basic")); // right token, wrong scheme
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(valid[..^4])); // truncated signature
	}

	[Fact]
	public async Task ApiKeyHeaderOnly_IsDeniedOnBearerRoute()
	{
		await using var f = await StartAsync("AuthorizationCode");
		using var request = new HttpRequestMessage(HttpMethod.Get, JwtTestHost.ProtectedPath);
		request.Headers.Add("X-API-Key", "test-key");
		Equal(HttpStatusCode.Unauthorized, (await f.Host.Client.SendAsync(request)).StatusCode);
	}

	[Fact]
	public async Task GoogleIdToken_SentAsApiKey_DoesNotAuthenticate()
	{
		await using var f = await StartAsync("AuthorizationCode");
		using var request = new HttpRequestMessage(HttpMethod.Get, JwtTestHost.ProtectedPath);
		request.Headers.Add("X-API-Key", f.Mint());
		Equal(HttpStatusCode.Unauthorized, (await f.Host.Client.SendAsync(request)).StatusCode);
	}

	[Fact]
	public async Task RealStartup_WithNoStateYet_StillRegistersBearerScheme()
	{
		var provider = new GoogleProviderUnderTest();
		var authority = new FakeOidcAuthority(GoogleProviderUnderTest.Issuer);
		authority.AddKey();
		await using var host = await JwtTestHost.StartAsync(provider, authority, [], GrantType.AuthorizationCodeWithPKCE);
		host.Publish([GoogleProviderUnderTest.Client(Allowed)]);
		Equal(HttpStatusCode.OK, (await host.CallAsync(GoogleTokens.Mint(authority, Allowed))).StatusCode);
	}
}
