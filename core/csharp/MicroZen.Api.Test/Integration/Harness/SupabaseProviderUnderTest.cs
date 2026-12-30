extern alias MicroZenCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Auth.Supabase;
using CoreProvider = MicroZenCore::MicroZen.Grpc.V1.Provider;
using Credentials = MicroZenCore::MicroZen.Grpc.V1.OAuth2Credentials;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration.Harness;

/// <summary>
/// Supabase: the issuer is the project's <c>/auth/v1</c> URL, which comes from configuration
/// (<c>MicroZen:Supabase:Issuers</c>), not from the registry.
/// </summary>
/// <param name="configuration">Replaces the default configuration (one issuer, <see cref="Issuer"/>).</param>
/// <param name="beforeRegistration">Runs on the services before the provider registers, for example to add a log capture.</param>
public sealed class SupabaseProviderUnderTest(
	IReadOnlyDictionary<string, string?>? configuration = null,
	Action<IServiceCollection>? beforeRegistration = null) : IAuthProviderUnderTest
{
	/// <summary>A clearly fake project ref.</summary>
	public const string Issuer = "https://abcdefghijklmnopqrst.supabase.co/auth/v1";

	public string Scheme { get; init; } = JwtBearerDefaults.AuthenticationScheme;

	public string Name => "supabase";

	public IReadOnlyDictionary<string, string?> Configuration { get; } =
		configuration ?? new Dictionary<string, string?> { ["MicroZen:Supabase:Issuers:0"] = Issuer };

	/// <summary>Supabase tokens are issued by the project, whatever client is registered.</summary>
	public string IssuerFor(Credentials registration) => Issuer;

	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, GrantType[] grantTypes)
	{
		beforeRegistration?.Invoke(services);
		new SupabaseAuthProvider().AddAuthentication(builder, services, grantTypes, Scheme);
	}

	/// <summary>A registration for a Supabase OAuth client. Supabase has no secret for a public (PKCE) client.</summary>
	public static Credentials Client(string clientId, CoreProvider provider = CoreProvider.Supabase) => new()
	{
		ClientId = clientId,
		Provider = provider,
	};
}
