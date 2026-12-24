using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace MicroZen.Auth.Supabase.Flows;

/// <summary>
/// Rejects tokens issued to an OAuth client MicroZen does not allow. A user session with no <c>client_id</c>
/// (the dashboard's own sign-in) is accepted only when <see cref="SupabaseOptions.AllowDirectSessions"/> is true.
/// </summary>
/// <remarks>
/// The allowed clients are read from the MicroZen state on every call, so a client removed from the registry is
/// denied at the next poll even though its tokens have not expired. Before the first poll the state is empty and
/// every token that names a client is denied (fail closed). Direct sessions do not use the registry.
/// </remarks>
internal static class AllowedClients
{
	public static bool IsAllowed(ClaimsPrincipal? principal, HashSet<string> registeredClientIds, SupabaseOptions config)
	{
		var clientId = principal?.FindFirst("client_id")?.Value;
		return clientId is null ? config.AllowDirectSessions : registeredClientIds.Contains(clientId);
	}
}
