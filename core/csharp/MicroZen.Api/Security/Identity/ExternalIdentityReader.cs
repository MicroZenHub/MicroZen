using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using MicroZen.Grpc.V1;

namespace MicroZen.Api.Security.Identity;

/// <summary>
/// Reads identity facts from a validated principal. A pure function of the principal and a provider: no I/O, no logging.
/// </summary>
internal sealed class ExternalIdentityReader
{
	private const string GoogleIssuer = "https://accounts.google.com";

	private static readonly string[] DefaultUserIdClaims = ["sub", ClaimTypes.NameIdentifier];

	private readonly string[] _userIdClaims;

	/// <param name="configuration">Application configuration (<c>MicroZen:UserIdClaims</c>).</param>
	public ExternalIdentityReader(IConfiguration configuration)
	{
		var configured = configuration.GetSection(CallerIdentityResolver.UserIdClaimsConfigKey).Get<string[]>();
		_userIdClaims = configured is { Length: > 0 } ? configured : DefaultUserIdClaims;
	}

	/// <summary>
	/// The linkable identity of a validated user token, or null (fail closed): <c>sub</c> and <c>iss</c> are present and
	/// fit their columns, and the token is not a machine token.
	/// </summary>
	/// <param name="principal">The validated principal.</param>
	/// <param name="provider">The provider that issued the token.</param>
	public ExternalIdentity? Read(ClaimsPrincipal principal, Provider provider)
	{
		// The JWT bearer handler may map the raw "sub" claim to NameIdentifier despite AddMicroZenAuth clearing the
		// JwtSecurityTokenHandler map (the validated principal of a real token carries it that way). Prefer the raw claim.
		var subject = principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
		var issuer = principal.FindFirstValue("iss");
		if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(issuer)) return null;
		if (subject.EndsWith("@clients", StringComparison.Ordinal)) return null;
		if (string.Equals(principal.FindFirstValue("gty"), "client-credentials", StringComparison.Ordinal)) return null;
		// Google spells its issuer two ways; store one so a user is not split in two.
		if (provider == Provider.Google && issuer == "accounts.google.com") issuer = GoogleIssuer;
		if (subject.Length > CallerIdentityResolver.MaxIdentityLength || issuer.Length > CallerIdentityResolver.MaxIdentityLength) return null;
		return new ExternalIdentity(provider, issuer, subject);
	}

	/// <summary>
	/// Resolves the user id from a principal. The first configured claim that is present decides:
	/// if its value is not a Guid the caller is unmappable (null), later claims are not tried.
	/// </summary>
	/// <param name="principal">The validated principal.</param>
	public Guid? GetUserId(ClaimsPrincipal? principal)
	{
		if (principal is null) return null;
		foreach (var claimType in _userIdClaims)
		{
			var value = principal.FindFirstValue(claimType);
			if (string.IsNullOrWhiteSpace(value)) continue;
			return Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
		}
		return null;
	}
}
