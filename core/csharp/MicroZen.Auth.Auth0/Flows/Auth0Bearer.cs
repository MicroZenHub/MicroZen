using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using MicroZen.Core.State;

namespace MicroZen.Auth.Auth0.Flows;

/// <summary>
/// Registers ONE JWT bearer scheme at startup and reads the allowed clients from <see cref="MicroZenOAuth2State"/> on
/// every request. The state is empty until the first poll of the MicroZen authority (5s after start), so it cannot be
/// read at registration time. While it is empty no client is allowed and every token is rejected (fail closed).
/// </summary>
internal static class Auth0Bearer
{
	/// <summary>Registers the scheme and configures it from <see cref="Auth0Options"/> once the host has built its options.</summary>
	public static void Add(AuthenticationBuilder builder, IServiceCollection services, bool machineToken)
	{
		services.AddAuth0Options();
		builder.AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, _ => { });
		services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
			.Configure<IOptions<Auth0Options>, MicroZenOAuth2State>((options, auth0, state) =>
				Configure(options, state, auth0.Value, machineToken));
	}

	/// <summary>Configures <paramref name="options"/> to validate Auth0 access tokens and check the client against the latest state on each request.</summary>
	public static void Configure(JwtBearerOptions options, MicroZenOAuth2State state, Auth0Options auth0, bool machineToken)
	{
		// The key source is built on first use: the test host and Core set the backchannel after this runs.
		var manager = new Lazy<ConfigurationManager<OpenIdConnectConfiguration>>(() => NewManager(options, auth0));

		options.TokenValidationParameters = new TokenValidationParameters
		{
			ValidateIssuer = true,
			ValidIssuer = auth0.Issuer, // "https://{Domain}/": the trailing slash is part of iss
			ValidateAudience = true,
			ValidAudience = auth0.Audience, // aud may be an array; any match passes
			ValidateLifetime = true,
			RequireExpirationTime = true,
			RequireSignedTokens = true,
			ValidateIssuerSigningKey = true,
			// RS256 only: blocks alg=none, and HS256 signed with a value an attacker knows.
			ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
			IssuerSigningKeyResolver = (_, _, kid, _) => DiscoveredKeys(manager.Value, kid),
		};
		// The handler needs a configuration source; the keys come from the resolver above, so it is empty.
		options.Configuration = new OpenIdConnectConfiguration();
		options.Events = new JwtBearerEvents
		{
			OnTokenValidated = context =>
			{
				if (!AllowedClients.IsAllowed(context.Principal, AllowedClients.Current(state)))
					context.Fail("The token was not issued to a client that is allowed for this API.");
				else if (!TokenKind.IsExpected(context.Principal, machineToken))
					context.Fail(machineToken
						? "Only client-credentials (machine) access tokens are allowed for this API."
						: "Only user access tokens are allowed for this API.");
				return Task.CompletedTask;
			},
		};
	}

	private static ConfigurationManager<OpenIdConnectConfiguration> NewManager(JwtBearerOptions options, Auth0Options auth0) =>
		new(
			auth0.MetadataAddress,
			new OpenIdConnectConfigurationRetriever(),
			// options.Backchannel is only built when MetadataAddress is set, so build the client here.
			new HttpDocumentRetriever(options.Backchannel ?? new HttpClient(options.BackchannelHttpHandler ?? new HttpClientHandler())
			{
				Timeout = options.BackchannelTimeout,
			})
			{ RequireHttps = options.RequireHttpsMetadata })
		{
			RefreshInterval = options.RefreshInterval,
			AutomaticRefreshInterval = options.AutomaticRefreshInterval,
		};

	// The signing keys the tenant's discovery document publishes, cached and refreshed on an unknown kid.
	private static IEnumerable<SecurityKey> DiscoveredKeys(ConfigurationManager<OpenIdConnectConfiguration> manager, string? kid)
	{
		// shortcut: blocks a thread while keys are fetched, because the key resolver is synchronous. Cached after the first call.
		var keys = manager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult().SigningKeys;
		if (kid is null || keys.Any(k => k.KeyId == kid)) return keys;
		manager.RequestRefresh(); // key rotation: refetch (rate-limited by RefreshInterval)
		return manager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult().SigningKeys;
	}
}
