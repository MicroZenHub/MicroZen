extern alias MicroZenCore;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// #73 and #79: a validated Google ID token reaches the caller-identity resolver, which finds no user.
/// A Google <c>sub</c> is a decimal string up to 255 characters, never a Guid. Until the identity link table (#154) exists,
/// every tenant-scoped RPC on an API that accepted Google tokens answers 403. This pins that decided behavior.
/// </summary>
public class GoogleCallerIdentityTests
{
	private const string Allowed = "1234567890-allowed.apps.googleusercontent.com";

	[Theory]
	[InlineData(GoogleTokens.NumericSubject)]
	[InlineData("10769150350006150715113082367")] // the 29-digit example from Google's documentation
	public async Task GoogleSubject_IsNotAGuid_ResolverReturnsNull(string subject)
	{
		var provider = new GoogleProviderUnderTest();
		var authority = new FakeOidcAuthority(GoogleProviderUnderTest.Issuer);
		authority.AddKey();
		await using var host = await JwtTestHost.StartAsync(provider, authority, [GoogleProviderUnderTest.Client(Allowed)], GrantType.AuthorizationCodeWithPKCE);

		var token = authority.MintRaw(GoogleProviderUnderTest.Issuer, GoogleTokens.Claims(Allowed, subject));

		Equal("null", await host.WhoAmIAsync(token));
	}
}
