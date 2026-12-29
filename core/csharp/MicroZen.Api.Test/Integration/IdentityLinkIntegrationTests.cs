extern alias MicroZenCore;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Api.Context;
using MicroZen.Api.Entities;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// #154 end to end for the packages: a really validated Auth0 or Google token (fake JWKS) goes through the real resolver and
/// link service. Unlinked until provisioned, then the same user for the same identity and a different user for any other.
/// </summary>
public class IdentityLinkIntegrationTests
{
	private const string Auth0Client = "client-allowed";
	private const string GoogleClient = "1234567890-allowed.apps.googleusercontent.com";
	private const string UserIdClaim = "https://microzen.io/user_id";
	private static readonly string Auth0Issuer = $"https://{Auth0ProviderUnderTest.Domain}/";

	private static async Task<(JwtTestHost Host, FakeOidcAuthority Authority)> Auth0Async(IReadOnlyDictionary<string, string?>? extra = null)
	{
		var authority = new FakeOidcAuthority($"https://{Auth0ProviderUnderTest.Domain}");
		authority.AddKey();
		var config = new Dictionary<string, string?> { ["MicroZen:Provider"] = "auth0" };
		foreach (var (k, v) in extra ?? new Dictionary<string, string?>()) config[k] = v;
		var host = await JwtTestHost.StartAsync(new Auth0ProviderUnderTest(), authority, [Auth0ProviderUnderTest.Client(Auth0Client)], config, GrantType.AuthorizationCodeWithPKCE);
		return (host, authority);
	}

	private static string Auth0Token(FakeOidcAuthority authority, string sub, Dictionary<string, object?>? extra = null)
	{
		var claims = new Dictionary<string, object?>
		{
			["sub"] = sub,
			["aud"] = Auth0ProviderUnderTest.Audience,
			["azp"] = Auth0Client,
			["scope"] = Auth0ProviderUnderTest.RequiredScope,
			["jti"] = Guid.NewGuid().ToString(),
		};
		foreach (var (k, v) in extra ?? []) claims[k] = v;
		return authority.MintRaw(Auth0Issuer, claims);
	}

	private static async Task<(JwtTestHost Host, FakeOidcAuthority Authority)> GoogleAsync()
	{
		var authority = new FakeOidcAuthority(GoogleProviderUnderTest.Issuer);
		authority.AddKey();
		var host = await JwtTestHost.StartAsync(new GoogleProviderUnderTest(), authority, [GoogleProviderUnderTest.Client(GoogleClient)],
			new Dictionary<string, string?> { ["MicroZen:Provider"] = "google" }, GrantType.AuthorizationCodeWithPKCE);
		return (host, authority);
	}

