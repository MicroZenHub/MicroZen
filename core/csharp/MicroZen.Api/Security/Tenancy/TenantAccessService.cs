using Microsoft.EntityFrameworkCore;
using MicroZen.Api.Context;
using MicroZen.Api.Entities;
using MicroZen.Api.Entities.AuthCredentials;
using MicroZen.Api.Security.APIKeys;
using MicroZen.Grpc.V1;

namespace MicroZen.Api.Security.Tenancy;

/// <inheritdoc />
public class TenantAccessService(MicroZenContext db) : ITenantAccessService
{
	/// <inheritdoc />
	// TODO(#145): roles. Today any live membership grants every permission; the join table gets a role column then.
	public IQueryable<int> OrganizationIdsOf(Guid userId) =>
		// The global DeletedOn filters drop soft-deleted users and soft-deleted organizations.
		db.OrganizationUsers
			.Where(u => u.UserId == userId)
			.SelectMany(u => u.Organizations)
			.Select(o => o.Id);

	/// <inheritdoc />
	public IQueryable<Client> ClientsFor(Guid userId)
	{
		var organizationIds = OrganizationIdsOf(userId);
		return db.Clients.Where(c => organizationIds.Contains(c.OrganizationId));
	}

	/// <inheritdoc />
	public IQueryable<Organization> OrganizationsFor(Guid userId)
	{
		var organizationIds = OrganizationIdsOf(userId);
		return db.Organizations.Where(o => organizationIds.Contains(o.Id));
	}

	/// <inheritdoc />
	public IQueryable<Organization> OrganizationsForIncludingDeleted(Guid userId) =>
		// IgnoreQueryFilters also switches off the OrganizationUser filter, so the
		// explicit u.DeletedOn == null is required: a soft-deleted user must not re-enable an org.
		db.Organizations
			.IgnoreQueryFilters()
			.Where(o => o.OrganizationUsers.Any(u => u.UserId == userId && u.DeletedOn == null));

	/// <inheritdoc />
	public IQueryable<OAuth2ClientCredentials> OAuth2CredentialsFor(Guid userId)
	{
		var clientIds = ClientsFor(userId).Select(c => c.Id);
		return db.OAuth2ClientCredentials.Where(cred => clientIds.Contains(cred.ClientId));
	}

	/// <inheritdoc />
	public IQueryable<ClientAPIKey> ApiKeysFor(Guid userId)
	{
		var clientIds = ClientsFor(userId).Select(c => c.Id);
		return db.ClientAPIKeys.WhereValid().Where(k => clientIds.Contains(k.ClientId));
	}

	/// <inheritdoc />
	public Task<bool> ClientExistsAsync(int clientId) => db.Clients.AnyAsync(c => c.Id == clientId);

	/// <inheritdoc />
	public Task<bool> OrganizationExistsAsync(int organizationId, bool includeDeleted = false) =>
		(includeDeleted ? db.Organizations.IgnoreQueryFilters() : db.Organizations).AnyAsync(o => o.Id == organizationId);

	/// <inheritdoc />
	public Task<bool> ApiKeyExistsAsync(string apiKey) => db.ClientAPIKeys.WhereValid().AnyAsync(k => k.ApiKey == apiKey);

	/// <inheritdoc />
	public Task<bool> CredentialExistsAsync(int credentialId) => db.OAuth2ClientCredentials.AnyAsync(c => c.Id == credentialId);

	/// <inheritdoc />
	// TODO(#145): roles. Membership is full access today; a role check (permission per RPC) attaches here.
	public Task<bool> IsMemberAsync(Guid userId, int organizationId, CancellationToken ct = default) =>
		OrganizationIdsOf(userId).AnyAsync(id => id == organizationId, ct);

	/// <inheritdoc />
	public async Task<Organization> CreateOrganizationAsync(Guid userId, string? email, OrganizationMessage request)
	{
		// TODO(#145): the creator becomes the first member; with roles they become the owner.
		var now = DateTime.UtcNow;
		var organization = new Organization(request)
		{
			Name = request.Name,
			CreatedOn = now,
			ModifiedOn = now,
			CreatedBy = userId,
			ModifiedBy = userId
		};

		// The unique index on live OrganizationUsers.UserId makes the loser of two concurrent first-time
		// creates fail on insert. Retry once: the second pass finds the row the winner inserted.
		for (var attempt = 0; ; attempt++)
		{
			// Through the soft-delete filter on purpose: a soft-deleted user gets a new live row
			// (the filtered index allows it) and does not regain the old memberships.
			var user = await db.OrganizationUsers
				.Include(u => u.Organizations)
				.FirstOrDefaultAsync(u => u.UserId == userId);
			if (user is null)
			{
				user = new OrganizationUser
				{
					UserId = userId,
					Email = email ?? string.Empty,
					Organizations = [],
					CreatedBy = userId,
					ModifiedBy = userId
				};
				db.OrganizationUsers.Add(user);
			}
			user.Organizations.Add(organization);
			try
			{
				await db.SaveChangesAsync();
				return organization;
			}
			catch (DbUpdateException) when (attempt == 0)
			{
				db.ChangeTracker.Clear();
			}
		}
	}
}
