using System.Reactive.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using MicroZen.Core.State;
using MicroZen.Grpc.V1;

namespace MicroZen.Auth.Google.Flows;

/// <summary>
/// Rejects tokens that were not issued to a Google OAuth client MicroZen allows.
/// </summary>
/// <remarks>
/// A Google ID token names the OAuth client in <c>aud</c>. Standard audience validation stays off because the
/// allowed list changes at runtime, so this check runs after the token is validated and reads the latest state.
/// </remarks>
internal static class AllowedClients
{
	/// <summary>The client ids of the Google registrations in the latest state; empty when there is no state.</summary>
	public static HashSet<string> CurrentClientIds(MicroZenOAuth2State state)
	{
		// State is backed by a BehaviorSubject, so subscribing yields the latest value synchronously.
		var current = state.State.Take(1).Wait();
		if (current is not { } value) return [];
		// State holds the clients of every provider; only Google registrations are valid Google audiences.
		return value.ClientCredentials.Where(c => c.Provider == Provider.Google).Select(c => c.ClientId).ToHashSet(StringComparer.Ordinal);
	}

	public static void Require(JwtBearerOptions options, MicroZenOAuth2State state)
	{
		options.Events = new JwtBearerEvents
		{
			OnTokenValidated = context =>
			{
				if (!IsAllowed(context.Principal, CurrentClientIds(state)))
					context.Fail("The token was not issued to a Google client that is allowed for this API.");
				return Task.CompletedTask;
			},
		};
	}

	// Every audience the token carries must be allowed, and it must carry at least one.
	private static bool IsAllowed(ClaimsPrincipal? principal, HashSet<string> allowed)
	{
		var audiences = principal?.FindAll("aud").ToList() ?? [];
		return audiences.Count > 0 && audiences.All(c => allowed.Contains(c.Value));
	}
}
