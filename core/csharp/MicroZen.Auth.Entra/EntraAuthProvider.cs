using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Auth.Entra.Flows;
using MicroZen.Core;
using MicroZen.Core.Definitions;

namespace MicroZen.Auth.Entra;

/// <summary>
/// The MicroZen auth provider for Microsoft Entra ID (formerly Azure AD)
/// </summary>
public class EntraAuthProvider : IMicroZenAuthProvider
{
	/// <inheritdoc />
	public string Name => "entra";

	/// <summary>
	/// Configures Entra access token validation according to the rules outlined at:
	/// https://learn.microsoft.com/entra/identity-platform/access-tokens
	/// </summary>
	/// <remarks>
	/// User grants (authorization code, PKCE, device, refresh) and client credentials cannot be mixed in one host.
	/// An app-only token has a GUID <c>oid</c>, so a host that accepted both kinds could let a service principal pass for a user.
	/// </remarks>
	/// <exception cref="NotImplementedException">No grant type, or user grants mixed with client credentials</exception>
	/// <exception cref="ArgumentException">The <c>MicroZen:Entra</c> configuration is missing or invalid</exception>
	/// <inheritdoc />
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes)
		=> AddAuthentication(builder, services, grantTypes, JwtBearerDefaults.AuthenticationScheme);

	/// <inheritdoc />
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes, string scheme)
	{
		// RefreshToken is exchanged at the Entra token endpoint by the client; the access token it returns is an
		// ordinary user token, so it shares the user handler. Same for DeviceAuthorization.
		var user = grantTypes.Contains(OAuth2GrantType.AuthorizationCode)
			|| grantTypes.Contains(OAuth2GrantType.AuthorizationCodeWithPKCE)
			|| grantTypes.Contains(OAuth2GrantType.DeviceAuthorization)
			|| grantTypes.Contains(OAuth2GrantType.RefreshToken);
		var machine = grantTypes.Contains(OAuth2GrantType.ClientCredentials);

		if (user && !machine)
		{
			builder.AddAuthorizationCodeJwtBearer(services, scheme);
		}
		else if (machine && !user)
		{
			builder.AddClientCredentialsJwtBearer(services, scheme);
		}
		else
		{
			throw new NotImplementedException("The OAuth2 Grant Types '" + string.Join(",", grantTypes.Select(x => x.ToString())) + "' are not supported by the MicroZen Entra provider.");
		}
	}
}

/// <summary>
/// Registration entry points for the MicroZen Microsoft Entra provider
/// </summary>
public static class EntraServiceCollectionExtensions
{
	/// <summary>
	/// Adds MicroZen core services and Microsoft Entra JWT bearer authentication/authorization
	/// </summary>
	/// <param name="services"><see cref="IServiceCollection"/></param>
	/// <param name="policies">
	///		<see cref="Dictionary{TKey,TValue}"/> - TKey = <see cref="string"/>, TValue = <see cref="AuthorizationPolicy"/>
	/// </param>
	/// <param name="grantTypes"><see cref="OAuth2GrantType" /> params</param>
	public static void AddMicroZenEntra(this IServiceCollection services, Dictionary<string, AuthorizationPolicy>? policies = null, params OAuth2GrantType[] grantTypes)
		=> services.AddMicroZenAuth(new EntraAuthProvider(), policies, grantTypes);

	/// <summary>
	/// Use JWT Bearer token authentication and OAuth2 Authorization
	/// </summary>
	/// <remarks>This method must be called <b><em>after</em></b> app.UseCors()</remarks>
	/// <param name="app">The <see cref="IApplicationBuilder"/> to add the middleware to</param>
	public static void UseMicroZenEntra(this IApplicationBuilder app) => app.UseMicroZenAuth();
}
