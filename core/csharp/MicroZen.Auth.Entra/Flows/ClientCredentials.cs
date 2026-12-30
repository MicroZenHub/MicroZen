using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Core.State;

namespace MicroZen.Auth.Entra.Flows;

/// <summary>
/// Handles all code related to the OAuth2 ClientCredentials grant type
/// </summary>
/// <remarks>The client secret is never a validation input for Entra, which signs with asymmetric keys.</remarks>
public static class ClientCredentials
{
	/// <summary>
	/// Adds the JWT Bearer token authentication for Entra app-only access tokens (they carry <c>roles</c> and no <c>scp</c>)
	/// </summary>
	/// <param name="builder"><see cref="AuthenticationBuilder"/></param>
	/// <param name="services"><see cref="IServiceCollection" /></param>
	/// <param name="scheme">The authentication scheme to register under. "Bearer" for a single provider.</param>
	public static void AddClientCredentialsJwtBearer(this AuthenticationBuilder builder, IServiceCollection services, string scheme = JwtBearerDefaults.AuthenticationScheme)
	{
		var provider = services.BuildServiceProvider();
		var entra = EntraOptions.From(provider.GetRequiredService<IConfiguration>());
		var oAuth2State = provider.GetRequiredService<MicroZenOAuth2State>();
		builder.AddJwtBearer(scheme, options => LazyBearer.Configure(options, oAuth2State, entra, machineToken: true));
	}
}
