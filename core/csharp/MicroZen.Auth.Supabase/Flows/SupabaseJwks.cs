using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Tokens;

namespace MicroZen.Auth.Supabase.Flows;

/// <summary>
/// Fetches a Supabase project's signing keys from <c>{issuer}/.well-known/jwks.json</c>, cached per issuer.
/// OIDC discovery is not used: Supabase documents the JWKS URL as the way to verify tokens.
/// </summary>
internal static class SupabaseJwks
{
	/// <summary>Reads <see cref="JsonWebKeySet"/> documents for <see cref="ConfigurationManager{T}"/>.</summary>
	private sealed class JwksRetriever : IConfigurationRetriever<JsonWebKeySet>
	{
		public async Task<JsonWebKeySet> GetConfigurationAsync(string address, IDocumentRetriever retriever, CancellationToken cancel) =>
			new(await retriever.GetDocumentAsync(address, cancel));
	}

	/// <summary>
	/// The signing keys to try for a token from <paramref name="issuer"/>. Empty when the issuer is not trusted.
	/// An unknown <paramref name="kid"/> asks for one refresh (rate limited by <c>RefreshInterval</c>), so key rotation works.
	/// </summary>
	public static IEnumerable<SecurityKey> KeysFor(
		Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions options,
		ConcurrentDictionary<string, ConfigurationManager<JsonWebKeySet>> managers,
		SupabaseOptions config,
		ILogger logger,
		string? issuer,
		string? kid)
	{
		if (issuer is null || !config.Issuers.Contains(issuer, StringComparer.Ordinal)) return [];

		var manager = managers.GetOrAdd(issuer, _ => new ConfigurationManager<JsonWebKeySet>(
			issuer + "/.well-known/jwks.json",
			new JwksRetriever(),
			// Built lazily: the test harness sets BackchannelHttpHandler after the provider registers.
			new HttpDocumentRetriever(options.Backchannel ?? new HttpClient(options.BackchannelHttpHandler ?? new HttpClientHandler())
			{
				Timeout = options.BackchannelTimeout,
			})
			{ RequireHttps = options.RequireHttpsMetadata })
		{
			RefreshInterval = options.RefreshInterval,
			AutomaticRefreshInterval = config.JwksCacheDuration,
		});

		// shortcut: blocks a thread while keys are fetched, because the key resolver is synchronous. Cached after the first call.
		var keys = Usable(manager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult());
		if (kid is not null && !keys.Any(k => k.KeyId == kid))
		{
			manager.RequestRefresh(); // key rotation: refetch (rate-limited by RefreshInterval)
			keys = Usable(manager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult());
		}

		if (keys.Count == 0)
			logger.LogWarning("The JWKS of Supabase issuer {Issuer} has no usable RSA or EC signing keys, so every token is rejected. A project on the legacy HS256 secret publishes none: migrate it to asymmetric signing keys.", issuer);
		return keys;
	}

	// Only RSA and EC keys meant for signatures.
	private static List<SecurityKey> Usable(JsonWebKeySet set) => set.Keys
		.Where(k => (k.Kty == JsonWebAlgorithmsKeyTypes.RSA || k.Kty == JsonWebAlgorithmsKeyTypes.EllipticCurve)
			&& (string.IsNullOrEmpty(k.Use) || k.Use == JsonWebKeyUseNames.Sig))
		.Cast<SecurityKey>().ToList();
}
