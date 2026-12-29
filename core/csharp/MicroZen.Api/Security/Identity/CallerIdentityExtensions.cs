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
	/// <param name="ct">Cancellation token.</param>
	public static async Task<Guid> RequireUserIdAsync(this ICallerIdentityResolver resolver, ServerCallContext call, CancellationToken ct = default) =>
		(await resolver.ResolveAsync(call, ct)).UserId ?? throw NotRecognized();

	/// <summary>
	/// The error for a caller that cannot be mapped. The text is the same for every cause, so it is not an oracle.
	/// </summary>
	public static RpcException NotRecognized() =>
		new(new Status(StatusCode.PermissionDenied, "Caller identity is not recognized."));
}
