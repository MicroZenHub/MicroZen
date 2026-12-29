namespace MicroZen.Api.Security.Identity;

/// <summary>
/// Maps a validated external identity (provider, issuer, subject) to an <c>OrganizationUser</c> (#154).
/// Business logic only: it never throws gRPC types and never matches on email.
/// </summary>
public interface IIdentityLinkService
{
	/// <summary>
	/// The <c>UserId</c> of the live <c>OrganizationUser</c> linked to this identity, or null.
	/// A soft-deleted link, or a link of a soft-deleted user, does not resolve.
	/// </summary>
	/// <param name="identity">The validated identity.</param>
	/// <param name="ct">Cancellation token.</param>
	Task<Guid?> FindUserIdAsync(ExternalIdentity identity, CancellationToken ct = default);

	/// <summary>
	/// The linked user's id. When no live link exists, creates the <c>OrganizationUser</c> (server-generated Guid)
	/// and the link in one <c>SaveChanges</c>.
	/// </summary>
	/// <param name="identity">The validated identity.</param>
	/// <param name="email">The caller's email claim. Stored for display only, never used to find a user.</param>
	/// <param name="ct">Cancellation token.</param>
	Task<Guid> EnsureUserAsync(ExternalIdentity identity, string? email, CancellationToken ct = default);
}
