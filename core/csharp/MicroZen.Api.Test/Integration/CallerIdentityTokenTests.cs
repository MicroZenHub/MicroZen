extern alias MicroZenCore;
using System.Net;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// #79: the <c>sub</c> of a really validated Cognito token reaches the caller-identity resolver.
/// Same harness as <see cref="CognitoJwtIntegrationTests"/>: real provider validation, in-process authority.
/// <c>DefaultInboundClaimTypeMap</c> is cleared in the host, so the raw <c>sub</c> is the claim (no fallback used).
/// </summary>
public class CallerIdentityTokenTests
{
	private const string Allowed = "client-allowed";

	/// <summary>The user-token flows this API serves: ID token (code flows) and access token (device, refresh).</summary>
	public static TheoryData<GrantType, string> UserFlows() => new()
	{
		{ GrantType.AuthorizationCode, "id" },
		{ GrantType.AuthorizationCodeWithPKCE, "id" },
		{ GrantType.DeviceAuthorization, "access" },
		{ GrantType.RefreshToken, "access" },
	};

	private static async Task<(JwtTestHost Host, FakeOidcAuthority Authority, string Issuer)> StartAsync(GrantType grant)
	{
		var provider = new CognitoProviderUnderTest();
		var allowed = CognitoProviderUnderTest.Client(Allowed);
		var issuer = provider.IssuerFor(allowed);
		var authority = new FakeOidcAuthority(issuer);
		authority.AddKey();
		return (await JwtTestHost.StartAsync(provider, authority, [allowed], grant), authority, issuer);
	}

	[Theory, MemberData(nameof(UserFlows))]
	public async Task UserToken_GuidSubject_ReachesResolver(GrantType grant, string tokenUse)
	{
		var (host, authority, issuer) = await StartAsync(grant);
		await using var _ = host;
		var userId = Guid.NewGuid();

		var token = authority.Mint(new TokenSpec { Issuer = issuer, ClientId = Allowed, TokenUse = tokenUse, Subject = userId.ToString() });

		Equal(userId.ToString(), await host.WhoAmIAsync(token));
	}

	[Fact]
	public async Task MachineToken_SubIsClientId_IsNotAGuid_ResolverReturnsNull()
	{
		// client-credentials: Cognito sets sub = client id. If a deployment ever enabled this grant on the API,
		// every tenant-scoped RPC would answer 403 because the resolver finds no user.
		var (host, authority, issuer) = await StartAsync(GrantType.ClientCredentials);
		await using var _ = host;

		var token = authority.Mint(new TokenSpec { Issuer = issuer, ClientId = Allowed, TokenUse = "access", Subject = Allowed });

		Equal("null", await host.WhoAmIAsync(token));
	}

	[Fact]
	public async Task UserApi_RejectsMachineToken_BeforeTheResolverIsReached()
	{
		var (host, authority, issuer) = await StartAsync(GrantType.AuthorizationCodeWithPKCE);
		await using var _ = host;

		var token = authority.Mint(new TokenSpec { Issuer = issuer, ClientId = Allowed, TokenUse = "access", Subject = Allowed });

		Equal(HttpStatusCode.Unauthorized, (await host.CallAsync(token)).StatusCode);
	}
}
