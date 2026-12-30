using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Auth.Google.Flows;
using MicroZen.Core;
using MicroZen.Core.Definitions;

namespace MicroZen.Auth.Google;

/// <summary>
/// The MicroZen auth provider for Google. It validates Google ID tokens (JWTs); Google access tokens are opaque and are not supported.
/// </summary>
public class GoogleAuthProvider : IMicroZenAuthProvider
{
	/// <inheritdoc />
	public string Name => "google";

	/// <summary>
	/// Configures Google ID token bearer auth according to the rules outlined at:
	/// https://developers.google.com/identity/openid-connect/openid-connect#validatinganidtoken
	/// </summary>
	/// <inheritdoc />
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes)
		=> AddAuthentication(builder, services, grantTypes, JwtBearerDefaults.AuthenticationScheme);

	/// <inheritdoc />
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes, string scheme)
	{
		// Every user flow ends with the client holding a Google ID token (request the "openid" scope), so they share one handler.
		// Google OAuth clients have no client_credentials grant, so that grant alone is not supported.
		if (grantTypes.Contains(OAuth2GrantType.AuthorizationCode)
			|| grantTypes.Contains(OAuth2GrantType.AuthorizationCodeWithPKCE)
			|| grantTypes.Contains(OAuth2GrantType.RefreshToken)
			|| grantTypes.Contains(OAuth2GrantType.DeviceAuthorization))
		{
			builder.AddAuthorizationCodeJwtBearer(services, scheme);
		}
		else
		{
			throw new NotImplementedException("The OAuth2 Grant Types '" + string.Join(",", grantTypes.Select(x => x.ToString())) + "' are not supported by the MicroZen Google provider. Google has no client_credentials grant; see the package README.");
		}
	}
}

/// <summary>
/// Registration entry points for the MicroZen Google provider
/// </summary>
public static class GoogleServiceCollectionExtensions
{
	/// <summary>
	/// Adds MicroZen core services and Google ID token JWT bearer authentication/authorization
	/// </summary>
	/// <param name="services"><see cref="IServiceCollection"/></param>
	/// <param name="policies">
	///		<see cref="Dictionary{TKey,TValue}"/> - TKey = <see cref="string"/>, TValue = <see cref="AuthorizationPolicy"/>
	/// </param>
	/// <param name="grantTypes"><see cref="OAuth2GrantType" /> params</param>
	public static void AddMicroZenGoogle(this IServiceCollection services, Dictionary<string, AuthorizationPolicy>? policies = null, params OAuth2GrantType[] grantTypes)
		=> services.AddMicroZenAuth(new GoogleAuthProvider(), policies, grantTypes);

	/// <summary>
	/// Use JWT Bearer token authentication and OAuth2 Authorization
	/// </summary>
	/// <remarks>This method must be called <b><em>after</em></b> app.UseCors()</remarks>
	/// <param name="app">The <see cref="IApplicationBuilder"/> to add the middleware to</param>
	public static void UseMicroZenGoogle(this IApplicationBuilder app) => app.UseMicroZenAuth();
}
