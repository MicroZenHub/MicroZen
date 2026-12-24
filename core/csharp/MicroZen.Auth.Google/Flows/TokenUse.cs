using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace MicroZen.Auth.Google.Flows;

/// <summary>
/// Checks the token is a user ID token and marks it as one for the scope policy.
/// </summary>
/// <remarks>
/// A Google ID token has no <c>scope</c> and no <c>token_use</c>. MicroZen.Core exempts <c>token_use=id</c> from the scope check,
/// so after every other check has passed this sets that claim. The allowed-client (<c>aud</c>) check is the access gate.
/// </remarks>
internal static class TokenUse
{
	private const string ClaimName = "token_use";
	private const string IdTokenUse = "id";
	private const int MaxSubjectLength = 255; // Google: sub is at most 255 ASCII characters.

	/// <summary>Adds the check after any <c>OnTokenValidated</c> handler already set (e.g. <see cref="AllowedClients"/>).</summary>
	public static void Require(JwtBearerOptions options)
	{
		var previous = options.Events.OnTokenValidated;
		options.Events.OnTokenValidated = async context =>
		{
			await previous(context);
			if (context.Result?.Failure is not null) return;
			if (!HasSubject(context.Principal))
			{
				context.Fail("The token has no valid subject.");
				return;
			}
			MarkAsIdToken(context.Principal!);
		};
	}

	private static bool HasSubject(ClaimsPrincipal? principal)
	{
		// The JWT handler may map "sub" to NameIdentifier, so accept both.
		var sub = (principal?.FindFirst("sub") ?? principal?.FindFirst(ClaimTypes.NameIdentifier))?.Value;
		return !string.IsNullOrEmpty(sub) && sub.Length <= MaxSubjectLength;
	}

	// A token may carry its own token_use (for example "access"); it must not decide the scope exemption.
	private static void MarkAsIdToken(ClaimsPrincipal principal)
	{
		var identity = principal.Identities.First();
		foreach (var claim in principal.FindAll(ClaimName).ToList())
			claim.Subject?.RemoveClaim(claim);
		identity.AddClaim(new Claim(ClaimName, IdTokenUse));
	}
}
