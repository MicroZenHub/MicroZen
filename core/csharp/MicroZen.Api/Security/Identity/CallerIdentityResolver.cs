using System.Security.Claims;
using Grpc.Core;
using Microsoft.Extensions.Configuration;

namespace MicroZen.Api.Security.Identity;

/// <summary>
/// Resolves the caller from the request principal. Reads the raw <c>sub</c> claim
/// (falling back to <see cref="ClaimTypes.NameIdentifier"/>); the claim list can be
/// overridden with the <c>MicroZen:UserIdClaims</c> configuration array.
/// </summary>
public class CallerIdentityResolver : ICallerIdentityResolver
{
	/// <summary>The configuration key holding the ordered list of claims that carry the user id.</summary>
	public const string UserIdClaimsConfigKey = "MicroZen:UserIdClaims";

	private static readonly string[] DefaultUserIdClaims = ["sub", ClaimTypes.NameIdentifier];

	private readonly string[] _userIdClaims;

	/// <param name="configuration">Application configuration.</param>
	public CallerIdentityResolver(IConfiguration configuration)
	{
		var configured = configuration.GetSection(UserIdClaimsConfigKey).Get<string[]>();
		_userIdClaims = configured is { Length: > 0 } ? configured : DefaultUserIdClaims;
	}

	/// <inheritdoc />
	public Task<CallerResolution> ResolveAsync(ServerCallContext call, CancellationToken ct = default) =>
		Task.FromResult(new CallerResolution(GetUserId(call.GetHttpContext().User)));

	/// <inheritdoc />
	public string? GetEmail(ServerCallContext call) => call.GetHttpContext().User.FindFirstValue("email");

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
