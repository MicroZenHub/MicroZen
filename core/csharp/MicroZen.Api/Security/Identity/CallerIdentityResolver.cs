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

	/// <summary>The configuration key holding the host's provider name.</summary>
	public const string ProviderConfigKey = "MicroZen:Provider";

	/// <summary>The longest issuer or subject that fits the link columns. Longer values are never truncated.</summary>
	public const int MaxIdentityLength = OrganizationUserIdentityConfig.MaxLength;

	private readonly ExternalIdentityReader _reader;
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
		_reader = new ExternalIdentityReader(configuration);
		_links = links;
		// Provider comes from host configuration, never from a claim. Only Auth0 and Google take the link path until
		// the Guid providers are bound to their provider (#175 PR 2), so this stays behavior-neutral.
		var named = ProviderNames.ToProvider(configuration[ProviderConfigKey]);
		_linkedProvider = named is Provider.Auth0 or Provider.Google ? named : null;
	}

	/// <inheritdoc />
	public Task<CallerResolution> ResolveAsync(ServerCallContext call, CancellationToken ct = default) =>
		_memo ??= ResolveCoreAsync(call.GetHttpContext().User, ct);

	private async Task<CallerResolution> ResolveCoreAsync(ClaimsPrincipal principal, CancellationToken ct)
	{
		// A Guid claim wins and the database is not touched (Cognito, Supabase, Entra oid, Auth0 UserIdClaims workaround).
		if (GetUserId(principal) is { } guid) return new CallerResolution(guid);
		if (_links is null) return new CallerResolution(null);
		var issuer = principal.FindFirstValue("iss");
		if (issuer is null || ProviderOf(issuer) is not { } provider) return new CallerResolution(null);
		if (_reader.Read(principal, provider) is not { } identity) return new CallerResolution(null);
		return await _links.FindUserIdAsync(identity, ct) is { } linked
			? new CallerResolution(linked)
			: new CallerResolution(null, identity);
	}

	// The one place #158 (several providers on one host) changes: provider becomes a function of the issuer.
	private Provider? ProviderOf(string issuer) => _linkedProvider;

	/// <inheritdoc />
	public string? GetEmail(ServerCallContext call) => call.GetHttpContext().User.FindFirstValue("email");

	/// <summary>
	/// Resolves the user id from a principal. The first configured claim that is present decides:
	/// if its value is not a Guid the caller is unmappable (null), later claims are not tried.
	/// </summary>
	/// <param name="principal">The validated principal.</param>
	public Guid? GetUserId(ClaimsPrincipal? principal) => _reader.GetUserId(principal);
}
