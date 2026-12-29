using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using LinqKit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using MicroZen.Api.Context;
using MicroZen.Api.Definitions;
using MicroZen.Api.Entities;
using MicroZen.Api.Entities.AuthCredentials;
using MicroZen.Api.Security.APIKeys;
using MicroZen.Api.Security.Identity;
using MicroZen.Api.Security.Tenancy;
using MicroZen.Grpc.V1;

namespace MicroZen.Api.Services;

/// <summary>
/// The Clients gRPC/REST service.
/// </summary>
/// <param name="db"><see cref="MicroZenContext"/></param>
/// <param name="caller">Resolves the calling user from the token.</param>
/// <param name="tenants">The tenant boundary: user-facing client reads go through it.</param>
/// <remarks>
/// There is deliberately no class-level <c>[Authorize]</c>: ASP.NET combines class and method
/// authorize attributes (all must pass), so the two API-key RPCs could not be reached with a key
/// alone. Every other RPC carries its own <c>[Authorize]</c>; a test guards that none is missed.
/// </remarks>
public class ClientsGrpcService(MicroZenContext db, ICallerIdentityResolver caller, ITenantAccessService tenants) : MicroZen.Grpc.V1.ClientsGrpcService.ClientsGrpcServiceBase
{
	/// <summary>
	/// The default number of clients to return per page when the caller does not specify a page size.
	/// </summary>
	private const int DefaultPageSize = 10;

	/// <inheritdoc />
	[Authorize]
	public override async Task<ManyClientsResponse> GetManyClients(ManyClientsRequest request, ServerCallContext context)
	{
		// Tenant check: ITenantAccessService.ClientsFor. Total and page share the same scoped query.
		var scoped = tenants.ClientsFor(await caller.RequireUserIdAsync(context));
		var predicate = PredicateBuilder.New<Client>(true);
		predicate.And(c => c.Type == request.Type);
		if (!string.IsNullOrEmpty(request.SearchTerm))
		{
			// Case-insensitive name contains. Provider-agnostic on purpose:
			// Npgsql translates ToLower()/Contains() to SQL LOWER()/strpos, and
			// the InMemory provider the test suite uses evaluates it in memory.
			// (Replaces the Npgsql-only EF.Functions.ILike, which neither the
			// InMemory nor Sqlite provider can translate — see PR description.)
			var searchTerm = request.SearchTerm.ToLower();
			predicate.And(c => c.Name.ToLower().Contains(searchTerm));
		}

		var response = new ManyClientsResponse();
		var page = request.Page > 0 ? request.Page : 1; // 1-based page number
		var pageSize = request.Skip > 0 ? request.Skip : DefaultPageSize; // rows per page
		var skip = (page - 1) * pageSize;

		var total = await scoped.Where(predicate).CountAsync();
		var clients = await scoped
			.Include(c => c.OAuth2Credentials)
			.Include(c => c.AllowedClientOAuth2Credentials)
			.Where(predicate)
			.OrderBy(c => c.Name)
			.Skip(skip)
			.Take(pageSize)
			.Select(c => c.ToMessage())
			.ToListAsync();

		// There is a next page only if more rows exist beyond the current window.
		var hasMore = skip + clients.Count < total;
		response.Total = total;
		if (hasMore)
		{
			response.NextUrl =
				$"clients?page={page + 1}&skip={pageSize}&searchTerm={request.SearchTerm}&type={request.Type.ToString().ToUpper()}";
		}
		response.Clients.AddRange(clients);
		return response;
	}

	/// <inheritdoc />
	/// <exception cref="RpcException">Status.NotFound - Client not found.</exception>
	// Tenant check: ITenantAccessService.ClientsFor
	[Authorize]
	public override async Task<ClientMessage> GetClient(ClientRequest request, ServerCallContext context) =>
		(await tenants.ClientsFor(await caller.RequireUserIdAsync(context))
			.Include(c => c.OAuth2Credentials)
			.Include(c => c.AllowedClientOAuth2Credentials)
			.FirstOrDefaultAsync(c => c.Id == request.Id)
		)?.ToMessage() ??
		throw TenantDenial.For(await tenants.ClientExistsAsync(request.Id), "Client not found.");

