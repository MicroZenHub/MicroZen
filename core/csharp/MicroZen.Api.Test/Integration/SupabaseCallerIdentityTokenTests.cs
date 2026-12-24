extern alias MicroZenCore;
using System.Net;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// #70 and #79: the <c>sub</c> of a really validated Supabase token reaches the caller-identity resolver.
/// Supabase <c>sub</c> is the <c>auth.users</c> UUID, so no mapping is needed.
/// </summary>
public class SupabaseCallerIdentityTokenTests
{
	private const string Allowed = "client-allowed";
	private const string Issuer = SupabaseProviderUnderTest.Issuer;

	private static async Task<(JwtTestHost Host, FakeOidcAuthority Authority)> StartAsync()
	{
		var provider = new SupabaseProviderUnderTest();
		var authority = new FakeOidcAuthority(Issuer);
		authority.AddKey();
		var host = await JwtTestHost.StartAsync(provider, authority, [SupabaseProviderUnderTest.Client(Allowed)], GrantType.AuthorizationCodeWithPKCE);
		return (host, authority);
	}

	private static Dictionary<string, object?> Claims(string sub, object? email = null, string? clientId = null) => new()
	{
		["aud"] = "authenticated",
		["role"] = "authenticated",
		["sub"] = sub,
		["email"] = email,
		["client_id"] = clientId,
	};

	[Fact]
	public async Task DirectSession_GuidSubject_ReachesResolver()
	{
		var (host, authority) = await StartAsync();
		await using var _ = host;
		var userId = Guid.NewGuid();
		Equal(userId.ToString(), await host.WhoAmIAsync(authority.MintRaw(Issuer, Claims(userId.ToString(), "user@example.com"))));
	}

	[Fact]
	public async Task OAuthClientToken_GuidSubject_ReachesResolver_AndMatchesTheDirectSession()
	{
		var (host, authority) = await StartAsync();
		await using var _ = host;
		var userId = Guid.NewGuid().ToString();
		var direct = await host.WhoAmIAsync(authority.MintRaw(Issuer, Claims(userId)));
		var client = await host.WhoAmIAsync(authority.MintRaw(Issuer, Claims(userId, clientId: Allowed)));
		Equal(userId, client);
		Equal(direct, client); // the same person sees the same organizations either way
	}

	[Fact]
	public async Task NonGuidSubject_ReachesResolver_AsNull()
	{
		var (host, authority) = await StartAsync();
		await using var _ = host;
		Equal("null", await host.WhoAmIAsync(authority.MintRaw(Issuer, Claims("not-a-guid"))));
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	public async Task MissingOrEmptyEmail_DoesNotBreakValidation(string? email)
	{
		// Phone-only users have no email.
		var (host, authority) = await StartAsync();
		await using var _ = host;
		var token = authority.MintRaw(Issuer, Claims(Guid.NewGuid().ToString(), email));
		Equal(HttpStatusCode.OK, (await host.CallAsync(token)).StatusCode);
	}
}
