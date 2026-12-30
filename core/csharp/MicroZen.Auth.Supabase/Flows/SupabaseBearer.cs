using System.Collections.Concurrent;
using System.Reactive.Linq;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using MicroZen.Core.State;
using MicroZen.Grpc.V1;

namespace MicroZen.Auth.Supabase.Flows;

/// <summary>
/// Registers the JWT bearer scheme for Supabase. Issuers, audience and keys come from configuration and the project JWKS;
/// the allowed OAuth clients are read from <see cref="MicroZenOAuth2State"/> on every request.
/// </summary>
internal static class SupabaseBearer
{
	/// <summary>
	/// Adds the JWT bearer scheme for Supabase access tokens.
	/// </summary>
	/// <param name="builder"><see cref="AuthenticationBuilder"/></param>
	/// <param name="services"><see cref="IServiceCollection" /></param>
	/// <param name="scheme">The authentication scheme to register under. "Bearer" for a single provider.</param>
	/// <exception cref="InvalidOperationException">Thrown when the <c>MicroZen:Supabase</c> options are invalid</exception>
	public static void AddSupabaseJwtBearer(this AuthenticationBuilder builder, IServiceCollection services, string scheme = JwtBearerDefaults.AuthenticationScheme)
	{
		var provider = services.BuildServiceProvider(); // not disposed: it owns the state the app keeps using
		var configuration = provider.GetRequiredService<IConfiguration>();
		var config = (configuration.GetSection(SupabaseOptions.SectionName).Get<SupabaseOptions>() ?? new SupabaseOptions()).Validated();
		var state = provider.GetRequiredService<MicroZenOAuth2State>();
		var logger = (provider.GetService<ILoggerFactory>() ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance)
			.CreateLogger("MicroZen.Auth.Supabase");

		// http issuers are for a local Supabase CLI only, and only when the JwtBearer option RequireHttpsMetadata is off.
		// That option is known only when the options are built, so check it there and at host start.
		services.AddOptions<JwtBearerOptions>(scheme)
			.Validate(o => !o.RequireHttpsMetadata || config.Issuers.All(i => i.StartsWith("https://", StringComparison.Ordinal)),
				"MicroZen:Supabase:Issuers has an http issuer. Use https, or set RequireHttpsMetadata to false for a local Supabase.")
			.ValidateOnStart();

		builder.AddJwtBearer(scheme, options => Configure(options, state, config, logger));
	}

	/// <summary>The client ids registered for Supabase in the latest state; empty when there is no state.</summary>
	public static HashSet<string> CurrentClientIds(MicroZenOAuth2State state)
	{
		// State is backed by a BehaviorSubject, so subscribing yields the latest value synchronously.
		var current = state.State.Take(1).Wait();
		if (current is not { } value) return [];
		// Only Supabase registrations count; other providers' clients share this state.
		return value.ClientCredentials.Where(c => c.Provider == Provider.Supabase).Select(c => c.ClientId).ToHashSet(StringComparer.Ordinal);
	}

	private static void Configure(JwtBearerOptions options, MicroZenOAuth2State state, SupabaseOptions config, ILogger logger)
	{
		var managers = new ConcurrentDictionary<string, ConfigurationManager<JsonWebKeySet>>();

		// Keep the raw claim names (sub, role, email). The default mapping would rename them to long claim URIs, and the API reads "email" as is.
		options.MapInboundClaims = false;
		options.TokenValidationParameters = new TokenValidationParameters
		{
			ValidIssuers = config.Issuers,
			ValidateIssuer = true,
			ValidAudience = config.Audience,
			ValidateAudience = true,
			ValidateLifetime = true,
			RequireExpirationTime = true,
			RequireSignedTokens = true,
			ValidateIssuerSigningKey = true,
			// The two asymmetric algorithms Supabase offers. HS256 is refused on purpose: holding the shared secret would let this service mint any user's token.
			ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256],
			IssuerSigningKeyResolver = (_, token, kid, _) => SupabaseJwks.KeysFor(options, managers, config, logger, token.Issuer, kid),
		};
		// The handler needs a configuration source; keys come from the resolver above, so it is empty.
		options.Configuration = new OpenIdConnectConfiguration();
		options.Events = new JwtBearerEvents
		{
			OnTokenValidated = context =>
			{
				// The state is read here on every request, never cached, so a removed client is denied at the next poll.
				if (!AllowedClients.IsAllowed(context.Principal, CurrentClientIds(state), config))
				{
					context.Fail("The token was not issued to a client that is allowed for this API.");
					return Task.CompletedTask;
				}
				if (TokenKind.Rejection(context.Principal, config) is { } reason)
				{
					context.Fail(reason);
					return Task.CompletedTask;
				}
				ImpliedScope.Apply(context.Principal, config);
				return Task.CompletedTask;
			},
		};
	}
}
