using Microsoft.EntityFrameworkCore;
using MicroZen.Api.Context;
using MicroZen.Api.Entities;
using MicroZen.Api.Entities.AuthCredentials;
using MicroZen.Grpc.V1;

namespace MicroZen.Core.Api.Test.Services.Tenancy;

/// <summary>
/// Two tenants over one in-memory database (#79).
/// Org A (1): UserA, client 10, credential 100, API key <see cref="KeyA"/>.
/// Org B (2): UserB, client 20, credential 200, API key <see cref="KeyB"/>.
/// <see cref="TenantTestKit.UserNobody"/> has no OrganizationUser row at all.
/// Every call gets a fresh context, as each gRPC call gets its own scoped context, so the
/// change tracker can never satisfy a read that the tenant predicate should hide.
/// </summary>
public abstract class TenantFixture : IDisposable
{
	protected const int OrgA = 1, OrgB = 2, ClientA = 10, ClientB = 20, CredA = 100, CredB = 200;
	protected const string KeyA = "mcz_key_of_org_a", KeyB = "mcz_key_of_org_b";

	protected readonly DbContextOptions<MicroZenContext> Options;

	protected TenantFixture()
	{
		Environment.SetEnvironmentVariable("EncryptionKey", "1234567890");
		Options = new DbContextOptionsBuilder<MicroZenContext>()
			.UseInMemoryDatabase($"Tenancy_{Guid.NewGuid():N}")
			.Options;
		SeedAsync().GetAwaiter().GetResult();
	}

	private async Task SeedAsync()
	{
		await TenantTestKit.SeedMemberAsync(Options, TenantTestKit.UserA, OrgA, "Org A");
		await TenantTestKit.SeedMemberAsync(Options, TenantTestKit.UserB, OrgB, "Org B");
		await using var db = Fresh();
		db.Clients.Add(NewClient(ClientA, OrgA, CredA, KeyA));
		db.Clients.Add(NewClient(ClientB, OrgB, CredB, KeyB));
		await db.SaveChangesAsync();
	}

	private static Client NewClient(int id, int orgId, int credId, string key) => new()
	{
		Id = id,
		Name = $"Client {id}",
		Type = ClientType.Api,
		Description = $"Client {id}",
		OrganizationId = orgId,
		OAuth2Credentials =
		[
			new OAuth2ClientCredentials
			{
				Id = credId,
				OAuth2GrantType = GrantType.ClientCredentials,
				OAuth2ClientId = $"oauth-{credId}",
				OAuth2ClientSecret = $"secret-{credId}",
			}
		],
		APIKeys = [new ClientAPIKey { Id = Guid.NewGuid(), ApiKey = key, ClientId = id }],
	};

	protected MicroZenContext Fresh() => new(Options);

	protected static global::Grpc.Core.ServerCallContext Call => TestServerCallContext.Create();

	protected MicroZen.Api.Services.ClientsGrpcService Clients(Guid caller) => TenantTestKit.ClientsService(Fresh(), caller);
	protected MicroZen.Api.Services.OrganizationsService Orgs(Guid caller, string? email = null) => TenantTestKit.OrganizationsService(Fresh(), caller, email);
	protected MicroZen.Api.Services.ClientApiKeysService Keys(Guid caller) => TenantTestKit.ApiKeysService(Fresh(), caller);
	protected MicroZen.Core.Api.Services.OrganizationUsersService Users(Guid caller) => TenantTestKit.OrganizationUsersService(Fresh(), caller);

	public void Dispose()
	{
		GC.SuppressFinalize(this);
		Environment.SetEnvironmentVariable("EncryptionKey", null);
	}
}
