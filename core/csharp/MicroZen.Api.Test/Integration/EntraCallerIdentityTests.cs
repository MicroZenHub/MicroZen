extern alias MicroZenCore;
using System.Net;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// #71 and #79: the <c>oid</c> of a really validated Entra user token reaches the caller-identity resolver when the
/// deployment sets <c>MicroZen:UserIdClaims</c>. With the defaults an Entra user is unmappable (the resolver returns
/// null and per-organization calls answer PermissionDenied), which is the accepted behavior.
/// </summary>
public class EntraCallerIdentityTests
{
	private const string Allowed = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

	private static readonly Dictionary<string, string?> OidThenSub = new()
	{
		["MicroZen:UserIdClaims:0"] = "oid",
		["MicroZen:UserIdClaims:1"] = "sub",
	};

	private static Dictionary<string, object?> UserClaims(string oid, string sub = "pairwise-subject-not-a-guid") => new()
	{
		["ver"] = "2.0",
		["tid"] = EntraProviderUnderTest.TenantA,
		["aud"] = EntraProviderUnderTest.ApiId,
		["azp"] = Allowed,
		["scp"] = "api/read",
		["sub"] = sub,
		["oid"] = oid,
	};

	private static async Task<(JwtTestHost Host, EntraProviderUnderTest Provider)> StartAsync(
		GrantType grant, IReadOnlyDictionary<string, string?>? config = null)
	{
		var provider = new EntraProviderUnderTest();
		var host = await JwtTestHost.StartAsync(
			provider, provider.Authority(EntraProviderUnderTest.TenantA, "2.0"), [EntraProviderUnderTest.Client(Allowed)], config, grant);
		return (host, provider);
	}

	private static string Mint(EntraProviderUnderTest provider, Dictionary<string, object?> claims) =>
		provider.Authority(EntraProviderUnderTest.TenantA, "2.0").MintRaw(EntraProviderUnderTest.V2Issuer(EntraProviderUnderTest.TenantA), claims);

	public static TheoryData<GrantType> UserGrants() => new()
	{
		GrantType.AuthorizationCode,
		GrantType.AuthorizationCodeWithPKCE,
		GrantType.DeviceAuthorization,
		GrantType.RefreshToken,
	};

	[Theory, MemberData(nameof(UserGrants))]
	public async Task UserToken_OidIsWhatTheResolverReturns_WhenConfigured(GrantType grant)
	{
		var (host, provider) = await StartAsync(grant, OidThenSub);
		await using var _ = host;
		var oid = Guid.NewGuid().ToString();

		Equal(oid, await host.WhoAmIAsync(Mint(provider, UserClaims(oid))));
	}

	[Fact]
	public async Task UserToken_WithDefaultUserIdClaims_IsUnmappable()
	{
		// sub is pairwise and not a GUID, so with the defaults (sub, NameIdentifier) there is no user id.
		var (host, provider) = await StartAsync(GrantType.AuthorizationCodeWithPKCE);
		await using var _ = host;

		Equal("null", await host.WhoAmIAsync(Mint(provider, UserClaims(Guid.NewGuid().ToString()))));
	}

	[Fact]
	public async Task TokenWithoutOid_FallsThroughToSub()
	{
		var (host, provider) = await StartAsync(GrantType.AuthorizationCodeWithPKCE, OidThenSub);
		await using var _ = host;
		var sub = Guid.NewGuid();
		var claims = UserClaims("unused", sub.ToString());
		claims.Remove("oid");

		Equal(sub.ToString(), await host.WhoAmIAsync(Mint(provider, claims)));
	}

	[Fact]
	public async Task AppToken_NeverReachesTheResolver_OnAUserHost()
	{
		var (host, provider) = await StartAsync(GrantType.AuthorizationCodeWithPKCE, OidThenSub);
		await using var _ = host;
		var servicePrincipal = Guid.NewGuid().ToString();
		var claims = UserClaims(servicePrincipal, servicePrincipal);
		claims.Remove("scp");
		claims["roles"] = new[] { "api/read" };

		Equal(HttpStatusCode.Unauthorized, (await host.CallAsync(Mint(provider, claims))).StatusCode);
	}
}
