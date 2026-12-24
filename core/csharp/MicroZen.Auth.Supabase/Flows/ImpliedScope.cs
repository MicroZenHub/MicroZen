using System.Security.Claims;

namespace MicroZen.Auth.Supabase.Flows;

/// <summary>
/// Supabase access tokens carry no <c>scope</c> claim, so the scope policy would deny every one. When a token has none,
/// this adds <see cref="SupabaseOptions.ImpliedScopes"/> as one <c>scope</c> claim. Supabase user tokens are full-access
/// tokens; the real limit on data is per-organization membership. A <c>scope</c> claim the token already has
/// (for example from a Custom Access Token Hook) is never touched.
/// </summary>
internal static class ImpliedScope
{
	public static void Apply(ClaimsPrincipal? principal, SupabaseOptions config)
	{
		if (principal?.Identity is not ClaimsIdentity identity || config.ImpliedScopes.Length == 0) return;
		if (principal.HasClaim(c => c.Type == "scope")) return;
		identity.AddClaim(new Claim("scope", string.Join(' ', config.ImpliedScopes)));
	}
}
