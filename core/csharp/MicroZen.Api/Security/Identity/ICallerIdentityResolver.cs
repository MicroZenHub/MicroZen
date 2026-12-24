using Grpc.Core;

namespace MicroZen.Api.Security.Identity;

/// <summary>
/// Reads the identity of the caller of a gRPC call from its validated token.
/// </summary>
public interface ICallerIdentityResolver
{
	/// <summary>
	/// The caller's user Guid from the token, or null when absent or not a Guid.
	/// </summary>
	/// <param name="call">The current gRPC call.</param>
	Guid? GetUserId(ServerCallContext call);

	/// <summary>
	/// The caller's email claim if present. Used only to bootstrap an <c>OrganizationUser</c> row.
	/// </summary>
	/// <param name="call">The current gRPC call.</param>
	string? GetEmail(ServerCallContext call);
}
