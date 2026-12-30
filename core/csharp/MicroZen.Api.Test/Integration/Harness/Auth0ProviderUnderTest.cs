extern alias MicroZenCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using MicroZen.Auth.Auth0;
using Credentials = MicroZenCore::MicroZen.Grpc.V1.OAuth2Credentials;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;
using CoreProvider = MicroZenCore::MicroZen.Grpc.V1.Provider;

namespace MicroZen.Core.Api.Test.Integration.Harness;

/// <summary>Auth0: issuer is <c>https://{Auth0:Domain}/</c> (trailing slash), as built by <see cref="Auth0AuthProvider"/>.</summary>
public sealed class Auth0ProviderUnderTest : IAuthProviderUnderTest
{
	public const string Domain = "acme.us.auth0.com";
	public const string Audience = "https://api.acme.example";
	public const string RequiredScope = "read:clients";

	/// <summary>
	/// When set, the JWT bearer key resolver also returns this key. Lets a test make an attack reachable
	/// (for example an HS256 token signed with a client secret) so it proves the algorithm rule, not just a key mismatch.
	/// </summary>
	public SecurityKey? ExtraSigningKey { get; init; }

	public string Scheme { get; init; } = JwtBearerDefaults.AuthenticationScheme;

	public string Name => "auth0";

	public IReadOnlyDictionary<string, string?> Configuration => new Dictionary<string, string?>
	{
		["Auth0:Domain"] = Domain,
		["Auth0:Audience"] = Audience,
		["MicroZen:RequiredScopes"] = RequiredScope,
	};

	/// <summary>The <c>iss</c> Auth0 puts in a token: the domain with a trailing slash.</summary>
	public string IssuerFor(Credentials registration) => $"https://{Domain}/";

	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, GrantType[] grantTypes)
	{
		new Auth0AuthProvider().AddAuthentication(builder, services, grantTypes, Scheme);
		if (ExtraSigningKey is not { } extra) return;
		services.PostConfigure<JwtBearerOptions>(Scheme, o =>
		{
			var resolver = o.TokenValidationParameters.IssuerSigningKeyResolver;
			o.TokenValidationParameters.IssuerSigningKeyResolver = (token, jwt, kid, p) => resolver(token, jwt, kid, p).Append(extra);
		});
	}

	public static Credentials Client(string clientId, CoreProvider provider = CoreProvider.Auth0) => new()
	{
		ClientId = clientId,
		ClientSecret = "0123456789abcdef0123456789abcdef",
		Provider = provider,
	};
}
