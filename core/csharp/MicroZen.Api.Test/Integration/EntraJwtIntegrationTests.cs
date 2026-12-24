extern alias MicroZenCore;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using MicroZen.Auth.Entra;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using Credentials = MicroZenCore::MicroZen.Grpc.V1.OAuth2Credentials;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// #71: JWT validation, caller control, token kind and scope handling for every Entra flow, end to end.
/// A real <c>TestServer</c> runs the real <see cref="EntraAuthProvider"/> against in-process fake Entra metadata
/// (<see cref="FakeOidcAuthority"/>, one per tenant and token version). No network, no database.
/// </summary>
public class EntraJwtIntegrationTests
{
	private const string Allowed = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
	private const string Stranger = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
	private const string V1 = "1.0";
	private const string V2 = "2.0";
	private static readonly string UserOid = Guid.NewGuid().ToString();
	private static readonly string AppOid = Guid.NewGuid().ToString();

	private static readonly Dictionary<string, GrantType> Flows = new()
	{
		["AuthorizationCode"] = GrantType.AuthorizationCode,
		["AuthorizationCodeWithPKCE"] = GrantType.AuthorizationCodeWithPKCE,
		["DeviceAuthorization"] = GrantType.DeviceAuthorization,
		["RefreshToken"] = GrantType.RefreshToken,
		["ClientCredentials"] = GrantType.ClientCredentials,
	};

	public static TheoryData<string> FlowNames() => new(Flows.Keys);

	/// <summary>Every flow, each with a v1.0 and a v2.0 token.</summary>
	public static TheoryData<string, string> FlowsAndVersions()
	{
		var data = new TheoryData<string, string>();
		foreach (var flow in Flows.Keys)
		{
			data.Add(flow, V1);
			data.Add(flow, V2);
		}
		return data;
	}

	private sealed class Fixture : IAsyncDisposable
	{
		public required JwtTestHost Host { get; init; }
		public required EntraProviderUnderTest Provider { get; init; }
		public required bool Machine { get; init; }

		/// <summary>A token that should pass: the claims a real Entra access token of this flow and version carries.</summary>
		public Dictionary<string, object?> Claims(string version, string tenant = EntraProviderUnderTest.TenantA)
		{
			var v2 = version == V2;
			var claims = new Dictionary<string, object?>
			{
				["ver"] = version,
				["tid"] = tenant,
				["aud"] = v2 ? EntraProviderUnderTest.ApiId : EntraProviderUnderTest.ApiUri,
				[v2 ? "azp" : "appid"] = Allowed,
			};
			if (Machine)
			{
				claims["roles"] = new[] { "api/read" };
				claims["sub"] = AppOid; // a service principal: sub == oid
				claims["oid"] = AppOid;
			}
			else
			{
				claims["scp"] = "api/read";
				claims["sub"] = "pairwise-subject-not-a-guid";
				claims["oid"] = UserOid;
			}
			return claims;
		}

		public static string IssuerOf(string version, string tenant = EntraProviderUnderTest.TenantA) =>
			version == V2 ? EntraProviderUnderTest.V2Issuer(tenant) : EntraProviderUnderTest.V1Issuer(tenant);

		public FakeOidcAuthority Authority(string version, string tenant = EntraProviderUnderTest.TenantA) => Provider.Authority(tenant, version);

		public string Mint(string version, Action<Dictionary<string, object?>>? change = null, string? issuer = null, SecurityKey? key = null, string tenant = EntraProviderUnderTest.TenantA)
		{
			var claims = Claims(version, tenant);
			change?.Invoke(claims);
			return Authority(version, tenant).MintRaw(issuer ?? IssuerOf(version, tenant), claims, key);
		}

		public async Task<HttpStatusCode> StatusOf(string? token, string scheme = "Bearer") => (await Host.CallAsync(token, scheme)).StatusCode;

		public ValueTask DisposeAsync() => Host.DisposeAsync();
	}

	private static async Task<Fixture> StartAsync(
		string flow,
		EntraProviderUnderTest? provider = null,
		IEnumerable<Credentials>? registrations = null,
		IReadOnlyDictionary<string, string?>? config = null)
	{
		provider ??= new EntraProviderUnderTest();
		var grant = Flows[flow];
		var host = await JwtTestHost.StartAsync(
			provider, provider.Authority(EntraProviderUnderTest.TenantA, V2), registrations ?? [EntraProviderUnderTest.Client(Allowed)], config, grant);
		return new Fixture { Host = host, Provider = provider, Machine = grant == GrantType.ClientCredentials };
	}

