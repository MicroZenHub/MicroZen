using System.Net;
using System.Net.Http;
using System.Reflection;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Api.Context;
using MicroZen.Api.Definitions;
using MicroZen.Api.Entities;
using MicroZen.Grpc.V1;
using static Xunit.Assert;
using static MicroZen.Api.Security.APIKeys.APIKeyGenerator;
using ClientsGrpcService = MicroZen.Api.Services.ClientsGrpcService;

namespace MicroZen.Core.Api.Test.Auth;

/// <summary>
/// End-to-end tests for #144 against the real <c>Program</c> pipeline: the two RPCs that
/// MicroZen.Core polls (<c>GetClientIdFromApiKey</c>, <c>GetAllowedOAuthClientCredentials</c>)
/// authenticate with <c>X-API-Key</c> alone, and a key is limited to its own client.
/// No bearer / test-authenticated header is sent in these calls.
/// </summary>
public class APIKeyAuthenticationTests(MicroZenApiFactory factory) : IClassFixture<MicroZenApiFactory>
{
	private sealed record Seeded(int ClientAId, int ClientBId, string KeyA, string KeyB, string ExpiredKey, string DeletedKey);

	private async Task<Seeded> Seed()
	{
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<MicroZenContext>();
		var clientA = new Client { Name = "A", Type = ClientType.Api, OrganizationId = 1, Description = "A" };
		var clientB = new Client { Name = "B", Type = ClientType.Api, OrganizationId = 1, Description = "B" };
		db.Clients.AddRange(clientA, clientB);
		await db.SaveChangesAsync();
		var seeded = new Seeded(clientA.Id, clientB.Id, GenerateAPIKey(), GenerateAPIKey(), GenerateAPIKey(), GenerateAPIKey());
		db.ClientAPIKeys.AddRange(
			new ClientAPIKey { ClientId = clientA.Id, ApiKey = seeded.KeyA },
			new ClientAPIKey { ClientId = clientB.Id, ApiKey = seeded.KeyB },
			new ClientAPIKey { ClientId = clientA.Id, ApiKey = seeded.ExpiredKey, ExpiresOn = new DateTime(1979, 1, 1) },
			new ClientAPIKey { ClientId = clientA.Id, ApiKey = seeded.DeletedKey, DeletedOn = new DateTime(1970, 1, 1), DeletedBy = Guid.NewGuid() });
		await db.SaveChangesAsync();
		return seeded;
	}

	private async Task<HttpStatusCode> Get(string route, string? apiKey)
	{
		using var request = new HttpRequestMessage(HttpMethod.Get, route);
		if (apiKey is not null)
			request.Headers.Add(Constants.APIKeyHeader, apiKey);
		using var response = await factory.CreateClient().SendAsync(request);
		return response.StatusCode;
	}

	private static string AllowedRoute(int clientId) => $"/api/v1/client/{clientId}/allowed-clients";
	private static string KeyRoute(string key) => $"/api/v1/clients/api-key/{key}";

	[Fact]
	public async Task ValidKey_ReadsItsOwnClient()
	{
		var s = await Seed();
		Equal(HttpStatusCode.OK, await Get(AllowedRoute(s.ClientAId), s.KeyA));
	}

	[Fact]
	public async Task ValidKey_ResolvesItsOwnClientId()
	{
		var s = await Seed();
		Equal(HttpStatusCode.OK, await Get(KeyRoute(s.KeyA), s.KeyA));
	}

	[Fact]
	public async Task KeyOfClientA_CannotReadClientB()
	{
		var s = await Seed();
		Equal(HttpStatusCode.Forbidden, await Get(AllowedRoute(s.ClientBId), s.KeyA));
	}

	[Fact]
	public async Task KeyOfClientA_CannotResolveClientBsKey()
	{
		var s = await Seed();
		Equal(HttpStatusCode.Forbidden, await Get(KeyRoute(s.KeyB), s.KeyA));
	}

	[Fact]
	public async Task MissingKey_IsUnauthenticated()
	{
		var s = await Seed();
		Equal(HttpStatusCode.Unauthorized, await Get(AllowedRoute(s.ClientAId), null));
		Equal(HttpStatusCode.Unauthorized, await Get(KeyRoute(s.KeyA), null));
	}

	[Theory]
	[InlineData("not-a-key")]
	[InlineData("mcz_unknown_00000000")]
	public async Task MalformedOrUnknownKey_IsUnauthenticated(string key)
	{
		var s = await Seed();
		Equal(HttpStatusCode.Unauthorized, await Get(AllowedRoute(s.ClientAId), key));
		Equal(HttpStatusCode.Unauthorized, await Get(KeyRoute(key), key));
	}

	[Fact]
	public async Task WellFormedButUnissuedKey_IsUnauthenticated()
	{
		var s = await Seed();
		Equal(HttpStatusCode.Unauthorized, await Get(AllowedRoute(s.ClientAId), GenerateAPIKey()));
	}

	[Fact]
	public async Task ExpiredKey_IsUnauthenticated()
	{
		var s = await Seed();
		Equal(HttpStatusCode.Unauthorized, await Get(AllowedRoute(s.ClientAId), s.ExpiredKey));
	}

	[Fact]
	public async Task DeletedOrDisabledKey_IsUnauthenticated()
	{
		var s = await Seed();
		Equal(HttpStatusCode.Unauthorized, await Get(AllowedRoute(s.ClientAId), s.DeletedKey));
	}

	[Fact]
	public async Task ValidKey_GrantsNothingOutsideTheTwoPollingRpcs()
	{
		// An API key is not a user: it must not open the user-facing RPCs.
		var s = await Seed();
		Equal(HttpStatusCode.Unauthorized, await Get($"/api/v1/client/{s.ClientAId}", s.KeyA));
		Equal(HttpStatusCode.Unauthorized, await Get("/api/v1/clients", s.KeyA));
	}

	/// <summary>
	/// ClientsGrpcService has no class-level [Authorize] (it would be AND-ed with the API-key
	/// policy). Guards that every RPC still has its own authorization attribute.
	/// </summary>
	[Fact]
	public void EveryClientsRpc_HasAnAuthorizeAttribute_AndOnlyThePollingRpcsUseTheApiKeyPolicy()
	{
		var rpcs = typeof(ClientsGrpcService)
			.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
			.ToList();
		NotEmpty(rpcs);
		string[] polling = [nameof(ClientsGrpcService.GetClientIdFromApiKey), nameof(ClientsGrpcService.GetAllowedOAuthClientCredentials)];
		foreach (var rpc in rpcs)
		{
			var authorize = rpc.GetCustomAttribute<AuthorizeAttribute>();
			NotNull(authorize);
			Equal(polling.Contains(rpc.Name) ? Constants.APIKeyAuthPolicy : null, authorize!.Policy);
		}
		Null(typeof(ClientsGrpcService).GetCustomAttribute<AuthorizeAttribute>());
	}
}