	/// <inheritdoc />
	/// <remarks>
	/// Called by MicroZen.Core polling with only an <c>X-API-Key</c>. A key may read only its own client.
	/// </remarks>
	/// <exception cref="RpcException">StatusCode.PermissionDenied - The key belongs to a different client.</exception>
	/// <exception cref="RpcException">StatusCode.NotFound - Client not found or has no allowed clients.</exception>
	[Authorize(Policy = Constants.APIKeyAuthPolicy)]
	public override async Task<MultipleClientCredentials> GetAllowedOAuthClientCredentials(ClientRequest request, ServerCallContext context)
	{
		if (APIKeyIdentity.GetClientId(context) != request.Id)
			throw new RpcException(new Status(StatusCode.PermissionDenied, "API key is not valid for this client."));

		var client = await db.Clients
			.Include(c => c.AllowedClientOAuth2Credentials)
			.FirstOrDefaultAsync(c => c.Id == request.Id);

		if (client is null)
			throw new RpcException(new Status(StatusCode.NotFound, "Client not found."));

		var response = new MultipleClientCredentials();
		response.Credentials.AddRange(
			client.AllowedClientOAuth2Credentials.Select(c => c.ToMessage()));
		return response;
	}

	/// <inheritdoc />
	/// <remarks>
	/// Called by MicroZen.Core polling with only an <c>X-API-Key</c>. A key may resolve only its own id,
	/// so it cannot be used to probe whether other keys exist.
	/// </remarks>
	/// <exception cref="RpcException">StatusCode.PermissionDenied - The request names a different key than the caller's own.</exception>
	[Authorize(Policy = Constants.APIKeyAuthPolicy)]
	public override async Task<Int32Value> GetClientIdFromApiKey(StringValue request, ServerCallContext context)
	{
		var callerClientId = APIKeyIdentity.GetClientId(context);
		if (callerClientId is null)
			throw new RpcException(new Status(StatusCode.PermissionDenied, "API key authentication is required."));
		var clientId = (await db.ClientAPIKeys
			.WhereValid()
			.Select(clientApiKey => new { clientApiKey.ClientId, clientApiKey.ApiKey })
			.FirstOrDefaultAsync(x => x.ApiKey == request.Value))?.ClientId;
		// The presented key must belong to the caller's own client; anything else is denied, not 0.
		if (clientId != callerClientId)
			throw new RpcException(new Status(StatusCode.PermissionDenied, "API key is not valid for this client."));
		return new Int32Value() { Value = clientId.Value };
	}

	/// <inheritdoc />
	/// <exception cref="RpcException"><see cref="StatusCode.PermissionDenied"/> - Not a member of the organization.</exception>
	[Authorize]
	public override async Task<ClientMessage> CreateClient(ClientMessage request, ServerCallContext context)
	{
		var userId = await caller.RequireUserIdAsync(context);
		// Tenant check: the target organization must be one of the caller's. Same answer whether or not it exists.
		if (!await tenants.IsMemberAsync(userId, request.OrganizationId))
			throw new RpcException(new Status(StatusCode.PermissionDenied, "Not a member of the organization."));
		var client = new Client()
		{
			Name = request.Name,
			Type = request.Type,
			Description = request.Description,
			CreatedOn = DateTime.UtcNow,
			ModifiedOn = DateTime.UtcNow,
			OrganizationId = request.OrganizationId,
			CreatedBy = userId,
			ModifiedBy = userId,
			OAuth2Credentials = request.OauthCredentials.Select(oAuthClientCredentials => new OAuth2ClientCredentials()
			{
				OAuth2GrantType = oAuthClientCredentials.GrantType,
				OAuth2ClientId = oAuthClientCredentials.ClientId,
				OAuth2ClientSecret = oAuthClientCredentials.ClientSecret,
				AllowedScopes = oAuthClientCredentials.AllowedScopes,
				RequirePkce = oAuthClientCredentials.RequirePkce
			}).ToArray()
		};
		await db.Clients.AddAsync(client);
		await db.SaveChangesAsync();
		return client.ToMessage();
	}

	/// <inheritdoc />
	/// <exception cref="RpcException"><see cref="StatusCode.NotFound"/> - Client not found.</exception>
	// Tenant check: ITenantAccessService.ClientsFor. request.OrganizationId is ignored: a client cannot move between organizations.
	[Authorize]
	public override async Task<ClientMessage> UpdateClient(ClientMessage request, ServerCallContext context)
	{
		var userId = await caller.RequireUserIdAsync(context);
		var client = await tenants.ClientsFor(userId).Include(c => c.OAuth2Credentials).FirstOrDefaultAsync(c => c.Id == request.Id);
		if (client is null)
			throw TenantDenial.For(await tenants.ClientExistsAsync(request.Id), "Client not found.");
		client.Name = request.Name;
		client.Type = request.Type;
		client.Description = request.Description;
		client.ModifiedOn = DateTime.UtcNow;
		client.ModifiedBy = userId;
		// Reconcile incoming credentials against the client's current set. The
		// add-vs-update split and the match key are domain rules of the client,
		// so they live on the entity (BLL/domain layer), not here in the API
		// layer. The service only orchestrates persistence.
		client.ApplyOAuth2Credentials(request.OauthCredentials);

		db.Update(client);
		await db.SaveChangesAsync();

		return client.ToMessage();
	}


