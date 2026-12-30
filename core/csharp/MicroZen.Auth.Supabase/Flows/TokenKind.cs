using System.Security.Claims;

namespace MicroZen.Auth.Supabase.Flows;

/// <summary>
/// Accepts only Supabase user tokens. Fails closed: a missing or unexpected claim rejects the token.
/// </summary>
/// <remarks>
/// Supabase has no machine tokens. The <c>aud</c> and <c>iss</c> checks already reject <c>anon</c> and
/// <c>service_role</c> JWTs; this closed list is a second wall. Supabase <c>role</c> is a Postgres role, never a MicroZen role.
/// </remarks>
internal static class TokenKind
{
	/// <summary>Why the token is rejected, or null when it is an allowed user token.</summary>
	public static string? Rejection(ClaimsPrincipal? principal, SupabaseOptions config)
	{
		// The JWT handler may map "sub" to NameIdentifier, so accept both.
		var sub = (principal?.FindFirst("sub") ?? principal?.FindFirst(ClaimTypes.NameIdentifier))?.Value;
		if (string.IsNullOrEmpty(sub))
			return "The token has no subject.";
		var role = (principal?.FindFirst("role") ?? principal?.FindFirst(ClaimTypes.Role))?.Value;
		if (role != "authenticated")
			return "Only Supabase user tokens (role authenticated) are allowed for this API.";
		if (!config.AllowAnonymousUsers && string.Equals(principal.FindFirst("is_anonymous")?.Value, "true", StringComparison.OrdinalIgnoreCase))
			return "Supabase anonymous users are not allowed for this API.";
		return null;
	}

	/// <summary>
	/// Replaces any <c>token_use</c> the token brought with <c>access</c>. MicroZen.Core skips the scope check for <c>token_use=id</c>,
	/// so a claim from a Supabase auth hook must never decide that. Supabase tokens are always scope-checked.
	/// </summary>
	public static void MarkAsAccessToken(ClaimsPrincipal? principal)
	{
		if (principal?.Identity is not ClaimsIdentity identity) return;
		foreach (var claim in principal.FindAll("token_use").ToList())
			claim.Subject?.RemoveClaim(claim);
		identity.AddClaim(new Claim("token_use", "access"));
	}
}
