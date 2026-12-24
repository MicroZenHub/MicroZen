extern alias MicroZenCore;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// #72 / #79: what the caller-identity resolver makes of a really validated Auth0 token.
/// Auth0 <c>sub</c> is <c>{connection}|{id}</c>, never a Guid, so user RPCs on a MicroZen API host that used Auth0
/// would answer 403 until the identity link table (#154) exists. <c>MicroZen:UserIdClaims</c> is the operator workaround.
/// </summary>
public class Auth0IdentityTests
{
	private const string Allowed = "client-allowed";
	private const string UserIdClaim = "https://microzen.io/user_id";

	private static async Task<(JwtTestHost Host, FakeOidcAuthority Authority)> StartAsync(GrantType grant, IReadOnlyDictionary<string, string?>? config = null)
	{
		var provider = new Auth0ProviderUnderTest();
		var authority = new FakeOidcAuthority($"https://{Auth0ProviderUnderTest.Domain}");
		authority.AddKey();
		var host = await JwtTestHost.StartAsync(provider, authority, [Auth0ProviderUnderTest.Client(Allowed)], config, grant);
		return (host, authority);
	}

	private static string Mint(FakeOidcAuthority authority, string sub, Dictionary<string, object?>? extra = null)
	{
		var claims = new Dictionary<string, object?>
		{
			["sub"] = sub,
			["aud"] = Auth0ProviderUnderTest.Audience,
			["azp"] = Allowed,
			["scope"] = Auth0ProviderUnderTest.RequiredScope,
		};
		foreach (var (k, v) in extra ?? []) claims[k] = v;
		return authority.MintRaw($"https://{Auth0ProviderUnderTest.Domain}/", claims);
	}

	[Fact]
	public async Task UserToken_Auth0Subject_ResolverReturnsNull()
	{
		var (host, authority) = await StartAsync(GrantType.AuthorizationCodeWithPKCE);
		await using var _ = host;
		Equal("null", await host.WhoAmIAsync(Mint(authority, "auth0|abc123")));
	}

	[Fact]
	public async Task MachineToken_ClientAtClientsSubject_ResolverReturnsNull()
	{
		var (host, authority) = await StartAsync(GrantType.ClientCredentials);
		await using var _ = host;
		Equal("null", await host.WhoAmIAsync(Mint(authority, Allowed + "@clients", new() { ["gty"] = "client-credentials" })));
	}

	[Fact]
	public async Task UserIdClaimsConfigured_NamespacedGuidClaim_ReachesResolver()
	{
		var userId = Guid.NewGuid();
		var (host, authority) = await StartAsync(GrantType.AuthorizationCodeWithPKCE,
			new Dictionary<string, string?> { ["MicroZen:UserIdClaims:0"] = UserIdClaim });
		await using var _ = host;
		Equal(userId.ToString(), await host.WhoAmIAsync(Mint(authority, "auth0|abc123", new() { [UserIdClaim] = userId.ToString() })));
	}

	[Fact]
	public async Task UserIdClaimsConfigured_ClaimAbsent_ResolverReturnsNull_AndDoesNotFallBackToSub()
	{
		var (host, authority) = await StartAsync(GrantType.AuthorizationCodeWithPKCE,
			new Dictionary<string, string?> { ["MicroZen:UserIdClaims:0"] = UserIdClaim });
		await using var _ = host;
		// Even a Guid-shaped sub is ignored when the operator named another claim: fail closed.
		Equal("null", await host.WhoAmIAsync(Mint(authority, Guid.NewGuid().ToString())));
	}
}
