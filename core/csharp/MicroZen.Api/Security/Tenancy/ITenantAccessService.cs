using MicroZen.Api.Entities;
using MicroZen.Api.Entities.AuthCredentials;
using MicroZen.Grpc.V1;

namespace MicroZen.Api.Security.Tenancy;

/// <summary>
/// Business-layer tenant boundary. Every read or write of tenant-owned data goes through
/// the scoped queries here, so a row in another tenant is simply not returned.
/// TODO(#145): membership is the only relation today, so every member has full access. Roles attach here:
/// the scoped queries and <see cref="IsMemberAsync"/> will take a required permission.
/// Never throws gRPC types; the API layer maps results to status codes.
/// </summary>
public interface ITenantAccessService
{
	/// <summary>Ids of the live organizations the user belongs to. A subquery, never materialized.</summary>
	IQueryable<int> OrganizationIdsOf(Guid userId);

	/// <summary>Clients that belong to the user's organizations.</summary>
	IQueryable<Client> ClientsFor(Guid userId);

	/// <summary>The user's organizations (soft-deleted ones excluded).</summary>
	IQueryable<Organization> OrganizationsFor(Guid userId);

	/// <summary>
	/// The user's organizations including soft-deleted ones, for re-enabling. Membership still
	/// requires a live (not soft-deleted) <c>OrganizationUser</c>.
	/// </summary>
	IQueryable<Organization> OrganizationsForIncludingDeleted(Guid userId);

	/// <summary>OAuth2 credentials that belong to clients of the user's organizations.</summary>
	IQueryable<OAuth2ClientCredentials> OAuth2CredentialsFor(Guid userId);

	/// <summary>Valid API keys whose client belongs to the user's organizations.</summary>
	IQueryable<ClientAPIKey> ApiKeysFor(Guid userId);

	/// <summary>True when a live client with this id exists in any organization. Only for choosing between NotFound and PermissionDenied after a scoped miss.</summary>
	Task<bool> ClientExistsAsync(int clientId);

	/// <summary>True when an organization with this id exists in any tenant (optionally counting soft-deleted ones).</summary>
	Task<bool> OrganizationExistsAsync(int organizationId, bool includeDeleted = false);

	/// <summary>True when a valid API key with this value exists in any organization.</summary>
	Task<bool> ApiKeyExistsAsync(string apiKey);

	/// <summary>True when an OAuth2 credential with this id exists in any organization.</summary>
	Task<bool> CredentialExistsAsync(int credentialId);

	/// <summary>True when the user is a live member of the live organization.</summary>
	Task<bool> IsMemberAsync(Guid userId, int organizationId, CancellationToken ct = default);

	/// <summary>
	/// Creates an organization and makes the user its first member, creating the user's
	/// <c>OrganizationUser</c> row if needed. One SaveChanges.
	/// </summary>
	Task<Organization> CreateOrganizationAsync(Guid userId, string? email, OrganizationMessage request);
}
