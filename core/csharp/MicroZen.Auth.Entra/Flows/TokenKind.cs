using System.Security.Claims;

namespace MicroZen.Auth.Entra.Flows;

/// <summary>
/// Ties a token to the kind of flow the API is wired for, so a user token cannot stand in for an app token and the reverse,
/// and builds the <c>scope</c> claim Core's scope policy reads. Fails closed.
/// </summary>
/// <remarks>
/// Entra has no <c>token_use</c> claim. A user access token carries <c>scp</c>. An app-only token has no <c>scp</c>,
/// has <c>roles</c>, and has the same value in <c>sub</c> and <c>oid</c> (the service principal).
/// ID tokens are not API credentials, so they are rejected and get no exemption from the scope check.
/// </remarks>
internal static class TokenKind
{
	/// <summary>The <c>token_use</c> value added to accepted tokens; Core only exempts the value <c>id</c>.</summary>
	public const string AccessUse = "access";

	/// <summary>Checks the token is the expected kind and, if so, adds <c>scope</c> and <c>token_use</c> to its identity.</summary>
	/// <returns>True when the token is accepted</returns>
	public static bool TryApply(ClaimsPrincipal? principal, bool machineToken)
	{
		if (principal?.Identity is not ClaimsIdentity identity) return false;

		var scp = principal.FindAll("scp").Select(c => c.Value).ToList();
		var roles = principal.FindAll("roles").Select(c => c.Value).ToList();

		List<string> granted;
		if (scp.Count > 0)
		{
			if (machineToken) return false;
			// A user token that also has app roles is still a user token.
			granted = scp.SelectMany(Split).Concat(roles).ToList();
		}
		else
		{
			var sub = principal.FindFirst("sub")?.Value;
			var oid = principal.FindFirst("oid")?.Value;
			var isApp = roles.Count > 0 && !string.IsNullOrEmpty(sub) && sub == oid;
			if (!machineToken || !isApp) return false;
			granted = roles;
		}

		// A token must not bring its own scope or token_use.
		foreach (var claim in identity.FindAll("token_use").Concat(identity.FindAll("scope")).ToList())
			identity.RemoveClaim(claim);
		identity.AddClaim(new Claim("scope", string.Join(' ', granted.SelectMany(Split))));
		identity.AddClaim(new Claim("token_use", AccessUse));
		return true;
	}

	private static IEnumerable<string> Split(string value) => value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
