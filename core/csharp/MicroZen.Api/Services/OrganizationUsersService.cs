using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using MicroZen.Api.Context;
using MicroZen.Api.Security.Identity;
using MicroZen.Api.Security.Tenancy;
using MicroZen.Grpc.V1;

namespace MicroZen.Core.Api.Services;

/// <summary>
/// The Organization Users gRPC/REST service.
/// </summary>
/// <param name="db"><see cref="MicroZenContext"/></param>
/// <param name="caller">Resolves the calling user from the token.</param>
/// <param name="tenants">The tenant boundary.</param>
[Authorize]
public class OrganizationUsersService(MicroZenContext db, ICallerIdentityResolver caller, ITenantAccessService tenants) : OrganizationUsersGrpcService.OrganizationUsersGrpcServiceBase
{
	/// <inheritdoc />
	/// <exception cref="RpcException"><see cref="StatusCode.PermissionDenied"/> - the caller is not a member. <see cref="StatusCode.NotFound"/> - no such organization.</exception>
	// Tenant check: ITenantAccessService.IsMemberAsync
	public override async Task<GetOrganizationUsersResponse> GetOrganizationUsers(GetOrganizationUsersRequest request, ServerCallContext context)
	{
		if (!await tenants.IsMemberAsync(await caller.RequireUserIdAsync(context), request.OrganizationId))
			throw TenantDenial.For(await tenants.OrganizationExistsAsync(request.OrganizationId), "Organization not found");

		var response = new GetOrganizationUsersResponse();
		var users = await db.OrganizationUsers
			.Include(ou => ou.Organizations)
			.Where(ou => ou.Organizations.Any(o => o.Id == request.OrganizationId))
			.Select(ou => ou.ToMessage()).ToListAsync();
		response.Users.AddRange(users);
		return response;
	}
}
