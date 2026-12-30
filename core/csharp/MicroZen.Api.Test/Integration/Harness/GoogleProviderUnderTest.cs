extern alias MicroZenCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Auth.Google;
using Credentials = MicroZenCore::MicroZen.Grpc.V1.OAuth2Credentials;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;
using GrpcProvider = MicroZenCore::MicroZen.Grpc.V1.Provider;

namespace MicroZen.Core.Api.Test.Integration.Harness;

/// <summary>Google: the issuer is fixed, as built into <see cref="GoogleAuthProvider"/>.</summary>
public sealed class GoogleProviderUnderTest : IAuthProviderUnderTest
{
	public const string Issuer = "https://accounts.google.com";

	public string Scheme { get; init; } = JwtBearerDefaults.AuthenticationScheme;

	public string Name => "google";

	public string IssuerFor(Credentials registration) => Issuer;

	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, GrantType[] grantTypes) =>
		new GoogleAuthProvider().AddAuthentication(builder, services, grantTypes, Scheme);

	/// <summary>A Google OAuth client registration: no pool and no region.</summary>
	public static Credentials Client(string clientId, GrpcProvider provider = GrpcProvider.Google) => new()
	{
		ClientId = clientId,
		ClientSecret = "not-used-by-google-0123456789abcdef",
		Provider = provider,
	};
}
