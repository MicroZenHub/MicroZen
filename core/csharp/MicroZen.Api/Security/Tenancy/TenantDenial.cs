using Grpc.Core;

namespace MicroZen.Api.Security.Tenancy;

/// <summary>
/// API-layer mapping of a scoped miss to a gRPC status: a row that exists in another tenant is
/// <see cref="StatusCode.PermissionDenied"/>, an id that does not exist is <see cref="StatusCode.NotFound"/>.
/// </summary>
public static class TenantDenial
{
	/// <summary>The error for a by-id call that matched nothing in the caller's organizations.</summary>
	/// <param name="existsElsewhere">Whether the id exists in any tenant (from <see cref="ITenantAccessService"/>).</param>
	/// <param name="notFoundMessage">The message used when it does not exist.</param>
	// TODO(#145): roles. A member who lacks the permission (not just the membership) is denied here too.
	public static RpcException For(bool existsElsewhere, string notFoundMessage) =>
		existsElsewhere
			? new RpcException(new Status(StatusCode.PermissionDenied, "Not a member of the organization that owns this resource."))
			: new RpcException(new Status(StatusCode.NotFound, notFoundMessage));
}
