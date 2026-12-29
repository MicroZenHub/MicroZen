using System.Security.Claims;
using Grpc.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Api.Entities;
using MicroZen.Grpc.V1;

namespace MicroZen.Api.Security.Identity;

/// <summary>
/// Resolves the caller from the request principal. Reads the raw <c>sub</c> claim
/// (falling back to <see cref="ClaimTypes.NameIdentifier"/>); the claim list can be
/// overridden with the <c>MicroZen:UserIdClaims</c> configuration array. When that yields no Guid and the host runs a
/// provider whose <c>sub</c> is not a Guid (Auth0, Google), the validated (issuer, subject) is looked up in the identity
/// links (#154). Scoped: the result is memoized for the request and never cached across requests.
/// </summary>
public class CallerIdentityResolver : ICallerIdentityResolver
{
	/// <summary>The configuration key holding the ordered list of claims that carry the user id.</summary>
	public const string UserIdClaimsConfigKey = "MicroZen:UserIdClaims";

	private static readonly string[] DefaultUserIdClaims = ["sub", ClaimTypes.NameIdentifier];

	/// <summary>The configuration key holding the host's provider name.</summary>
	public const string ProviderConfigKey = "MicroZen:Provider";

	/// <summary>The longest issuer or subject that fits the link columns. Longer values are never truncated.</summary>
	public const int MaxIdentityLength = OrganizationUserIdentityConfig.MaxLength;

	private const string GoogleIssuer = "https://accounts.google.com";

	private readonly string[] _userIdClaims;
	private readonly Provider? _linkedProvider;
	private readonly IIdentityLinkService? _links;
	private Task<CallerResolution>? _memo;

	/// <summary>The Guid parser only: no link step. For tests of <see cref="GetUserId(ClaimsPrincipal?)"/>.</summary>
	/// <param name="configuration">Application configuration.</param>
	public CallerIdentityResolver(IConfiguration configuration) : this(configuration, null) { }

	/// <param name="configuration">Application configuration.</param>
	/// <param name="links">The identity link lookup.</param>
	[ActivatorUtilitiesConstructor]
	public CallerIdentityResolver(IConfiguration configuration, IIdentityLinkService? links)
	{
		var configured = configuration.GetSection(UserIdClaimsConfigKey).Get<string[]>();
		_userIdClaims = configured is { Length: > 0 } ? configured : DefaultUserIdClaims;
		_links = links;
		// Provider comes from host configuration, never from a claim. Fixed set; #155 adds Okta.
		_linkedProvider = configuration[ProviderConfigKey]?.ToLowerInvariant() switch
		{
			"auth0" => Provider.Auth0,
			"google" => Provider.Google,
			_ => null
		};
	}

	/// <inheritdoc />
	public Task<CallerResolution> ResolveAsync(ServerCallContext call, CancellationToken ct = default) =>
		_memo ??= ResolveCoreAsync(call.GetHttpContext().User, ct);

	private async Task<CallerResolution> ResolveCoreAsync(ClaimsPrincipal principal, CancellationToken ct)
	{
		// A Guid claim wins and the database is not touched (Cognito, Supabase, Entra oid, Auth0 UserIdClaims workaround).
		if (GetUserId(principal) is { } guid) return new CallerResolution(guid);
		if (_links is null || ExternalIdentityOf(principal) is not { } identity) return new CallerResolution(null);
		return await _links.FindUserIdAsync(identity, ct) is { } linked
			? new CallerResolution(linked)
			: new CallerResolution(null, identity);
	}

	/// <summary>
	/// The linkable identity of a validated user token, or null (4.1): host provider is linkable, <c>sub</c> and <c>iss</c>
	/// are present and fit their columns, and the token is not a machine token.
	/// </summary>
	private ExternalIdentity? ExternalIdentityOf(ClaimsPrincipal principal)
	{
		// The JWT bearer handler may map the raw "sub" claim to NameIdentifier despite AddMicroZenAuth clearing the
		// JwtSecurityTokenHandler map (the validated principal of a real token carries it that way). Prefer the raw claim.
		var subject = principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
		var issuer = principal.FindFirstValue("iss");
		if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(issuer)) return null;
		if (subject.EndsWith("@clients", StringComparison.Ordinal)) return null;
		if (string.Equals(principal.FindFirstValue("gty"), "client-credentials", StringComparison.Ordinal)) return null;
		if (ProviderOf() is not { } provider) return null;
		// Google spells its issuer two ways; store one so a user is not split in two.
		if (provider == Provider.Google && issuer == "accounts.google.com") issuer = GoogleIssuer;
		if (subject.Length > MaxIdentityLength || issuer.Length > MaxIdentityLength) return null;
		return new ExternalIdentity(provider, issuer, subject);
	}

	// The one place #158 (several providers on one host) changes: provider becomes a function of the issuer.
	private Provider? ProviderOf() => _linkedProvider;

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
