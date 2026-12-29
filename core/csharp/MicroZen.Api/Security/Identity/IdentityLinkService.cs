using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MicroZen.Api.Context;
using MicroZen.Api.Entities;

namespace MicroZen.Api.Security.Identity;

/// <inheritdoc />
public class IdentityLinkService(MicroZenContext db, ILogger<IdentityLinkService> logger) : IIdentityLinkService
{
	/// <inheritdoc />
	public Task<Guid?> FindUserIdAsync(ExternalIdentity identity, CancellationToken ct = default) =>
		// A LINQ query (never FindAsync) so the query filters drop soft-deleted links and links of soft-deleted users.
		// Comparison is ordinal: Postgres compares varchar with the default (case-sensitive) collation.
		db.OrganizationUserIdentities
			.Where(i => i.Provider == identity.Provider && i.Issuer == identity.Issuer && i.Subject == identity.Subject)
			.Select(i => (Guid?)i.OrganizationUser.UserId)
			.FirstOrDefaultAsync(ct);

	/// <inheritdoc />
	public async Task<Guid> EnsureUserAsync(ExternalIdentity identity, string? email, CancellationToken ct = default)
	{
		// The unique index on live (Provider, Issuer, Subject) makes the loser of two concurrent first logins fail
		// on insert. Retry once: the second pass finds the link the winner inserted.
		for (var attempt = 0; ; attempt++)
		{
			var existing = await FindUserIdAsync(identity, ct);
			if (existing is { } found) return found;

			await RetireStaleLinkAsync(identity, ct);

			var userId = Guid.CreateVersion7();
			var user = new OrganizationUser
			{
				UserId = userId,
				Email = email ?? string.Empty,
				Organizations = [],
				CreatedBy = userId,
				ModifiedBy = userId
			};
			db.OrganizationUserIdentities.Add(new OrganizationUserIdentity
			{
				OrganizationUser = user,
				Provider = identity.Provider,
				Issuer = identity.Issuer,
				Subject = identity.Subject,
				CreatedBy = userId,
				ModifiedBy = userId
			});
			try
			{
				await db.SaveChangesAsync(ct);
				logger.LogDebug("Linked identity {Provider}/{IdentityHash} to organization user {OrganizationUserId}",
					identity.Provider, HashOf(identity), user.Id);
				return userId;
			}
			catch (DbUpdateException) when (attempt == 0)
			{
				db.ChangeTracker.Clear();
			}
		}
	}

	/// <summary>
	/// A live link whose owner was soft-deleted is hidden by the query filter but still holds the unique index.
	/// Soft-delete it so the identity can be linked to a fresh user. The fresh user has none of the old memberships.
	/// </summary>
	private async Task RetireStaleLinkAsync(ExternalIdentity identity, CancellationToken ct)
	{
		var stale = await db.OrganizationUserIdentities
			.IgnoreQueryFilters()
			.Where(i => i.Provider == identity.Provider && i.Issuer == identity.Issuer && i.Subject == identity.Subject
				&& i.DeletedOn == null && i.OrganizationUser.DeletedOn != null)
			.ToListAsync(ct);
		var now = DateTime.UtcNow;
		foreach (var link in stale)
		{
			link.DeletedOn = now;
			link.ModifiedOn = now;
		}
	}

	/// <summary>First 8 hex characters of SHA-256(issuer|subject). The only form of the identity that is logged.</summary>
	private static string HashOf(ExternalIdentity identity) =>
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{identity.Issuer}|{identity.Subject}")))[..8];
}
