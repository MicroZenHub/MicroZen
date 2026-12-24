using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace MicroZen.Auth.Auth0.Flows;

/// <summary>
/// Handles all code related to the OAuth2 AuthorizationCode, AuthorizationCodeWithPKCE and RefreshToken grant types
/// </summary>
public static class AuthorizationCode
{
	/// <summary>
	/// Adds the JWT Bearer token authentication for user access tokens (Authorization Code, PKCE and Refresh Token)
	/// </summary>
	/// <param name="builder"><see cref="AuthenticationBuilder"/></param>
	/// <param name="services"><see cref="IServiceCollection" /></param>
	public static void AddAuthorizationCodeJwtBearer(this AuthenticationBuilder builder, IServiceCollection services)
		=> Auth0Bearer.Add(builder, services, machineToken: false);
}
