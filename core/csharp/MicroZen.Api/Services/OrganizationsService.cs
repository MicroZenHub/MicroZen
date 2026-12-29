using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using MicroZen.Api.Context;
using MicroZen.Grpc.V1;
using LinqKit;
using MicroZen.Api.Entities;
using MicroZen.Api.Security.Identity;
using MicroZen.Api.Security.Tenancy;

namespace MicroZen.Api.Services;

/// <summary>
/// The Organizations gRPC/REST service.
/// </summary>
/// <param name="db"><see cref="MicroZenContext"/></param>
/// <param name="caller">Resolves the calling user from the token.</param>
/// <param name="tenants">The tenant boundary: every organization read goes through it.</param>
/// <param name="links">Provisions the user of an unlinked Auth0 or Google caller at organization creation (#154).</param>
[Authorize]
public class OrganizationsService(MicroZenContext db, ICallerIdentityResolver caller, ITenantAccessService tenants, IIdentityLinkService links) : OrganizationsGrpcService.OrganizationsGrpcServiceBase
{
	/// <inheritdoc />
	// Tenant check: ITenantAccessService.OrganizationsFor
	public override async Task<OrganizationMessage> GetOrganization(GetOrganizationRequest request, ServerCallContext context) =>
		// FirstOrDefaultAsync (not FindAsync): the global DeletedOn == null query filter
		// is only applied to composable LINQ queries. FindAsync is a key lookup that
		// short-circuits on the change tracker and bypasses the filter, so a soft-deleted
		// org would still be returned here. Query instead so #55 is actually fixed.
		(await tenants.OrganizationsFor(await caller.RequireUserIdAsync(context)).FirstOrDefaultAsync(o => o.Id == request.Id))?.ToMessage() ??
		throw TenantDenial.For(await tenants.OrganizationExistsAsync(request.Id), "Organization not found");

	/// <inheritdoc />
	// Tenant check: ITenantAccessService.OrganizationsFor
	public override async Task<MultipleOrganizationsResponse> GetOrganizations(MultipleOrganizationsRequest request, ServerCallContext context)
	{
		var predicate = PredicateBuilder.New<Organization>(true);
		if (!string.IsNullOrEmpty(request.SearchTerm))
		{
			// Case-insensitive name contains. Provider-agnostic on purpose:
			// Npgsql translates ToLower()/Contains() to SQL LOWER()/strpos, and
			// the InMemory provider the test suite uses evaluates it in memory.
			// (Replaces the untranslatable Contains(..., StringComparison) overload;
			// matches the Clients search fix from #50.)
			var searchTerm = request.SearchTerm.ToLower();
			predicate.And(o => o.Name.ToLower().Contains(searchTerm));
		}
		var organizations = await tenants.OrganizationsFor(await caller.RequireUserIdAsync(context))
			.Where(predicate)
			.Select(o => o.ToMessage())
			.ToListAsync();
		var response = new MultipleOrganizationsResponse();
		response.Organizations.AddRange(organizations);
		return response;
	}

	/// <inheritdoc />
	/// <remarks>
	/// Id 0 creates an organization and makes the caller its first member. A non-zero Id updates
	/// only an organization the caller belongs to; an organization of another tenant is PermissionDenied and an unknown id is NotFound (it never creates).
	/// </remarks>
	// Tenant check: ITenantAccessService.OrganizationsFor / CreateOrganizationAsync
	public override async Task<OrganizationMessage> UpsertOrganization(OrganizationMessage request, ServerCallContext context)
	{
		if (request.Id == 0)
		{
			// The only RPC that may create a user (#154 3.2). An unmappable caller still gets PermissionDenied.
			var who = await caller.ResolveAsync(context);
			var creator = who.UserId ??
				(who.Unlinked is { } identity
					? await links.EnsureUserAsync(identity, caller.GetEmail(context))
					: throw CallerIdentityExtensions.NotRecognized());
			return (await tenants.CreateOrganizationAsync(creator, caller.GetEmail(context), request)).ToMessage();
		}

		var userId = await caller.RequireUserIdAsync(context);

		var organization = await tenants.OrganizationsFor(userId).FirstOrDefaultAsync(o => o.Id == request.Id);
		if (organization is null)
			throw TenantDenial.For(await tenants.OrganizationExistsAsync(request.Id), $"No Organization found for Id {request.Id}");
		organization.Name = request.Name;
		organization.Description = request.Description;
		organization.AvatarUrl = request.AvatarUrl;
		organization.WebsiteUrl = request.WebsiteUrl;
		organization.ModifiedOn = DateTime.UtcNow;
		organization.ModifiedBy = userId;
		await db.SaveChangesAsync();
		return organization.ToMessage();
	}

	/// <inheritdoc />
	// Tenant check: ITenantAccessService.OrganizationsFor (FindAsync would bypass the tenant predicate)
	public override async Task<DisableOrganizationResponse> DisableOrganization(DisableOrganizationRequest request, ServerCallContext context)
	{
		var userId = await caller.RequireUserIdAsync(context);
		var organization = await tenants.OrganizationsFor(userId).FirstOrDefaultAsync(o => o.Id == request.Id);
		if (organization is null)
			throw TenantDenial.For(await tenants.OrganizationExistsAsync(request.Id), $"No Organization found for Id {request.Id}");
		organization.DeletedOn = DateTime.UtcNow;
		organization.DeletedBy = userId;
		await db.SaveChangesAsync();

		return new DisableOrganizationResponse()
		{
			Id = request.Id,
			DisabledOn = organization.DeletedOn.Value.ToTimestamp()
		};
	}

	/// <inheritdoc />
	// Tenant check: ITenantAccessService.OrganizationsForIncludingDeleted
	public override async Task<OrganizationMessage> EnableOrganization(EnableOrganizationRequest request, ServerCallContext context)
	{
		// The org being re-enabled is, by definition, soft-deleted, so the global
		// DeletedOn == null query filter would hide it; the tenant service opts out of
		// the filters and re-applies the membership check by hand.
		var userId = await caller.RequireUserIdAsync(context);
		var organization = await tenants.OrganizationsForIncludingDeleted(userId)
			.FirstOrDefaultAsync(o => o.Id == request.Id);
		if (organization is null)
			throw TenantDenial.For(await tenants.OrganizationExistsAsync(request.Id, includeDeleted: true), $"No Organization found for Id {request.Id}");
		organization.DeletedOn = null;
		organization.DeletedBy = null;
		organization.ModifiedOn = DateTime.UtcNow;
		organization.ModifiedBy = userId;
		await db.SaveChangesAsync();

		return organization.ToMessage();
	}
}
