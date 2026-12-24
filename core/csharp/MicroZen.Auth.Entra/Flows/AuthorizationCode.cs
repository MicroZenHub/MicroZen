using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Core.State;

namespace MicroZen.Auth.Entra.Flows;

/// <summary>
/// Handles all code related to user access tokens: the AuthorizationCode, AuthorizationCodeWithPKCE,
/// DeviceAuthorization and RefreshToken grant types
/// </summary>
public static class AuthorizationCode
{
	/// <summary>
	/// Adds the JWT Bearer token authentication for Entra user access tokens (they carry <c>scp</c>)
	/// </summary>
	/// <param name="builder"><see cref="AuthenticationBuilder"/></param>
	/// <param name="services"><see cref="IServiceCollection" /></param>
	public static void AddAuthorizationCodeJwtBearer(this AuthenticationBuilder builder, IServiceCollection services)
	{
		var provider = services.BuildServiceProvider();
		var entra = EntraOptions.From(provider.GetRequiredService<IConfiguration>());
		var oAuth2State = provider.GetRequiredService<MicroZenOAuth2State>();
		builder.AddJwtBearer(options => LazyBearer.Configure(options, oAuth2State, entra, machineToken: false));
	}
}
