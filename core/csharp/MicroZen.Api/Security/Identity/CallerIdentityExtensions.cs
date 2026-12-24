using Grpc.Core;

namespace MicroZen.Api.Security.Identity;

/// <summary>
/// Helpers for services that require a mappable caller.
/// </summary>
public static class CallerIdentityExtensions
{
	/// <summary>
	/// The caller's user id, or a <see cref="StatusCode.PermissionDenied"/> <see cref="RpcException"/>
	/// when the token carries no Guid subject (machine tokens, non-Guid providers).
	/// </summary>
	/// <param name="resolver">The resolver.</param>
	/// <param name="call">The current gRPC call.</param>
	/// <exception cref="RpcException">PermissionDenied - Caller identity is not recognized.</exception>
	public static Guid RequireUserId(this ICallerIdentityResolver resolver, ServerCallContext call) =>
		resolver.GetUserId(call) ??
		throw new RpcException(new Status(StatusCode.PermissionDenied, "Caller identity is not recognized."));
}
