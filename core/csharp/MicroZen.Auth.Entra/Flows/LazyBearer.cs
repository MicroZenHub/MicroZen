using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using MicroZen.Core.State;

namespace MicroZen.Auth.Entra.Flows;

/// <summary>
/// Registers ONE JWT bearer scheme at startup. The tenants come from configuration and the allowed calling
/// applications are read from <see cref="MicroZenOAuth2State"/> on every request. The state is empty until the first poll of the
/// MicroZen authority (5s after start), so it cannot be read at registration time. While it is empty, every token is rejected (fail closed).
/// </summary>
internal static class LazyBearer
{
	/// <summary>Configures <paramref name="options"/> to validate Entra access tokens against the latest state on each request.</summary>
	/// <param name="options">The bearer options to configure.</param>
	/// <param name="state">The MicroZen state, read per request.</param>
	/// <param name="entra">The validated <c>MicroZen:Entra</c> settings.</param>
	/// <param name="machineToken">True when the API takes client-credentials (app) tokens, false for user tokens.</param>
	public static void Configure(JwtBearerOptions options, MicroZenOAuth2State state, EntraOptions entra, bool machineToken)
	{
		var managers = new ConcurrentDictionary<string, ConfigurationManager<OpenIdConnectConfiguration>>();

		options.TokenValidationParameters = new TokenValidationParameters
		{
			IssuerValidator = (issuer, token, _) => ValidIssuer(entra, issuer, token),
			IssuerSigningKeyResolver = (_, token, kid, _) =>
				entra.Match(token.Issuer) is { } match
					? DiscoveredKeys(options, managers, entra, match, kid)
					: [],
			ValidateIssuerSigningKey = true,
			ValidateIssuer = true,
			ValidateLifetime = true,
			// Entra access tokens always name the API in aud. Accepting another API's token is the confused-deputy hole.
			ValidateAudience = true,
			ValidAudiences = entra.Audiences,
			ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
		};
		// Keep oid, scp, roles, azp, appid, tid and ver under their raw names.
		options.MapInboundClaims = false;
		// The handler needs a configuration source; keys and issuers come from the resolver above, so it is empty.
		options.Configuration = new OpenIdConnectConfiguration();
		options.Events = new JwtBearerEvents
		{
			OnTokenValidated = context =>
			{
				if (!AllowedClients.IsAllowed(context.Principal, AllowedClients.Current(state)))
					context.Fail("The token was not issued to a client that is allowed for this API.");
				else if (!TokenKind.TryApply(context.Principal, machineToken))
					context.Fail(machineToken
						? "Only app-only (client credentials) access tokens are allowed for this API."
						: "Only user access tokens (with scp) are allowed for this API.");
				return Task.CompletedTask;
			},
		};
	}

	// The issuer must be the exact v1 or v2 string of a configured tenant, ver must agree with that form, and tid with the tenant.
	private static string ValidIssuer(EntraOptions entra, string issuer, SecurityToken token)
	{
		if (entra.Match(issuer) is not { } match)
			throw new SecurityTokenInvalidIssuerException("The token issuer is not an allowed Entra tenant.") { InvalidIssuer = issuer };
		if (Payload(token, "ver") != match.Version)
			throw new SecurityTokenInvalidIssuerException("The token version does not match its issuer.") { InvalidIssuer = issuer };
		if (!string.Equals(Payload(token, "tid"), match.Tenant, StringComparison.Ordinal))
			throw new SecurityTokenInvalidIssuerException("The token tenant (tid) does not match its issuer.") { InvalidIssuer = issuer };
		return issuer;
	}

	private static string? Payload(SecurityToken token, string name) => token switch
	{
		JsonWebToken jwt => jwt.TryGetPayloadValue<string>(name, out var value) ? value : null,
		JwtSecurityToken jwt => jwt.Payload.TryGetValue(name, out var value) ? value as string : null,
		_ => null,
	};

	// The signing keys a tenant's metadata publishes for a token version, cached and refreshed on an unknown kid.
	private static IEnumerable<SecurityKey> DiscoveredKeys(
		JwtBearerOptions options,
		ConcurrentDictionary<string, ConfigurationManager<OpenIdConnectConfiguration>> managers,
		EntraOptions entra,
		(string Tenant, string Version) match,
		string? kid)
	{
		var address = entra.MetadataAddress(match.Tenant, match.Version);
		var manager = managers.GetOrAdd(address, _ => new ConfigurationManager<OpenIdConnectConfiguration>(
			address,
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
		// shortcut: blocks a thread while keys are fetched, because the key resolver is synchronous. Cached after the first call.
		var keys = manager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult().SigningKeys;
		if (kid is null || keys.Any(k => k.KeyId == kid)) return keys;
		manager.RequestRefresh(); // key rotation: refetch (rate-limited by RefreshInterval)
		return manager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult().SigningKeys;
	}
}
