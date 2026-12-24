extern alias MicroZenCore;
using System.Net;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using CoreProvider = MicroZenCore::MicroZen.Grpc.V1.Provider;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// The registry holds clients of every provider, but the Cognito package only builds user pools from the AWS ones.
/// </summary>
public class CognitoProviderFilterTests
{
	private const string ClientId = "client-allowed";

	private static async Task<(HttpStatusCode Status, int JwksRequests)> CallAsync(CoreProvider provider)
	{
		var cognito = new CognitoProviderUnderTest();
		var registration = CognitoProviderUnderTest.Client(ClientId);
		registration.Provider = provider;
		var issuer = cognito.IssuerFor(registration);
		var authority = new FakeOidcAuthority(issuer);
		authority.AddKey();
		await using var host = await JwtTestHost.StartAsync(cognito, authority, [registration], GrantType.ClientCredentials);
		var token = authority.Mint(new TokenSpec { Issuer = issuer, ClientId = ClientId, Subject = ClientId });
		var response = await host.CallAsync(token);
		return (response.StatusCode, authority.JwksRequests);
	}

	[Fact]
	public async Task AwsCredential_CreatesAPool_AndItsTokenIsAccepted()
	{
		var (status, _) = await CallAsync(CoreProvider.Aws);
		Equal(HttpStatusCode.OK, status);
	}

	[Theory]
	[InlineData(CoreProvider.Azure)]
	[InlineData(CoreProvider.Google)]
	[InlineData(CoreProvider.Supabase)]
	[InlineData(CoreProvider.Auth0)]
	public async Task NonAwsCredential_DoesNotCreateAPool_SoItsTokenIsDenied(CoreProvider provider)
	{
		// GIVEN a client of another provider that happens to carry a pool id and region.
		var (status, jwksRequests) = await CallAsync(provider);

		// THEN Cognito has no pool for it: the issuer is rejected before any key is fetched.
		Equal(HttpStatusCode.Unauthorized, status);
		Equal(0, jwksRequests);
	}
}
