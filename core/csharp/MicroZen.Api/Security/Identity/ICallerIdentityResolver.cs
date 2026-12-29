using Grpc.Core;
using MicroZen.Grpc.V1;

namespace MicroZen.Api.Security.Identity;

/// <summary>
/// Reads the identity of the caller of a gRPC call from its validated token.
/// </summary>
public interface ICallerIdentityResolver
{
	/// <summary>
	/// Resolves the caller: the Guid from the token claims, else the user of a live identity link, else an unlinked identity, else neither.
	/// </summary>
	/// <param name="call">The current gRPC call.</param>
	/// <param name="ct">Cancellation token.</param>
	Task<CallerResolution> ResolveAsync(ServerCallContext call, CancellationToken ct = default);

	/// <summary>
	/// The caller's email claim if present. Used only to bootstrap an <c>OrganizationUser</c> row.
	/// </summary>
	/// <param name="call">The current gRPC call.</param>
	string? GetEmail(ServerCallContext call);
}

/// <summary>
/// The outcome of resolving a caller.
/// </summary>
/// <param name="UserId">The caller's user Guid, or null when the caller is not mappable.</param>
/// <param name="Unlinked">A validated external identity (Auth0, Google) with no live link yet. Only UpsertOrganization(Id = 0) may provision it.</param>
public readonly record struct CallerResolution(Guid? UserId, ExternalIdentity? Unlinked = null);

/// <summary>
/// A validated identity at an external provider.
/// </summary>
/// <param name="Provider">The provider, from host configuration.</param>
/// <param name="Issuer">The validated issuer.</param>
/// <param name="Subject">The validated subject.</param>
public sealed record ExternalIdentity(Provider Provider, string Issuer, string Subject);
