using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Core.Definitions;

namespace MicroZen.Core;

/// <summary>
/// Contract a MicroZen.Auth.&lt;Provider&gt; package implements to plug into MicroZen.Core.
/// </summary>
/// <remarks>
/// Core owns everything provider-independent (authority gRPC client, polled client state,
/// JWT claim handling, authorization policies, middleware). A provider only decides how
/// the allowed client credentials and requested grant types become JWT bearer validation.
/// </remarks>
public interface IMicroZenAuthProvider
{
	/// <summary>
	/// Short provider name, e.g. "cognito".
	/// </summary>
	string Name { get; }

	/// <summary>
	/// Adds the provider's JWT bearer validation for the requested grant types, under the default "Bearer" scheme.
	/// </summary>
	/// <param name="builder">The authentication builder created by Core.</param>
	/// <param name="services">The app's services; <see cref="State.MicroZenOAuth2State"/> is already registered.</param>
	/// <param name="grantTypes">The grant types the app wants to accept.</param>
	/// <exception cref="NotImplementedException">Thrown when the provider does not support the grant types.</exception>
	void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes);

	/// <summary>
	/// Adds the provider's JWT bearer validation under the given authentication scheme name.
	/// </summary>
	/// <param name="builder">The authentication builder created by Core.</param>
	/// <param name="services">The app's services; <see cref="State.MicroZenOAuth2State"/> is already registered.</param>
	/// <param name="grantTypes">The grant types the app wants to accept.</param>
	/// <param name="scheme">Where the provider registers its JWT handler and names its <c>JwtBearerOptions</c>. "Bearer" for a single provider.</param>
	/// <exception cref="NotImplementedException">Thrown when the provider does not support the grant types.</exception>
	/// <remarks>
	/// The default keeps a provider written against the 3-argument method compiling: it works under "Bearer" and fails loudly under any other
	/// name, so a provider that ignores the scheme can never silently register under the wrong one.
	/// </remarks>
	void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, OAuth2GrantType[] grantTypes, string scheme)
	{
		if (!string.Equals(scheme, JwtBearerDefaults.AuthenticationScheme, StringComparison.Ordinal))
			throw new NotSupportedException($"The MicroZen '{Name}' provider does not support registering under the scheme '{scheme}'.");
		AddAuthentication(builder, services, grantTypes);
	}
}