	// ---- Should be allowed --------------------------------------------------------------

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task ValidToken_FromAllowedClient_IsAccepted(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(version)));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task Audience_AsGuidOrAsApplicationIdUri_IsAccepted(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(version, c => c["aud"] = EntraProviderUnderTest.ApiId)));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(version, c => c["aud"] = EntraProviderUnderTest.ApiUri)));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task Token_SignedByRotatedKey_IsAcceptedAfterJwksRefresh(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(version))); // JWKS is now cached with the old key.

		var authority = f.Authority(version);
		authority.Rotate();
		var token = f.Mint(version);

		// An unknown key id triggers a JWKS refresh. BlockingJwksRefresh makes it finish inside this request.
		Equal(HttpStatusCode.OK, await f.StatusOf(token));
		True(authority.JwksRequests >= 2, "The new key should have been fetched from JWKS.");
	}

	[Fact]
	public async Task Tokens_FromTwoListedTenants_AreAccepted_AndEachUsesItsOwnKeys()
	{
		var provider = new EntraProviderUnderTest([EntraProviderUnderTest.TenantA, EntraProviderUnderTest.TenantB]);
		await using var f = await StartAsync("AuthorizationCodeWithPKCE", provider);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(V2)));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(V2, tenant: EntraProviderUnderTest.TenantB)));
		// A token that claims tenant B but is signed with tenant A's key is a forgery.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(V2, tenant: EntraProviderUnderTest.TenantB, key: f.Authority(V2).CurrentKey)));
	}

	// ---- Signature and time -------------------------------------------------------------

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task BadSignature_IsDenied(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, key: f.Authority(version).ForgedKey())));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task AlgNone_IsDenied(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		var claims = f.Claims(version);
		claims["iss"] = Fixture.IssuerOf(version);
		claims["exp"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
		static string B64(object o) => Base64UrlEncoder.Encode(JsonSerializer.Serialize(o));
		var token = $"{B64(new { alg = "none", typ = "JWT" })}.{B64(claims)}.";
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task Hs256_SignedWithTheClientSecret_IsDenied(string flow, string version)
	{
		// Entra signs with asymmetric keys. The registered client secret must never be a validation key.
		const string secret = "the-registered-client-secret-of-32-bytes!!";
		await using var f = await StartAsync(flow, registrations: [EntraProviderUnderTest.Client(Allowed, secret)]);
		var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)) { KeyId = f.Authority(version).CurrentKey.KeyId };
		var header = new JwtHeader(new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
		var payload = new JwtPayload();
		foreach (var (name, value) in f.Claims(version)) payload[name] = value;
		payload["iss"] = Fixture.IssuerOf(version);
		payload["exp"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
		var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(header, payload));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task ExpiredToken_IsDenied(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		var now = DateTimeOffset.UtcNow;
		var token = f.Mint(version, c =>
		{
			c["iat"] = now.AddHours(-2).ToUnixTimeSeconds();
			c["nbf"] = now.AddHours(-2).ToUnixTimeSeconds();
			c["exp"] = now.AddHours(-1).ToUnixTimeSeconds(); // well past the default 5 minute clock skew
		});
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task NotYetValidToken_IsDenied(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		var now = DateTimeOffset.UtcNow;
		var token = f.Mint(version, c =>
		{
			c["nbf"] = now.AddHours(1).ToUnixTimeSeconds();
			c["exp"] = now.AddHours(2).ToUnixTimeSeconds();
		});
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task MissingOrMalformedAuthorizationHeader_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		var valid = f.Mint(V2);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(null));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf("not-a-jwt"));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf("a.b.c"));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(valid, scheme: "Basic")); // right token, wrong scheme
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(valid[..^4])); // truncated signature
	}

	// ---- Issuer, version, tenant, audience ----------------------------------------------

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task WrongIssuer_IsDenied(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		const string other = "99999999-9999-9999-9999-999999999999";
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, issuer: Fixture.IssuerOf(version, other))));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, issuer: $"{EntraProviderUnderTest.Host}/common/v2.0")));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, issuer: $"{EntraProviderUnderTest.Host}/organizations/v2.0")));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, issuer: $"https://login.microsoftonline.com.evil.test/{EntraProviderUnderTest.TenantA}/v2.0")));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, issuer: Fixture.IssuerOf(version).TrimEnd('/') + "/x")));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, issuer: Fixture.IssuerOf(version).ToUpperInvariant()))); // byte for byte
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task V1IssuerWithV2Version_AndTheReverse_AreDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		// Both caller claims are present, so only the version-to-issuer match can reject these.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(V1, c => { c["ver"] = V2; c["azp"] = Allowed; })));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(V2, c => { c["ver"] = V1; c["appid"] = Allowed; })));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(V2, c => c.Remove("ver"))));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(V2, c => c["ver"] = "3.0")));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task VersionNotInAcceptedTokenVersions_IsDenied(string flow)
	{
		var v2Only = new EntraProviderUnderTest(extra: new Dictionary<string, string?> { ["MicroZen:Entra:AcceptedTokenVersions:0"] = V2 });
		await using var f = await StartAsync(flow, v2Only);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(V2)));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(V1)));

		var v1Only = new EntraProviderUnderTest(extra: new Dictionary<string, string?> { ["MicroZen:Entra:AcceptedTokenVersions:0"] = V1 });
		await using var g = await StartAsync(flow, v1Only);
		Equal(HttpStatusCode.OK, await g.StatusOf(g.Mint(V1)));
		Equal(HttpStatusCode.Unauthorized, await g.StatusOf(g.Mint(V2)));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task TidDifferentFromTheIssuerTenant_IsDenied(string flow, string version)
	{
		var provider = new EntraProviderUnderTest([EntraProviderUnderTest.TenantA, EntraProviderUnderTest.TenantB]);
		await using var f = await StartAsync(flow, provider);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c["tid"] = EntraProviderUnderTest.TenantB)));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c.Remove("tid"))));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task CorrectlySignedToken_FromATenantThatIsNotListed_IsDenied(string flow, string version)
	{
		var provider = new EntraProviderUnderTest();
		await using var f = await StartAsync(flow, provider);
		// The other tenant's metadata is reachable and the token is signed by it, so only configuration keeps it out.
		provider.Authority(EntraProviderUnderTest.TenantB, version);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, tenant: EntraProviderUnderTest.TenantB)));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task WrongAudience_IsDenied(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c["aud"] = "44444444-4444-4444-4444-444444444444")));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c["aud"] = "api://44444444-4444-4444-4444-444444444444")));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c.Remove("aud"))));
		// The calling client is not the audience either.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c["aud"] = Allowed)));
	}

	// ---- Calling application ------------------------------------------------------------

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task ValidToken_FromUnregisteredClient_IsDenied(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		var claim = version == V2 ? "azp" : "appid";
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c[claim] = Stranger)));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c.Remove(claim))));
		// Only the claim for the token's version counts.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c =>
		{
			c.Remove(claim);
			c[version == V2 ? "appid" : "azp"] = Allowed;
		})));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task ClientRemovedAfterIssuance_IsDenied(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		var token = f.Mint(version);
		Equal(HttpStatusCode.OK, await f.StatusOf(token));
		f.Host.Publish([]); // MicroZen state refresh: the client is gone.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
		f.Host.Publish([EntraProviderUnderTest.Client(Allowed)]);
		Equal(HttpStatusCode.OK, await f.StatusOf(token)); // and it is read per request, so adding it back works too
	}

	[Fact]
	public async Task OneClientRemoved_OtherClientStillAccepted()
	{
		await using var f = await StartAsync("AuthorizationCodeWithPKCE", registrations: [EntraProviderUnderTest.Client(Allowed), EntraProviderUnderTest.Client(Stranger)]);
		var stranger = f.Mint(V2, c => c["azp"] = Stranger);
		Equal(HttpStatusCode.OK, await f.StatusOf(stranger));
		f.Host.Publish([EntraProviderUnderTest.Client(Allowed)]);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(stranger));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(V2)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task Registrations_ForOtherProviders_AreNotAllowedCallers(string flow)
	{
		var notAzure = new Credentials { ClientId = Allowed, ClientSecret = "x", Provider = MicroZenCore::MicroZen.Grpc.V1.Provider.Aws };
		await using var f = await StartAsync(flow, registrations: [notAzure]);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(V2)));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(V1)));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task RealStartup_BeforeStateLoads_FailsClosed(string flow)
	{
		await using var f = await StartAsync(flow, registrations: []);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(V2)));
	}

	[Fact]
	public async Task RealStartup_WithNoStateYet_StillRegistersBearerScheme()
	{
		await using var f = await StartAsync("AuthorizationCodeWithPKCE", registrations: []);
		f.Host.Publish([EntraProviderUnderTest.Client(Allowed)]);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(V2)));
	}

	// ---- Token kind ---------------------------------------------------------------------

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task IdToken_WithNeitherScpNorRoles_IsDenied_AndNotExemptFromScope(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c =>
		{
			c.Remove("scp");
			c.Remove("roles");
		})));
		// Even a token that says it is an ID token gets no exemption.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c =>
		{
			c.Remove("scp");
			c.Remove("roles");
			c["token_use"] = "id";
		})));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenOfTheOtherKind_IsDenied(string flow)
	{
		await using var f = await StartAsync(flow);
		var userToken = f.Mint(V2, c =>
		{
			c.Remove("roles");
			c["scp"] = "api/read";
			c["sub"] = "pairwise-subject-not-a-guid";
			c["oid"] = UserOid;
		});
		var appToken = f.Mint(V2, c =>
		{
			c.Remove("scp");
			c["roles"] = new[] { "api/read" };
			c["sub"] = AppOid;
			c["oid"] = AppOid;
		});
		// The user host takes only the user token, the client-credentials host only the app token.
		Equal(f.Machine ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, await f.StatusOf(userToken));
		Equal(f.Machine ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, await f.StatusOf(appToken));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task AppShapedToken_WhereSubIsNotOid_IsDenied(string flow, string version)
	{
		await using var f = await StartAsync("ClientCredentials");
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(version)));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c["sub"] = Guid.NewGuid().ToString())));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c.Remove("sub"))));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(version, c => c.Remove("oid"))));
		_ = flow; // the flow only multiplies the cases; this host is always client credentials
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task UserTokenWithAppRoles_IsAUserToken(string flow)
	{
		await using var f = await StartAsync(flow);
		var token = f.Mint(V2, c =>
		{
			c["scp"] = "api/read";
			c["roles"] = new[] { "other.role" };
			c["sub"] = "pairwise-subject-not-a-guid";
			c["oid"] = UserOid;
		});
		Equal(f.Machine ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, await f.StatusOf(token));
	}

	// ---- Scope --------------------------------------------------------------------------

	private static void Grant(Dictionary<string, object?> claims, bool machine, params string[] values)
	{
		if (machine) claims["roles"] = values;
		else claims["scp"] = string.Join(' ', values);
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task RequiredScopeAmongOthers_IsAccepted(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(version, c => Grant(c, f.Machine, "openid", "api/write", "api/read"))));
	}

	[Theory, MemberData(nameof(FlowsAndVersions))]
	public async Task InsufficientScopeOrRole_IsForbidden(string flow, string version)
	{
		await using var f = await StartAsync(flow);
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(version, c => Grant(c, f.Machine, "api/write"))));
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(version, c => Grant(c, f.Machine, "api/read-only")))); // not a prefix match
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(version, c => Grant(c, f.Machine, "API/READ")))); // case sensitive
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task EmptyScp_IsForbidden(string flow)
	{
		await using var f = await StartAsync(flow);
		if (f.Machine) return; // an app token with no roles is not an app token (401), covered by IdToken_WithNeitherScpNorRoles
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(V2, c => c["scp"] = "")));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task RequiredScopes_Setting_IsHonoured(string flow)
	{
		var config = new Dictionary<string, string?> { ["MicroZen:RequiredScopes"] = "access_as_user MicroZen.Read" };
		await using var f = await StartAsync(flow, config: config);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(V2, c => Grant(c, f.Machine, "MicroZen.Read", "access_as_user"))));
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(V2, c => Grant(c, f.Machine, "access_as_user")))); // both are required
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(V2, c => Grant(c, f.Machine, "api/read"))));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task TokenCannotBringItsOwnScopeOrTokenUse(string flow)
	{
		await using var f = await StartAsync(flow);
		// The scope the token claims for itself is dropped; only scp / roles count.
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(V2, c =>
		{
			Grant(c, f.Machine, "api/write");
			c["scope"] = "api/read";
		})));
		// token_use = id would exempt a token from the scope check in Core, so it must be replaced.
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(V2, c =>
		{
			Grant(c, f.Machine, "api/write");
			c["token_use"] = "id";
		})));
	}

	[Theory, MemberData(nameof(FlowNames))]
	public async Task ValidatedPrincipal_KeepsRawClaimNames_AndGetsScopeAndTokenUse(string flow)
	{
		var provider = new EntraProviderUnderTest();
		await using var f = await StartAsync(flow, provider);
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(V2, c => Grant(c, f.Machine, "api/read", "api/write"))));

		var claims = provider.LastValidatedClaims;
		var types = claims.Select(c => c.Type).ToList();
		Contains("oid", types);
		Contains("tid", types);
		Contains("ver", types);
		Contains("azp", types);
		Contains(f.Machine ? "roles" : "scp", types);
		DoesNotContain(types, t => t.StartsWith("http://schemas.", StringComparison.Ordinal));
		Equal("api/read api/write", claims.Single(c => c.Type == "scope").Value);
		Equal("access", claims.Single(c => c.Type == "token_use").Value);
	}

	// ---- Registration -------------------------------------------------------------------

	[Fact]
	public async Task NoGrantType_Throws()
	{
		var provider = new EntraProviderUnderTest();
		await ThrowsAsync<NotImplementedException>(() => JwtTestHost.StartAsync(provider, provider.Authority(EntraProviderUnderTest.TenantA, V2), []));
	}

	[Fact]
	public async Task UserGrantsMixedWithClientCredentials_Throws()
	{
		var provider = new EntraProviderUnderTest();
		var authority = provider.Authority(EntraProviderUnderTest.TenantA, V2);
		await ThrowsAsync<NotImplementedException>(() =>
			JwtTestHost.StartAsync(provider, authority, [], GrantType.AuthorizationCodeWithPKCE, GrantType.ClientCredentials));
		await ThrowsAsync<NotImplementedException>(() =>
			JwtTestHost.StartAsync(provider, authority, [], GrantType.DeviceAuthorization, GrantType.ClientCredentials));
	}

	[Fact]
	public async Task SeveralUserGrants_AreAllowedTogether()
	{
		var provider = new EntraProviderUnderTest();
		await using var host = await JwtTestHost.StartAsync(
			provider, provider.Authority(EntraProviderUnderTest.TenantA, V2), [EntraProviderUnderTest.Client(Allowed)],
			GrantType.AuthorizationCode, GrantType.AuthorizationCodeWithPKCE, GrantType.DeviceAuthorization, GrantType.RefreshToken);
		var claims = new Dictionary<string, object?>
		{
			["ver"] = V2,
			["tid"] = EntraProviderUnderTest.TenantA,
			["aud"] = EntraProviderUnderTest.ApiId,
			["azp"] = Allowed,
			["scp"] = "api/read",
			["sub"] = "s",
			["oid"] = UserOid,
		};
		var token = provider.Authority(EntraProviderUnderTest.TenantA, V2).MintRaw(EntraProviderUnderTest.V2Issuer(EntraProviderUnderTest.TenantA), claims);
		Equal(HttpStatusCode.OK, (await host.CallAsync(token)).StatusCode);
	}

	public static TheoryData<string> BadTenantLists() => new()
	{
		"common", "organizations", "consumers", "contoso.onmicrosoft.com", "not-a-guid", "00000000-0000-0000-0000-000000000000",
	};

	[Theory, MemberData(nameof(BadTenantLists))]
	public async Task Startup_WithANonGuidTenant_Throws(string tenant)
	{
		var provider = new EntraProviderUnderTest([EntraProviderUnderTest.TenantA, tenant]);
		await ThrowsAsync<ArgumentException>(() => JwtTestHost.StartAsync(provider, provider.Authority(EntraProviderUnderTest.TenantA, V2), [], GrantType.AuthorizationCodeWithPKCE));
	}

	[Fact]
	public async Task Startup_WithNoTenants_Throws()
	{
		var provider = new EntraProviderUnderTest([]);
		await ThrowsAsync<ArgumentException>(() => JwtTestHost.StartAsync(provider, provider.Authority(EntraProviderUnderTest.TenantA, V2), [], GrantType.AuthorizationCodeWithPKCE));
	}

	[Fact]
	public async Task Startup_WithNoAudiences_Throws()
	{
		var provider = new EntraProviderUnderTest(audiences: []);
		await ThrowsAsync<ArgumentException>(() => JwtTestHost.StartAsync(provider, provider.Authority(EntraProviderUnderTest.TenantA, V2), [], GrantType.ClientCredentials));
	}

	[Theory]
	[InlineData("MicroZen:Entra:Instance", "http://login.microsoftonline.com")]
	[InlineData("MicroZen:Entra:Instance", "login.microsoftonline.com")]
	[InlineData("MicroZen:Entra:AcceptedTokenVersions:0", "3.0")]
	public async Task Startup_WithAnInvalidOptionalSetting_Throws(string key, string value)
	{
		var provider = new EntraProviderUnderTest(extra: new Dictionary<string, string?> { [key] = value });
		await ThrowsAsync<ArgumentException>(() => JwtTestHost.StartAsync(provider, provider.Authority(EntraProviderUnderTest.TenantA, V2), [], GrantType.AuthorizationCodeWithPKCE));
	}
}
