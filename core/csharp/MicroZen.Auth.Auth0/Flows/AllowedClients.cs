using System.Reactive.Linq;
using System.Security.Claims;
using MicroZen.Core.State;
using MicroZen.Grpc.V1;

namespace MicroZen.Auth.Auth0.Flows;

/// <summary>
/// Rejects tokens that were not issued to an Auth0 client MicroZen allows.
/// </summary>
/// <remarks>
/// Auth0 names the client in <c>azp</c> (default profile) or <c>client_id</c> (RFC 9068 profile). <c>aud</c> holds the API,
/// not the client, so it plays no part here.
/// </remarks>
internal static class AllowedClients
{
	/// <summary>The client ids of every Auth0 credential in the latest state; empty when there is no state.</summary>
	public static HashSet<string> Current(MicroZenOAuth2State state)
	{
		// State is backed by a BehaviorSubject, so subscribing yields the latest value synchronously.
		var current = state.State.Take(1).Wait();
		if (current is not { } value) return [];
		// Only Auth0 registrations count; other providers' clients share this state.
		return value.ClientCredentials.Where(c => c.Provider == Provider.Auth0).Select(c => c.ClientId).ToHashSet(StringComparer.Ordinal);
	}

	/// <summary>Every client claim the token carries must be allowed, and it must carry at least one.</summary>
	public static bool IsAllowed(ClaimsPrincipal? principal, HashSet<string> allowed)
	{
		var claims = principal?.FindAll("azp").Concat(principal.FindAll("client_id")).ToList() ?? [];
		return claims.Count > 0 && claims.All(c => allowed.Contains(c.Value));
	}
}
