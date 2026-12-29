using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using MicroZen.Api.Security.Identity;
using MicroZen.Grpc.V1;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Services.Tenancy;

/// <summary>#154 4.1 to 4.5: when the resolver looks a caller up in the identity links, and what it hands the link service.</summary>
public class CallerIdentityResolverTests
{
	private const string Auth0Issuer = "https://acme.us.auth0.com/";

	private sealed class FakeLinks(Guid? linked = null) : IIdentityLinkService
	{
		public List<ExternalIdentity> Lookups { get; } = [];
		public Task<Guid?> FindUserIdAsync(ExternalIdentity identity, CancellationToken ct = default)
		{
			Lookups.Add(identity);
			return Task.FromResult(linked);
		}
		public Task<Guid> EnsureUserAsync(ExternalIdentity identity, string? email, CancellationToken ct = default) =>
			throw new InvalidOperationException("the resolver never provisions");
	}

	private static CallerIdentityResolver Resolver(string provider, FakeLinks links, params (string Key, string Value)[] extra)
	{
		var settings = new Dictionary<string, string?> { ["MicroZen:Provider"] = provider };
		foreach (var (k, v) in extra) settings[k] = v;
		return new(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), links);
	}

	private static TestServerCallContext CallFor(params (string Type, string Value)[] claims) =>
		TestServerCallContext.CreateFor(new ClaimsPrincipal(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "Test")));

	[Fact]
	public async Task GuidSub_ResolvesWithoutLinkQuery()
	{
		var id = Guid.NewGuid();
		var links = new FakeLinks();
		var result = await Resolver("auth0", links).ResolveAsync(CallFor(("sub", id.ToString()), ("iss", Auth0Issuer)));

		Equal(id, result.UserId);
		Empty(links.Lookups);
	}

	[Fact]
	public async Task EntraOid_ResolvesWithoutLinkQuery()
	{
		var oid = Guid.NewGuid();
		var links = new FakeLinks();
		var result = await Resolver("entra", links, ("MicroZen:UserIdClaims:0", "oid"), ("MicroZen:UserIdClaims:1", "sub"))
			.ResolveAsync(CallFor(("oid", oid.ToString()), ("sub", "opaque-entra-sub")));

		Equal(oid, result.UserId);
		Empty(links.Lookups);
	}

	[Fact]
	public async Task Auth0Sub_LinkExists_ResolvesToLinkedUser()
	{
		var linked = Guid.NewGuid();
		var links = new FakeLinks(linked);
		var result = await Resolver("auth0", links).ResolveAsync(CallFor(("sub", "auth0|abc"), ("iss", Auth0Issuer)));

		Equal(linked, result.UserId);
		Null(result.Unlinked);
		Equal(new ExternalIdentity(Provider.Auth0, Auth0Issuer, "auth0|abc"), Single(links.Lookups));
	}

	[Fact]
	public async Task Auth0Sub_NoLink_IsUnlinked()
	{
		var result = await Resolver("auth0", new FakeLinks()).ResolveAsync(CallFor(("sub", "auth0|abc"), ("iss", Auth0Issuer)));

		Null(result.UserId);
		Equal(new ExternalIdentity(Provider.Auth0, Auth0Issuer, "auth0|abc"), result.Unlinked);
	}

	[Theory]
	[InlineData("accounts.google.com")]
	[InlineData("https://accounts.google.com")]
	public async Task Google_BothIssuerSpellings_NormalizeToOne(string issuer)
	{
		var links = new FakeLinks();
		await Resolver("google", links).ResolveAsync(CallFor(("sub", "110248495921238986420"), ("iss", issuer)));

		Equal(new ExternalIdentity(Provider.Google, "https://accounts.google.com", "110248495921238986420"), Single(links.Lookups));
	}

	[Fact]
	public async Task SubMappedToNameIdentifier_IsStillTheLinkSubject()
	{
		var links = new FakeLinks();
		await Resolver("auth0", links).ResolveAsync(CallFor((ClaimTypes.NameIdentifier, "auth0|abc"), ("iss", Auth0Issuer)));

		Equal(new ExternalIdentity(Provider.Auth0, Auth0Issuer, "auth0|abc"), Single(links.Lookups));
	}

	[Fact]
	public async Task Auth0_IssuerIsStoredExactlyAsValidated_NoGoogleNormalization()
	{
		var links = new FakeLinks();
		await Resolver("auth0", links).ResolveAsync(CallFor(("sub", "x"), ("iss", "accounts.google.com")));

		Equal("accounts.google.com", Single(links.Lookups).Issuer);
	}

	[Theory]
	[InlineData("cognito")]
	[InlineData("supabase")]
	[InlineData("entra")]
	[InlineData("")]
	public async Task OtherHosts_NonGuidSub_Unmappable_NoLinkQuery(string provider)
	{
		var links = new FakeLinks(Guid.NewGuid());
		var result = await Resolver(provider, links).ResolveAsync(CallFor(("sub", "not-a-guid"), ("iss", Auth0Issuer)));

		Null(result.UserId);
		Null(result.Unlinked);
		Empty(links.Lookups);
	}

	[Fact]
	public async Task MachineToken_ClientsSuffix_NeverLinks()
	{
		var links = new FakeLinks(Guid.NewGuid());
		var result = await Resolver("auth0", links).ResolveAsync(CallFor(("sub", "abc@clients"), ("iss", Auth0Issuer)));

		Null(result.UserId);
		Null(result.Unlinked);
		Empty(links.Lookups);
	}

	[Fact]
	public async Task MachineToken_ClientCredentialsGrantType_NeverLinks()
	{
		var links = new FakeLinks(Guid.NewGuid());
		var result = await Resolver("auth0", links).ResolveAsync(CallFor(("sub", "auth0|abc"), ("iss", Auth0Issuer), ("gty", "client-credentials")));

		Null(result.UserId);
		Null(result.Unlinked);
		Empty(links.Lookups);
	}

	[Theory]
	[InlineData(false, true)]
	[InlineData(true, false)]
	public async Task MissingSubOrIssuer_Unmappable(bool withSub, bool withIssuer)
	{
		var claims = new List<(string, string)>();
		if (withSub) claims.Add(("sub", "auth0|abc"));
		if (withIssuer) claims.Add(("iss", Auth0Issuer));
		var links = new FakeLinks(Guid.NewGuid());
		var result = await Resolver("auth0", links).ResolveAsync(CallFor([.. claims]));

		Null(result.UserId);
		Null(result.Unlinked);
		Empty(links.Lookups);
	}

	[Theory]
	[InlineData(513, 10)]
	[InlineData(10, 513)]
	public async Task OverLongSubOrIssuer_Unmappable_NeverTruncated(int subjectLength, int issuerLength)
	{
		var links = new FakeLinks(Guid.NewGuid());
		var result = await Resolver("auth0", links).ResolveAsync(CallFor(("sub", new string('s', subjectLength)), ("iss", new string('i', issuerLength))));

		Null(result.UserId);
		Null(result.Unlinked);
		Empty(links.Lookups);
	}

	[Fact]
	public async Task ExactlyMaxLength_IsMappable()
	{
		var links = new FakeLinks();
		await Resolver("auth0", links).ResolveAsync(CallFor(("sub", new string('s', 512)), ("iss", new string('i', 512))));

		Single(links.Lookups);
	}

	[Fact]
	public async Task Memoizes_OneLookupPerScope()
	{
		var links = new FakeLinks(Guid.NewGuid());
		var resolver = Resolver("auth0", links);
		var call = CallFor(("sub", "auth0|abc"), ("iss", Auth0Issuer));

		await resolver.ResolveAsync(call);
		await resolver.RequireUserIdAsync(call);

		Single(links.Lookups);
	}

	[Fact]
	public async Task EmailClaim_IsNeverPartOfTheLookup()
	{
		var links = new FakeLinks();
		await Resolver("google", links).ResolveAsync(CallFor(("sub", "1"), ("iss", "https://accounts.google.com"), ("email", "victim@example.com"), ("hd", "example.com")));

		Equal(new ExternalIdentity(Provider.Google, "https://accounts.google.com", "1"), Single(links.Lookups));
	}

	[Fact]
	public async Task RequireUserIdAsync_Unlinked_PermissionDenied()
	{
		var ex = await ThrowsAsync<global::Grpc.Core.RpcException>(() =>
			Resolver("auth0", new FakeLinks()).RequireUserIdAsync(CallFor(("sub", "auth0|abc"), ("iss", Auth0Issuer))));

		Equal(global::Grpc.Core.StatusCode.PermissionDenied, ex.StatusCode);
		Equal("Caller identity is not recognized.", ex.Status.Detail);
	}
}
