extern alias MicroZenCore;
using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// Issue #158 (PR 1): each provider package registers its JWT handler and names its <c>JwtBearerOptions</c> under the scheme
/// it is given, not under a hard-coded "Bearer". Each test hosts the real package under <c>Bearer:test</c> (the host's default
/// scheme), then checks that the scheme exists, "Bearer" does not, a good token is accepted and a forged one is not.
/// </summary>
public class NamedSchemeRegistrationTests
{
	private const string Named = "Bearer:test";
	private const string Allowed = "client-allowed";

	private static async Task AssertRegisteredUnderNamedSchemeAsync(JwtTestHost host, string good, string forged)
	{
		var schemes = host.Services.GetRequiredService<IAuthenticationSchemeProvider>();
		NotNull(await schemes.GetSchemeAsync(Named));
		Null(await schemes.GetSchemeAsync("Bearer"));
		Equal(HttpStatusCode.OK, (await host.CallAsync(good)).StatusCode);
		Equal(HttpStatusCode.Unauthorized, (await host.CallAsync(forged)).StatusCode);
	}

	[Fact]
	public async Task Cognito_ValidatesTokens_UnderNamedScheme()
	{
		var provider = new CognitoProviderUnderTest { Scheme = Named };
		var client = CognitoProviderUnderTest.Client(Allowed);
		var issuer = provider.IssuerFor(client);
		var authority = new FakeOidcAuthority(issuer);
		authority.AddKey();
		await using var host = await JwtTestHost.StartAsync(provider, authority, [client], GrantType.AuthorizationCodeWithPKCE);
		var spec = new TokenSpec { Issuer = issuer, ClientId = Allowed, TokenUse = "id", Subject = "user-1" };
		await AssertRegisteredUnderNamedSchemeAsync(host, authority.Mint(spec), authority.Mint(spec, authority.ForgedKey()));
	}

	[Fact]
	public async Task Supabase_ValidatesTokens_UnderNamedScheme()
	{
		var provider = new SupabaseProviderUnderTest { Scheme = Named };
		var authority = new FakeOidcAuthority(SupabaseProviderUnderTest.Issuer);
		authority.AddKey();
		await using var host = await JwtTestHost.StartAsync(provider, authority, [SupabaseProviderUnderTest.Client(Allowed)], GrantType.AuthorizationCodeWithPKCE);
		Dictionary<string, object?> Claims() => new()
		{
			["aud"] = "authenticated",
			["sub"] = Guid.NewGuid().ToString(),
			["role"] = "authenticated",
		};
		await AssertRegisteredUnderNamedSchemeAsync(host,
			authority.MintRaw(SupabaseProviderUnderTest.Issuer, Claims()),
			authority.MintRaw(SupabaseProviderUnderTest.Issuer, Claims(), authority.ForgedKey()));
	}

	[Fact]
	public async Task Auth0_ValidatesTokens_UnderNamedScheme()
	{
		var provider = new Auth0ProviderUnderTest { Scheme = Named };
		var authority = new FakeOidcAuthority($"https://{Auth0ProviderUnderTest.Domain}");
		authority.AddKey();
		var issuer = provider.IssuerFor(Auth0ProviderUnderTest.Client(Allowed));
		await using var host = await JwtTestHost.StartAsync(provider, authority, [Auth0ProviderUnderTest.Client(Allowed)], GrantType.AuthorizationCodeWithPKCE);
		Dictionary<string, object?> Claims() => new()
		{
			["sub"] = "auth0|abc123",
			["aud"] = Auth0ProviderUnderTest.Audience,
			["azp"] = Allowed,
			["scope"] = "openid " + Auth0ProviderUnderTest.RequiredScope,
			["gty"] = "authorization_code",
		};
		await AssertRegisteredUnderNamedSchemeAsync(host,
			authority.MintRaw(issuer, Claims()),
			authority.MintRaw(issuer, Claims(), authority.ForgedKey()));
	}

	[Fact]
	public async Task Google_ValidatesTokens_UnderNamedScheme()
	{
		var provider = new GoogleProviderUnderTest { Scheme = Named };
		var authority = new FakeOidcAuthority(GoogleProviderUnderTest.Issuer);
		authority.AddKey();
		await using var host = await JwtTestHost.StartAsync(provider, authority, [GoogleProviderUnderTest.Client(Allowed)], GrantType.AuthorizationCodeWithPKCE);
		await AssertRegisteredUnderNamedSchemeAsync(host,
			GoogleTokens.Mint(authority, Allowed),
			GoogleTokens.Mint(authority, Allowed, key: authority.ForgedKey()));
	}

	[Fact]
	public async Task Entra_ValidatesTokens_UnderNamedScheme()
	{
		var provider = new EntraProviderUnderTest { Scheme = Named };
		var authority = provider.Authority(EntraProviderUnderTest.TenantA, "2.0");
		await using var host = await JwtTestHost.StartAsync(provider, authority, [EntraProviderUnderTest.Client(Allowed)], GrantType.AuthorizationCodeWithPKCE);
		var issuer = EntraProviderUnderTest.V2Issuer(EntraProviderUnderTest.TenantA);
		Dictionary<string, object?> Claims() => new()
		{
			["ver"] = "2.0",
			["tid"] = EntraProviderUnderTest.TenantA,
			["aud"] = EntraProviderUnderTest.ApiId,
			["azp"] = Allowed,
			["scp"] = "api/read",
			["sub"] = "pairwise-subject-not-a-guid",
			["oid"] = Guid.NewGuid().ToString(),
		};
		await AssertRegisteredUnderNamedSchemeAsync(host,
			authority.MintRaw(issuer, Claims()),
			authority.MintRaw(issuer, Claims(), authority.ForgedKey()));
	}
}
