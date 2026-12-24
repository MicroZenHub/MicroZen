using System.Security.Claims;

namespace MicroZen.Auth.Auth0.Flows;

/// <summary>
/// Ties a token to the kind of flow the API is wired for, so a user token cannot stand in for a
/// machine token and the reverse. Fails closed: a missing or unexpected claim rejects the token.
/// </summary>
/// <remarks>
/// Machine tokens have <c>gty</c> = <c>client-credentials</c> and <c>sub</c> = <c>{client_id}@clients</c> (default profile),
/// or <c>sub</c> = client id (RFC 9068 profile). User tokens have the user as <c>sub</c>.
/// </remarks>
internal static class TokenKind
{
	public static bool IsExpected(ClaimsPrincipal? principal, bool machineToken)
	{
		if (principal is null) return false;
		// Core's scope check skips tokens whose token_use is "id". Auth0 never sets it, so a token that has it is refused.
		if (principal.HasClaim(c => c.Type == "token_use")) return false;

		// The JWT handler may map "sub" to NameIdentifier, so accept both.
		var sub = (principal.FindFirst("sub") ?? principal.FindFirst(ClaimTypes.NameIdentifier))?.Value;
		if (string.IsNullOrEmpty(sub)) return false;
		var clientId = (principal.FindFirst("azp") ?? principal.FindFirst("client_id"))?.Value;
		var isMachine = principal.FindFirst("gty")?.Value == "client-credentials"
			|| (clientId is not null && (sub == clientId || sub == clientId + "@clients"));

		return machineToken ? isMachine : !isMachine;
	}
}
