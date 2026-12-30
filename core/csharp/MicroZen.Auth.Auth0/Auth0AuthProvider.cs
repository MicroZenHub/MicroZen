using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Auth.Auth0.Flows;
using MicroZen.Core;
using MicroZen.Core.Definitions;

namespace MicroZen.Auth.Auth0;

/// <summary>
/// The MicroZen auth provider for Auth0. Validates Auth0 JWT access tokens (RS256) for the tenant in
/// <c>Auth0:Domain</c> and the API in <c>Auth0:Audience</c>.
/// </summary>
public class Auth0AuthProvider : IMicroZenAuthProvider
{
	/// <inheritdoc />
	public string Name => "auth0";

	/// <inheritdoc />
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes)
		=> AddAuthentication(builder, services, grantTypes, JwtBearerDefaults.AuthenticationScheme);

	/// <inheritdoc />
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes, string scheme)
	{
		// RefreshToken is exchanged at the Auth0 token endpoint by the client; the access token it returns
		// is a user token validated exactly like an Authorization Code token, so it shares that handler.
		if (grantTypes.Contains(OAuth2GrantType.AuthorizationCode) || grantTypes.Contains(OAuth2GrantType.AuthorizationCodeWithPKCE) || grantTypes.Contains(OAuth2GrantType.RefreshToken))
		{
			builder.AddAuthorizationCodeJwtBearer(services, scheme);
		}
		else if (grantTypes.Contains(OAuth2GrantType.ClientCredentials))
		{
			builder.AddClientCredentialsJwtBearer(services, scheme);
		}
		else if (grantTypes.Contains(OAuth2GrantType.DeviceAuthorization))
		{
			builder.AddDeviceAuthorizationJwtBearer(services, scheme);
		}
		else
		{
			throw new NotImplementedException("The OAuth2 Grant Types '" + string.Join(",", grantTypes.Select(x => x.ToString())) + "' are not supported by the MicroZen Auth0 provider.");
		}
	}
}

/// <summary>
/// Registration entry points for the MicroZen Auth0 provider
/// </summary>
public static class Auth0ServiceCollectionExtensions
{
	/// <summary>
	/// Adds MicroZen core services and Auth0 JWT bearer authentication/authorization
	/// </summary>
	/// <param name="services"><see cref="IServiceCollection"/></param>
	/// <param name="policies">
	///		<see cref="Dictionary{TKey,TValue}"/> - TKey = <see cref="string"/>, TValue = <see cref="AuthorizationPolicy"/>
	/// </param>
	/// <param name="grantTypes"><see cref="OAuth2GrantType" /> params</param>
	public static void AddMicroZenAuth0(this IServiceCollection services, Dictionary<string, AuthorizationPolicy>? policies = null, params OAuth2GrantType[] grantTypes)
		=> services.AddMicroZenAuth(new Auth0AuthProvider(), policies, grantTypes);

	/// <summary>
	/// Use JWT Bearer token authentication and OAuth2 Authorization
	/// </summary>
	/// <remarks>This method must be called <b><em>after</em></b> app.UseCors()</remarks>
	/// <param name="app">The <see cref="IApplicationBuilder"/> to add the middleware to</param>
	public static void UseMicroZenAuth0(this IApplicationBuilder app) => app.UseMicroZenAuth();
}
