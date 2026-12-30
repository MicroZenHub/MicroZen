using MicroZen.Api.Security.Identity;
using MicroZen.Grpc.V1;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Services.Tenancy;

/// <summary>#175 3.2: host provider names map to the Provider enum.</summary>
public class ProviderNamesTests
{
	[Theory]
	[InlineData("cognito", Provider.Aws)]
	[InlineData("entra", Provider.Azure)]
	[InlineData("supabase", Provider.Supabase)]
	[InlineData("auth0", Provider.Auth0)]
	[InlineData("google", Provider.Google)]
	[InlineData("Cognito", Provider.Aws)]
	[InlineData("ENTRA", Provider.Azure)]
	[InlineData("Supabase", Provider.Supabase)]
	[InlineData("Auth0", Provider.Auth0)]
	[InlineData("GOOGLE", Provider.Google)]
	public void KnownNames_MapCaseInsensitively(string name, Provider expected) =>
		Equal(expected, ProviderNames.ToProvider(name));

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData(" ")]
	[InlineData("okta")]
	[InlineData("aws")]
	[InlineData("azure")]
	public void UnknownOrMissingNames_AreNull(string? name) => Null(ProviderNames.ToProvider(name));
}