	private static string GoogleToken(FakeOidcAuthority authority, string sub, string issuer = GoogleProviderUnderTest.Issuer, string? email = null) =>
		authority.MintRaw(issuer, GoogleTokens.Claims(GoogleClient, sub).Concat(email is null ? [] : [new("email", email)])
			.GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.Last().Value));

	[Fact]
	public async Task Auth0_Unlinked_ThenProvisioned_ThenSameUserOnEveryLaterToken()
	{
		var (host, authority) = await Auth0Async();
		await using var _ = host;

		Equal("unlinked", await host.WhoAmILinkedAsync(Auth0Token(authority, "auth0|abc123")));
		Equal((0, 0), await host.CountsAsync()); // looking up creates nothing

		var provisioned = await host.ProvisionAsync(Auth0Token(authority, "auth0|abc123"));
		NotEqual(Guid.Empty, Guid.Parse(provisioned));
		Equal(provisioned, await host.WhoAmILinkedAsync(Auth0Token(authority, "auth0|abc123"))); // new jti, same user
		Equal(provisioned, await host.ProvisionAsync(Auth0Token(authority, "auth0|abc123")));
		Equal((1, 1), await host.CountsAsync());
	}

	[Fact]
	public async Task Auth0_DifferentSubject_IsADifferentUser_AndSubjectCaseMatters()
	{
		var (host, authority) = await Auth0Async();
		await using var _ = host;

		var a = await host.ProvisionAsync(Auth0Token(authority, "auth0|abc123"));
		var b = await host.ProvisionAsync(Auth0Token(authority, "auth0|other"));
		var c = await host.ProvisionAsync(Auth0Token(authority, "auth0|ABC123"));

		Equal(3, new[] { a, b, c }.Distinct().Count());
		Equal((3, 3), await host.CountsAsync());
	}

	[Fact]
	public async Task Google_Unlinked_ThenProvisioned_BothIssuerSpellingsAreOneUser()
	{
		var (host, authority) = await GoogleAsync();
		await using var _ = host;

		Equal("unlinked", await host.WhoAmILinkedAsync(GoogleToken(authority, GoogleTokens.NumericSubject)));
		var user = await host.ProvisionAsync(GoogleToken(authority, GoogleTokens.NumericSubject));
		NotEqual(Guid.Empty, Guid.Parse(user));

		Equal(user, await host.WhoAmILinkedAsync(GoogleToken(authority, GoogleTokens.NumericSubject, "accounts.google.com")));
		Equal(user, await host.WhoAmILinkedAsync(GoogleToken(authority, GoogleTokens.NumericSubject, "https://accounts.google.com")));
		Equal((1, 1), await host.CountsAsync());
	}

	[Fact]
	public async Task Google_EmailOfExistingMember_NeverLinks()
	{
		var (host, authority) = await GoogleAsync();
		await using var _ = host;
		var existing = Guid.NewGuid();
		await using (var scope = host.Services.CreateAsyncScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<MicroZenContext>();
			db.OrganizationUsers.Add(new OrganizationUser { UserId = existing, Email = "member@example.com", Organizations = [new Organization { Name = "Theirs" }] });
			await db.SaveChangesAsync();
		}

		var token = GoogleToken(authority, "999999999999999999999", email: "member@example.com");
		Equal("unlinked", await host.WhoAmILinkedAsync(token));
		var user = await host.ProvisionAsync(token);

		NotEqual(existing.ToString(), user);
		Equal((2, 1), await host.CountsAsync());
	}

	[Fact]
	public async Task Auth0_GuidWorkaround_Unchanged_NoLinkWritten()
	{
		var guid = Guid.NewGuid();
		var (host, authority) = await Auth0Async(new Dictionary<string, string?> { ["MicroZen:UserIdClaims:0"] = UserIdClaim });
		await using var _ = host;

		var token = Auth0Token(authority, "auth0|abc123", new() { [UserIdClaim] = guid.ToString() });

		Equal(guid.ToString(), await host.WhoAmILinkedAsync(token));
		Equal(guid.ToString(), await host.ProvisionAsync(token));
		Equal((0, 0), await host.CountsAsync());
	}

	[Fact]
	public async Task PureGuidParser_StillReturnsNullForNonGuidSubjects()
	{
		var (host, authority) = await Auth0Async();
		await using var _ = host;
		Equal("null", await host.WhoAmIAsync(Auth0Token(authority, "auth0|abc123")));

		var (google, gAuthority) = await GoogleAsync();
		await using var __ = google;
		Equal("null", await google.WhoAmIAsync(GoogleToken(gAuthority, GoogleTokens.NumericSubject)));
	}

	[Fact]
	public async Task Auth0_MachineToken_NeverReachesLinking()
	{
		var authority = new FakeOidcAuthority($"https://{Auth0ProviderUnderTest.Domain}");
		authority.AddKey();
		await using var host = await JwtTestHost.StartAsync(new Auth0ProviderUnderTest(), authority, [Auth0ProviderUnderTest.Client(Auth0Client)],
			new Dictionary<string, string?> { ["MicroZen:Provider"] = "auth0" }, GrantType.AuthorizationCodeWithPKCE);

		// Rejected by the package on a user host (401) before the resolver runs; the resolver's own check is unit-tested.
		var token = Auth0Token(authority, Auth0Client + "@clients", new() { ["gty"] = "client-credentials" });
		Equal(System.Net.HttpStatusCode.Unauthorized, (await host.CallAsync(token)).StatusCode);
		Equal((0, 0), await host.CountsAsync());
	}
}
