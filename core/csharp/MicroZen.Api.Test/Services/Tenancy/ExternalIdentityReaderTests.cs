using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using MicroZen.Api.Security.Identity;
using MicroZen.Grpc.V1;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Services.Tenancy;

/// <summary>#175 PR 1: the reader is a pure function of a validated principal and a provider.</summary>
public class ExternalIdentityReaderTests
{
	private const string Issuer = "https://acme.us.auth0.com/";

	private static ExternalIdentityReader Reader(params string[] userIdClaims) =>
		new(new ConfigurationBuilder()
			.AddInMemoryCollection(userIdClaims.Select((c, i) => new KeyValuePair<string, string?>($"MicroZen:UserIdClaims:{i}", c)))
			.Build());

	private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
		new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

	[Theory]
	[InlineData(Provider.Auth0)]
	[InlineData(Provider.Google)]
	[InlineData(Provider.Aws)]
	public void Read_ReturnsProviderIssuerAndRawSubject(Provider provider)
	{
		var identity = Reader().Read(Principal(("sub", "auth0|abc"), ("iss", Issuer)), provider);

		Equal(new ExternalIdentity(provider, Issuer, "auth0|abc"), identity);
	}

	[Fact]
	public void Read_FallsBackToNameIdentifier_AndPrefersRawSub()
	{
		Equal("x", Reader().Read(Principal((ClaimTypes.NameIdentifier, "x"), ("iss", Issuer)), Provider.Auth0)?.Subject);
		Equal("raw", Reader().Read(Principal(("sub", "raw"), (ClaimTypes.NameIdentifier, "mapped"), ("iss", Issuer)), Provider.Auth0)?.Subject);
	}

	[Fact]
	public void Read_Google_StoresOneIssuerSpelling()
	{
		Equal("https://accounts.google.com", Reader().Read(Principal(("sub", "1"), ("iss", "accounts.google.com")), Provider.Google)?.Issuer);
		Equal("https://accounts.google.com", Reader().Read(Principal(("sub", "1"), ("iss", "https://accounts.google.com")), Provider.Google)?.Issuer);
		Equal("accounts.google.com", Reader().Read(Principal(("sub", "1"), ("iss", "accounts.google.com")), Provider.Auth0)?.Issuer);
	}

	[Theory]
	[InlineData(null, "sub")]
	[InlineData("", "sub")]
	[InlineData(" ", "sub")]
	[InlineData("sub", null)]
	[InlineData("sub", "")]
	[InlineData("sub", " ")]
	public void Read_MissingOrBlankSubjectOrIssuer_IsNull(string? sub, string? iss)
	{
		var claims = new List<(string, string)>();
		if (sub is not null) claims.Add(("sub", sub));
		if (iss is not null) claims.Add(("iss", iss));

		Null(Reader().Read(Principal(claims.ToArray()), Provider.Auth0));
	}

	[Fact]
	public void Read_MachineTokens_AreNull()
	{
		Null(Reader().Read(Principal(("sub", "abc@clients"), ("iss", Issuer)), Provider.Auth0));
		Null(Reader().Read(Principal(("sub", "abc"), ("gty", "client-credentials"), ("iss", Issuer)), Provider.Auth0));
		NotNull(Reader().Read(Principal(("sub", "abc"), ("gty", "password"), ("iss", Issuer)), Provider.Auth0));
	}

	[Fact]
	public void Read_OverlongSubjectOrIssuer_IsNullNeverTruncated()
	{
		var max = CallerIdentityResolver.MaxIdentityLength;

		NotNull(Reader().Read(Principal(("sub", new string('s', max)), ("iss", Issuer)), Provider.Auth0));
		Null(Reader().Read(Principal(("sub", new string('s', max + 1)), ("iss", Issuer)), Provider.Auth0));
		Null(Reader().Read(Principal(("sub", "s"), ("iss", new string('i', max + 1))), Provider.Auth0));
	}

	[Fact]
	public void GetUserId_FirstPresentClaimDecides()
	{
		var oid = Guid.NewGuid();
		var sub = Guid.NewGuid();
		var principal = Principal(("sub", sub.ToString()), ("oid", oid.ToString()));

		Equal(sub, Reader().GetUserId(principal));
		Equal(oid, Reader("oid", "sub").GetUserId(principal));
		Null(Reader("sub", "oid").GetUserId(Principal(("sub", "not-a-guid"), ("oid", oid.ToString()))));
		Null(Reader().GetUserId(Principal(("sub", Guid.Empty.ToString()))));
		Null(Reader().GetUserId(null));
	}
}