	/// <inheritdoc />
	// Tenant check: ITenantAccessService.ClientsFor, and each credential must belong to one of the caller's clients
	// (allow-listing exposes that credential's secret through GetAllowedOAuthClientCredentials).
	[Authorize]
	public override async Task<AuthorizedClientsResponse> AuthorizeClients(AuthorizeClientsRequest request, ServerCallContext context)
	{
		var userId = await caller.RequireUserIdAsync(context);
		var client = await tenants.ClientsFor(userId)
			.Include(c => c.AllowedClientOAuth2Credentials)
			.FirstOrDefaultAsync(c => c.Id == request.Id);
		if (client is null)
			throw TenantDenial.For(await tenants.ClientExistsAsync(request.Id), "Client not found.");

		var authorizedCredentials = new List<OAuth2ClientCredentials>();
		foreach (var authorizedClient in request.AuthorizedClients)
		{
			switch (authorizedClient.Type)
			{
				case CredentialsType.Oauth2:
					var credentialId = authorizedClient.Id;
					var allowedClientAuthCredentials = await tenants.OAuth2CredentialsFor(userId)
						.FirstOrDefaultAsync(cred => cred.Id == credentialId);
					if (allowedClientAuthCredentials is null)
						throw TenantDenial.For(await tenants.CredentialExistsAsync(credentialId), "Auth Credentials not found.");
					client.AllowedClientOAuth2Credentials.Add(allowedClientAuthCredentials);
					authorizedCredentials.Add(allowedClientAuthCredentials);
					break;
				default:
					throw new RpcException(new Status(StatusCode.Unimplemented, "Unsupported credentials type."));
			}
		}

		await db.SaveChangesAsync();

		var response = new AuthorizedClientsResponse();
		response.AuthorizedClients.AddRange(authorizedCredentials.Select(credential => new AuthorizedClient
		{
			Id = credential.Id,
			ClientId = request.Id,
			Type = CredentialsType.Oauth2
		}));
		return response;
	}

	/// <inheritdoc />
	// Tenant check: ITenantAccessService.ClientsFor
	[Authorize]
	public override async Task<EmptyResponse> DisallowClients(DisallowClientsRequest request, ServerCallContext context)
	{
		var client = await tenants.ClientsFor(await caller.RequireUserIdAsync(context))
			.Include(c => c.AllowedClientOAuth2Credentials)
			.FirstOrDefaultAsync(c => c.Id == request.Id);
		if (client is null)
			throw TenantDenial.For(await tenants.ClientExistsAsync(request.Id), "Client not found.");

		foreach (var disallowedClient in request.DisallowedClients)
		{
			var oauthCredentials = client.AllowedClientOAuth2Credentials
				.FirstOrDefault(cred => cred.Id == disallowedClient.Id);
			if (oauthCredentials is not null)
				client.AllowedClientOAuth2Credentials.Remove(oauthCredentials);
		}

		await db.SaveChangesAsync();
		return new EmptyResponse();
	}

	/// <inheritdoc />
	/// <exception cref="RpcException"><see cref="StatusCode.NotFound"/> - Client not found.</exception>
	// Tenant check: ITenantAccessService.ClientsFor (FindAsync would bypass both the tenant and soft-delete filters)
	[Authorize]
	public override async Task<DeleteClientResponse> DeleteClient(DeleteClientRequest request, ServerCallContext context)
	{
		var userId = await caller.RequireUserIdAsync(context);
		var client = await tenants.ClientsFor(userId).FirstOrDefaultAsync(c => c.Id == request.Id);
		if (client is null)
			throw TenantDenial.For(await tenants.ClientExistsAsync(request.Id), "Client not found.");
		client.ModifiedOn = DateTime.UtcNow;
		client.DeletedOn = DateTime.UtcNow;
		client.ModifiedBy = userId;
		client.DeletedBy = userId;
		db.Clients.Update(client);
		await db.SaveChangesAsync();

		return new DeleteClientResponse()
		{
			Id = request.Id,
			DeletedOn = client.DeletedOn.HasValue ?
				client.DeletedOn.Value.ToTimestamp() :
				new Google.Protobuf.WellKnownTypes.Timestamp() { Seconds = 0, Nanos = 0 }
		};
	}
}
