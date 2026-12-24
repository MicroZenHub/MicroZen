using System.Reactive.Linq;
using System.Security.Claims;
using MicroZen.Core.State;
using MicroZen.Grpc.V1;

namespace MicroZen.Auth.Entra.Flows;

/// <summary>
/// Rejects tokens that were not issued to a calling application MicroZen allows.
/// </summary>
/// <remarks>
/// The caller is <c>azp</c> in a v2.0 token and <c>appid</c> in a v1.0 token. The set is read from the
/// latest <see cref="MicroZenOAuth2State"/> on every request, so removing a client in MicroZen denies its
/// already-issued tokens on the next call.
/// </remarks>
internal static class AllowedClients
{
	/// <summary>Client ids of the registrations for Azure in the latest state; empty when there is no state.</summary>
	public static HashSet<string> Current(MicroZenOAuth2State state)
	{
		// State is backed by a BehaviorSubject, so subscribing yields the latest value synchronously.
		var current = state.State.Take(1).Wait();
		if (current is not { } value) return [];
		// Only Azure registrations are Entra clients; other providers' clients share this state.
		return value.ClientCredentials
			.Where(c => c.Provider == Provider.Azure && !string.IsNullOrEmpty(c.ClientId))
			.Select(c => c.ClientId)
			.ToHashSet(StringComparer.OrdinalIgnoreCase); // client ids are GUIDs
	}

	/// <summary>True when the caller claim for the token's <c>ver</c> is one of <paramref name="allowed"/>.</summary>
	public static bool IsAllowed(ClaimsPrincipal? principal, HashSet<string> allowed)
	{
		var caller = principal?.FindFirst("ver")?.Value switch
		{
			EntraOptions.V2 => principal.FindFirst("azp")?.Value,
			EntraOptions.V1 => principal.FindFirst("appid")?.Value,
			_ => null,
		};
		return !string.IsNullOrEmpty(caller) && allowed.Contains(caller);
	}
}
