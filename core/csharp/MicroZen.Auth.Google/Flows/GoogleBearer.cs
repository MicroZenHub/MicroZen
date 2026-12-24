using System.Reactive.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using MicroZen.Core.State;

namespace MicroZen.Auth.Google.Flows;

/// <summary>
/// Registers ONE JWT bearer scheme at startup and reads the allowed Google clients from
/// <see cref="MicroZenOAuth2State"/> on every request. The state is empty until the first poll of the
/// MicroZen authority (5s after start), so it cannot be read at registration time. While it is empty,
/// no audience is allowed and every token is rejected (fail closed).
/// </summary>
internal static class GoogleBearer
{
	/// <summary>Google ID tokens carry either of these as <c>iss</c>.</summary>
	public static readonly string[] Issuers = ["https://accounts.google.com", "accounts.google.com"];

	public const string DiscoveryUrl = "https://accounts.google.com/.well-known/openid-configuration";

	/// <summary>Configures <paramref name="options"/> to validate Google ID tokens against the latest state on each request.</summary>
	public static void Configure(JwtBearerOptions options, MicroZenOAuth2State state)
	{
		// Built on first use: options.Backchannel is only available after all options configuration has run.
		var manager = new Lazy<ConfigurationManager<OpenIdConnectConfiguration>>(() => new ConfigurationManager<OpenIdConnectConfiguration>(
			DiscoveryUrl,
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
		});

		options.TokenValidationParameters = new TokenValidationParameters
		{
			IssuerValidator = (issuer, _, _) => Issuers.Contains(issuer, StringComparer.Ordinal)
				? issuer
				: throw new SecurityTokenInvalidIssuerException("The token issuer is not Google."),
			IssuerSigningKeyResolver = (_, _, kid, _) => DiscoveredKeys(manager.Value, kid),
			ValidAlgorithms = [SecurityAlgorithms.RsaSha256], // Google's id_token_signing_alg_values_supported
			ValidateIssuerSigningKey = true,
			ValidateIssuer = true,
			ValidateLifetime = true,
			ValidateAudience = false, // replaced by AllowedClients, because the allowed list changes at runtime
		};
		// The handler needs a configuration source; keys come from the resolver above, so it is empty.
		options.Configuration = new OpenIdConnectConfiguration();
		AllowedClients.Require(options, state);
		TokenUse.Require(options);
	}

	// The signing keys Google's discovery document publishes, cached and refreshed on an unknown kid.
	private static IEnumerable<SecurityKey> DiscoveredKeys(ConfigurationManager<OpenIdConnectConfiguration> manager, string? kid)
	{
		// shortcut: blocks a thread while keys are fetched, because the key resolver is synchronous. Cached after the first call.
		var keys = manager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult().SigningKeys;
		if (kid is null || keys.Any(k => k.KeyId == kid)) return keys;
		manager.RequestRefresh(); // key rotation: refetch (rate-limited by RefreshInterval)
		return manager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult().SigningKeys;
	}
}
