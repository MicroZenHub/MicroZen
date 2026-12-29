using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using MicroZen.Api.Context;
using MicroZen.Api.Entities;
using MicroZen.Api.Security.APIKeys;
using MicroZen.Api.Security.Identity;
using MicroZen.Api.Security.Tenancy;
using MicroZen.Grpc.Entities;

namespace MicroZen.Api.Services;

/// <summary>
/// The ClientApiKeys gRPC/REST service.
/// </summary>
/// <param name="db"><see cref="MicroZenContext"/></param>
/// <param name="caller">Resolves the calling user from the token.</param>
/// <param name="tenants">The tenant boundary: every client and key read goes through it.</param>
[Authorize]
public class ClientApiKeysService(MicroZenContext db, ICallerIdentityResolver caller, ITenantAccessService tenants) : ClientApiKeysGrpcService.ClientApiKeysGrpcServiceBase
{
	/// <inheritdoc />
	/// <exception cref="RpcException"><see cref="StatusCode.PermissionDenied"/> - The client belongs to another organization. <see cref="StatusCode.NotFound"/> - no such client.</exception>
	public override async Task<RequestClientApiKeyResponse> RequestClientApiKey(RequestClientApiKeyRequest request, ServerCallContext context)
	{
		var userId = await caller.RequireUserIdAsync(context);
		// Tenant check: ITenantAccessService.ClientsFor
		if (!await tenants.ClientsFor(userId).AnyAsync(c => c.Id == request.ClientId))
			throw TenantDenial.For(await tenants.ClientExistsAsync(request.ClientId), "Client not found.");
		var clientApiKey = new ClientAPIKey()
		{
			ApiKey = APIKeyGenerator.GenerateAPIKey(),
			ClientId = request.ClientId,
			ExpiresOn = request.ExpiresOn.ToDateTime(),
			ModifiedOn = DateTime.UtcNow,
			CreatedBy = userId,
			ModifiedBy = userId,
		};
		await db.ClientAPIKeys.AddAsync(clientApiKey);
		await db.SaveChangesAsync();

		return new RequestClientApiKeyResponse()
		{
			ApiKey = clientApiKey.ApiKey,
		};
	}

	/// <inheritdoc />
	/// <exception cref="RpcException"><see cref="StatusCode.NotFound"/> gRPC Exception thrown if API Key is not found</exception>
	public override async Task<UpdateClientApiKeyResponse> UpdateClientApiKey(UpdateClientApiKeyRequest request, ServerCallContext context)
	{
		var userId = await caller.RequireUserIdAsync(context);
		// Tenant check: ITenantAccessService.ApiKeysFor
		var existingClientAPIKey = await tenants.ApiKeysFor(userId).FirstOrDefaultAsync(x => x.ApiKey == request.ApiKey);
		if (existingClientAPIKey is null)
			throw TenantDenial.For(await tenants.ApiKeyExistsAsync(request.ApiKey), "API Key not found");
		existingClientAPIKey.ExpiresOn = request.ExpiresOn.ToDateTime();
		existingClientAPIKey.ModifiedOn = DateTime.UtcNow;
		existingClientAPIKey.ModifiedBy = userId;
		db.Update(existingClientAPIKey);
		await db.SaveChangesAsync();

		return new UpdateClientApiKeyResponse()
		{
			ApiKey = existingClientAPIKey.ApiKey,
			ExpiresOn = existingClientAPIKey.ExpiresOn != null ? existingClientAPIKey.ExpiresOn.Value.ToTimestamp() :
				new Google.Protobuf.WellKnownTypes.Timestamp() { Seconds = 1, Nanos = 1 },
		};
	}

	/// <inheritdoc />
	/// <exception cref="RpcException"><see cref="StatusCode.NotFound"/> gRPC Exception thrown if API Key is not found</exception>
	public override async Task<DisableClientApiKeyResponse> DisableClientApiKey(DisableClientApiKeyRequest request, ServerCallContext context)
	{
		var userId = await caller.RequireUserIdAsync(context);
		// Tenant check: ITenantAccessService.ApiKeysFor
		var existingClientAPIKey = await tenants.ApiKeysFor(userId).FirstOrDefaultAsync(x => x.ApiKey == request.ApiKey);
		if (existingClientAPIKey is null)
			throw TenantDenial.For(await tenants.ApiKeyExistsAsync(request.ApiKey), "API Key not found");
		existingClientAPIKey.ExpiresOn = DateTime.UtcNow;
		existingClientAPIKey.DeletedOn = DateTime.UtcNow;
		existingClientAPIKey.DeletedBy = userId;
		db.Update(existingClientAPIKey);
		await db.SaveChangesAsync();
		return new DisableClientApiKeyResponse()
		{
			ApiKey = existingClientAPIKey.ApiKey,
			DisabledOn = existingClientAPIKey.DeletedOn.Value.ToTimestamp()
		};
	}
}
