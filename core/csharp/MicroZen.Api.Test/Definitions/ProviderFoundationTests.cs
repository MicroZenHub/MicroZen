extern alias MicroZenCore;
using MicroZen.Api.Entities.AuthCredentials;
using MicroZen.Grpc.V1;
using static Xunit.Assert;
using CoreProvider = MicroZenCore::MicroZen.Grpc.V1.Provider;

namespace MicroZen.Core.Api.Test.Definitions;

/// <summary>
/// The shared base the provider packages (Supabase #70, Entra #71, Auth0 #72, Google #73) build on:
/// the registry hands out the provider of each client, and the Provider enum numbers never move.
/// </summary>
public class ProviderFoundationTests
{
	[Theory]
	[InlineData(Provider.Aws)]
	[InlineData(Provider.Azure)]
	[InlineData(Provider.Google)]
	[InlineData(Provider.Supabase)]
	[InlineData(Provider.Auth0)]
	public void ToMessage_CarriesTheProvider(Provider provider)
	{
		// GIVEN a stored client credential for a provider.
		var entity = new OAuth2ClientCredentials { Id = 7, OAuth2ClientId = "client-1", OAuth2ClientSecret = "secret", Provider = provider };

		// WHEN it is converted to the gRPC message packages read.
		var message = entity.ToMessage();

		// THEN the message names the provider (it used to be always the default, AWS).
		Equal(provider, message.Provider);
		Equal("client-1", message.ClientId);
	}

	[Fact]
	public void ProviderEnum_NumbersAreStable()
	{
		// Stored as an int column and sent over gRPC: a number never changes, a name is used by JSON transcoding.
		Equal(0, (int)Provider.Aws);
		Equal(1, (int)Provider.Azure);
		Equal(2, (int)Provider.Google);
		Equal(3, (int)Provider.Supabase);
		Equal(4, (int)Provider.Auth0);
		Equal(["Aws", "Azure", "Google", "Supabase", "Auth0"], Enum.GetNames<Provider>());
	}

	[Fact]
	public void ProviderEnum_InCoreMatchesApi()
	{
		// MicroZen.Core compiles the same client.proto (linked file), and packages see that copy.
		foreach (var name in Enum.GetNames<Provider>())
			Equal((int)Enum.Parse<Provider>(name), (int)Enum.Parse<CoreProvider>(name));
		Equal(Enum.GetNames<Provider>().Length, Enum.GetNames<CoreProvider>().Length);
	}
}
