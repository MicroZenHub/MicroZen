using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Auth.Supabase.Flows;
using MicroZen.Core;
using MicroZen.Core.Definitions;

namespace MicroZen.Auth.Supabase;

/// <summary>
/// The MicroZen auth provider for Supabase Auth
/// </summary>
public class SupabaseAuthProvider : IMicroZenAuthProvider
{
	/// <inheritdoc />
	public string Name => "supabase";

	/// <summary>
	/// Configures Supabase access token validation: trusted issuers from <c>MicroZen:Supabase</c>,
	/// signature from the project JWKS (RS256 and ES256 only), audience <c>authenticated</c>.
	/// </summary>
	/// <remarks>
	/// Supabase issues exactly two OAuth grants: authorization code with PKCE and refresh token. Both yield the same
	/// kind of access token, so they share one handler. Client credentials, device authorization and plain
	/// authorization code (without PKCE) do not exist in Supabase Auth.
	/// </remarks>
	/// <inheritdoc />
	/// <exception cref="InvalidOperationException">Thrown when the <c>MicroZen:Supabase</c> options are invalid</exception>
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes)
		=> AddAuthentication(builder, services, grantTypes, JwtBearerDefaults.AuthenticationScheme);

	/// <inheritdoc />
	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes, string scheme)
	{
		if (grantTypes.Contains(OAuth2GrantType.AuthorizationCodeWithPKCE) || grantTypes.Contains(OAuth2GrantType.RefreshToken))
		{
			builder.AddSupabaseJwtBearer(services, scheme);
		}
		else
		{
			throw new NotImplementedException("The OAuth2 Grant Types '" + string.Join(",", grantTypes.Select(x => x.ToString())) + "' are not supported by the MicroZen Supabase provider. Supabase supports AuthorizationCodeWithPKCE and RefreshToken.");
		}
	}
}

/// <summary>
/// Registration entry points for the MicroZen Supabase provider
/// </summary>
public static class SupabaseServiceCollectionExtensions
{
	/// <summary>
	/// Adds MicroZen core services and Supabase JWT bearer authentication/authorization
	/// </summary>
	/// <param name="services"><see cref="IServiceCollection"/></param>
	/// <param name="policies">
	///		<see cref="Dictionary{TKey,TValue}"/> - TKey = <see cref="string"/>, TValue = <see cref="AuthorizationPolicy"/>
	/// </param>
	/// <param name="grantTypes"><see cref="OAuth2GrantType" /> params</param>
	public static void AddMicroZenSupabase(this IServiceCollection services, Dictionary<string, AuthorizationPolicy>? policies = null, params OAuth2GrantType[] grantTypes)
		=> services.AddMicroZenAuth(new SupabaseAuthProvider(), policies, grantTypes);

	/// <summary>
	/// Use JWT Bearer token authentication and OAuth2 Authorization
	/// </summary>
	/// <remarks>This method must be called <b><em>after</em></b> app.UseCors()</remarks>
	/// <param name="app">The <see cref="IApplicationBuilder"/> to add the middleware to</param>
	public static void UseMicroZenSupabase(this IApplicationBuilder app) => app.UseMicroZenAuth();
}
