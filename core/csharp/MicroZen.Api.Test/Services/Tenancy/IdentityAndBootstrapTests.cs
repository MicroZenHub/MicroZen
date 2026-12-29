using System.Security.Claims;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using MicroZen.Api.Security.Identity;
using MicroZen.Api.Security.Tenancy;
using MicroZen.Grpc.V1;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Services.Tenancy;

/// <summary>#79: identity edge cases, soft-delete interaction, org-creation bootstrap.</summary>
public class IdentityAndBootstrapTests : TenantFixture
{
	private static readonly Guid UserA = TenantTestKit.UserA;

	// Description, AvatarUrl and WebsiteUrl are StringValue wrappers: the existing create path
	// dereferences them, so tests (like real clients) always send all three.
	private static OrganizationMessage Org(string name) =>
		new() { Name = name, Description = "d", AvatarUrl = "a", WebsiteUrl = "w" };

	private static async Task<StatusCode> CodeOf(Func<Task> act) => (await ThrowsAsync<RpcException>(act)).StatusCode;

	// ---- callers with no or partial access -----------------------------------------

	[Fact]
	public async Task CallerWithoutOrganizationUserRow_SeesEmptyLists_PermissionDeniedById_DeniedCreate()
	{
		var nobody = TenantTestKit.UserNobody;

		var clients = await Clients(nobody).GetManyClients(new ManyClientsRequest { Type = ClientType.Api }, Call);
		Empty(clients.Clients);
		Equal(0, clients.Total);
		Empty((await Orgs(nobody).GetOrganizations(new MultipleOrganizationsRequest(), Call)).Organizations);
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(nobody).GetClient(new ClientRequest { Id = ClientA }, Call)));
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Orgs(nobody).GetOrganization(new GetOrganizationRequest { Id = OrgA }, Call)));
		Equal(StatusCode.PermissionDenied, await CodeOf(() =>
			Clients(nobody).CreateClient(new ClientMessage { Name = "n", Type = ClientType.Api, Description = "d", OrganizationId = OrgA }, Call)));
	}

	[Fact]
	public async Task UnmappableCaller_EveryService_PermissionDenied()
	{
		await using var db = Fresh();
		var unmappable = TenantTestKit.Unmappable;
		var tenants = new TenantAccessService(db);
		var clients = new MicroZen.Api.Services.ClientsGrpcService(db, unmappable, tenants);
		var orgs = new MicroZen.Api.Services.OrganizationsService(db, unmappable, tenants, new MicroZen.Api.Security.Identity.IdentityLinkService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<MicroZen.Api.Security.Identity.IdentityLinkService>.Instance));
		var keys = new MicroZen.Api.Services.ClientApiKeysService(db, unmappable, tenants);
		var users = new MicroZen.Core.Api.Services.OrganizationUsersService(db, unmappable, tenants);

		var calls = new List<Func<Task>>
		{
			() => clients.GetClient(new ClientRequest { Id = ClientA }, Call),
			() => clients.GetManyClients(new ManyClientsRequest(), Call),
			() => clients.CreateClient(new ClientMessage { OrganizationId = OrgA }, Call),
			() => clients.UpdateClient(new ClientMessage { Id = ClientA }, Call),
			() => clients.AuthorizeClients(new AuthorizeClientsRequest { Id = ClientA }, Call),
			() => clients.DisallowClients(new DisallowClientsRequest { Id = ClientA }, Call),
			() => clients.DeleteClient(new DeleteClientRequest { Id = ClientA }, Call),
			() => orgs.GetOrganization(new GetOrganizationRequest { Id = OrgA }, Call),
			() => orgs.GetOrganizations(new MultipleOrganizationsRequest(), Call),
			() => orgs.UpsertOrganization(new OrganizationMessage { Name = "x" }, Call),
			() => orgs.DisableOrganization(new DisableOrganizationRequest { Id = OrgA }, Call),
			() => orgs.EnableOrganization(new EnableOrganizationRequest { Id = OrgA }, Call),
			() => users.GetOrganizationUsers(new GetOrganizationUsersRequest { OrganizationId = OrgA }, Call),
			() => keys.RequestClientApiKey(new MicroZen.Grpc.Entities.RequestClientApiKeyRequest { ClientId = ClientA }, Call),
			() => keys.UpdateClientApiKey(new MicroZen.Grpc.Entities.UpdateClientApiKeyRequest { ApiKey = KeyA }, Call),
			() => keys.DisableClientApiKey(new MicroZen.Grpc.Entities.DisableClientApiKeyRequest { ApiKey = KeyA }, Call),
		};
		foreach (var call in calls)
		{
			var ex = await ThrowsAsync<RpcException>(call);
			Equal(StatusCode.PermissionDenied, ex.StatusCode);
			Equal("Caller identity is not recognized.", ex.Status.Detail);
		}
	}

	[Fact]
	public async Task SoftDeletedMember_LosesAllAccess()
	{
		await using (var seed = Fresh())
		{
			(await seed.OrganizationUsers.SingleAsync(u => u.UserId == UserA)).DeletedOn = DateTime.UtcNow;
			await seed.SaveChangesAsync();
		}

		Empty((await Orgs(UserA).GetOrganizations(new MultipleOrganizationsRequest(), Call)).Organizations);
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).GetClient(new ClientRequest { Id = ClientA }, Call)));
	}

	[Fact]
	public async Task SoftDeletedOrganization_HidesItsClientsKeysAndMembersFromMembers()
	{
		await using (var seed = Fresh())
		{
			(await seed.Organizations.SingleAsync(o => o.Id == OrgA)).DeletedOn = DateTime.UtcNow;
			await seed.SaveChangesAsync();
		}

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).GetClient(new ClientRequest { Id = ClientA }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Users(UserA).GetOrganizationUsers(new GetOrganizationUsersRequest { OrganizationId = OrgA }, Call)));
	}

	// ---- org creation bootstrap -----------------------------------------------------

	[Fact]
	public async Task UpsertOrganization_Id0_FirstTimeUser_CreatesMembership_AndOrgIsVisible()
	{
		var newUser = Guid.NewGuid();

		var created = await Orgs(newUser, "new@example.com").UpsertOrganization(Org("Fresh"), Call);

		await using var db = Fresh();
		var member = await db.OrganizationUsers.Include(u => u.Organizations).SingleAsync(u => u.UserId == newUser);
		Equal("new@example.com", member.Email);
		Equal(created.Id, Single(member.Organizations).Id);
		Equal(newUser, (await db.Organizations.SingleAsync(o => o.Id == created.Id)).CreatedBy);
		Equal(created.Id, Single((await Orgs(newUser).GetOrganizations(new MultipleOrganizationsRequest(), Call)).Organizations).Id);
	}

	[Fact]
	public async Task UpsertOrganization_Id0_SecondCreate_ReusesTheSameOrganizationUser()
	{
		var newUser = Guid.NewGuid();
		await Orgs(newUser).UpsertOrganization(Org("One"), Call);
		await Orgs(newUser).UpsertOrganization(Org("Two"), Call);

		await using var db = Fresh();
		var member = await db.OrganizationUsers.Include(u => u.Organizations).SingleAsync(u => u.UserId == newUser);
		Equal(2, member.Organizations.Count);
	}

	[Fact]
	public async Task UpsertOrganization_Id0_NoEmailClaim_StoresEmptyEmail()
	{
		var newUser = Guid.NewGuid();

		await Orgs(newUser, email: null).UpsertOrganization(Org("No email"), Call);

		await using var db = Fresh();
		Equal(string.Empty, (await db.OrganizationUsers.SingleAsync(u => u.UserId == newUser)).Email);
	}

	[Fact]
	public async Task UpsertOrganization_Id0_ExistingMember_CanThenCreateClientInNewOrg()
	{
		var created = await Orgs(UserA).UpsertOrganization(Org("Another"), Call);

		var client = await Clients(UserA).CreateClient(
			new ClientMessage { Name = "c", Type = ClientType.Api, Description = "d", OrganizationId = created.Id }, Call);

		Equal(created.Id, client.OrganizationId);
	}

	[Fact]
	public async Task UpsertOrganization_Id0_BySoftDeletedMember_CreatesFreshLiveRow_WithoutOldMemberships()
	{
		// GIVEN UserA's membership row is soft-deleted
		await using (var seed = Fresh())
		{
			(await seed.OrganizationUsers.SingleAsync(u => u.UserId == UserA)).DeletedOn = DateTime.UtcNow;
			await seed.SaveChangesAsync();
		}

		// WHEN UserA creates an organization
		var created = await Orgs(UserA).UpsertOrganization(Org("Comeback"), Call);

		// THEN one new live row exists, holding only the new org; the old row stays deleted
		await using var db = Fresh();
		var live = await db.OrganizationUsers.Include(u => u.Organizations).SingleAsync(u => u.UserId == UserA);
		Equal(created.Id, Single(live.Organizations).Id);
		Equal(2, await db.OrganizationUsers.IgnoreQueryFilters().CountAsync(u => u.UserId == UserA));
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).GetClient(new ClientRequest { Id = ClientA }, Call)));
	}

	[Fact]
	public void OrganizationUser_UserId_HasUniqueIndexOverLiveRows()
	{
		// the guard against duplicate rows from concurrent first-time creates (the InMemory provider
		// does not enforce it, so the configuration itself is pinned here and by the migration)
		using var db = Fresh();
		var entity = db.Model.FindEntityType(typeof(MicroZen.Api.Entities.OrganizationUser))!;
		var index = Single(entity.GetIndexes(), i => i.Properties.Single().Name == "UserId");
		True(index.IsUnique);
		Equal("\"DeletedOn\" IS NULL", index.GetFilter());
	}

	// ---- UserId is a plain uuid (issue blocker 3) -----------------------------------

	[Fact]
	public async Task OrganizationUser_UserId_IsLookedUpByEquality_NotByEncryptedColumn()
	{
		// the membership lookup is OrganizationUser.UserId == guid; Email/FirstName/LastName are
		// encrypted strings with a random IV and are never used for tenancy
		await using var db = Fresh();
		var found = await db.OrganizationUsers.Where(u => u.UserId == UserA).Select(u => u.UserId).SingleAsync();
		Equal(UserA, found);
		var model = db.Model.FindEntityType(typeof(MicroZen.Api.Entities.OrganizationUser))!;
		Null(model.FindProperty(nameof(MicroZen.Api.Entities.OrganizationUser.UserId))!.GetValueConverter());
	}

	// ---- TenantAccessService --------------------------------------------------------

	[Fact]
	public async Task OrganizationIdsOf_ZeroOneTwoOrgs_AndSoftDeletedExcluded()
	{
		await TenantTestKit.SeedMemberAsync(Options, UserA, OrgB);
		await using var db = Fresh();
		var tenants = new TenantAccessService(db);

		Empty(await tenants.OrganizationIdsOf(TenantTestKit.UserNobody).ToListAsync());
		Equal([OrgA, OrgB], (await tenants.OrganizationIdsOf(UserA).ToListAsync()).Order());
		Equal([OrgB], await tenants.OrganizationIdsOf(TenantTestKit.UserB).ToListAsync());

		// a soft-deleted org and a soft-deleted user drop out
		(await db.Organizations.SingleAsync(o => o.Id == OrgB)).DeletedOn = DateTime.UtcNow;
		await db.SaveChangesAsync();
		await using var fresh = Fresh();
		Equal([OrgA], await new TenantAccessService(fresh).OrganizationIdsOf(UserA).ToListAsync());
	}

	[Fact]
	public async Task TenantQueries_ComposeIntoOneStatement_NoMaterializedIdList()
	{
		await using var db = Fresh();
		var tenants = new TenantAccessService(db);

		// composing the scoped queryable into a further query must translate (it is a subquery, not a list)
		var sql = tenants.ClientsFor(UserA).Where(c => c.Name.Contains("Client")).Select(c => c.Id).ToQueryString();

		NotEmpty(sql);
		var ids = await tenants.ClientsFor(UserA).Select(c => c.Id).ToListAsync();
		Equal([ClientA], ids);
	}

	[Fact]
	public async Task OrganizationsForIncludingDeleted_ExcludesSoftDeletedUsers()
	{
		await using (var seed = Fresh())
		{
			(await seed.Organizations.SingleAsync(o => o.Id == OrgA)).DeletedOn = DateTime.UtcNow;
			await seed.SaveChangesAsync();
		}
		await using var db = Fresh();
		var tenants = new TenantAccessService(db);
		Equal([OrgA], await tenants.OrganizationsForIncludingDeleted(UserA).Select(o => o.Id).ToListAsync());

		await using (var seed = Fresh())
		{
			(await seed.OrganizationUsers.SingleAsync(u => u.UserId == UserA)).DeletedOn = DateTime.UtcNow;
			await seed.SaveChangesAsync();
		}
		await using var after = Fresh();
		Empty(await new TenantAccessService(after).OrganizationsForIncludingDeleted(UserA).ToListAsync());
	}

	// ---- CallerIdentityResolver -----------------------------------------------------

	private static CallerIdentityResolver Resolver(params string[] claims)
	{
		var config = new ConfigurationBuilder()
			.AddInMemoryCollection(claims.Select((c, i) => new KeyValuePair<string, string?>($"MicroZen:UserIdClaims:{i}", c)))
			.Build();
		return new CallerIdentityResolver(config);
	}

	private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
		new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

	[Fact]
	public void Resolver_ReadsGuidSub()
	{
		var id = Guid.NewGuid();
		Equal(id, Resolver().GetUserId(Principal(("sub", id.ToString()))));
	}

	[Fact]
	public void Resolver_NonGuidSub_IsUnmappable()
	{
		Null(Resolver().GetUserId(Principal(("sub", "auth0|abc123"))));
		Null(Resolver().GetUserId(Principal(("sub", Guid.Empty.ToString()))));
		Null(Resolver().GetUserId(Principal()));
		Null(Resolver().GetUserId((ClaimsPrincipal?)null));
	}

	[Fact]
	public void Resolver_FallsBackToNameIdentifier_WhenNoSub()
	{
		var id = Guid.NewGuid();
		Equal(id, Resolver().GetUserId(Principal((ClaimTypes.NameIdentifier, id.ToString()))));
	}

	[Fact]
	public void Resolver_ConfiguredClaimList_OverridesDefaultAndFirstPresentClaimWins()
	{
		var sub = Guid.NewGuid();
		var oid = Guid.NewGuid();
		var principal = Principal(("sub", sub.ToString()), ("oid", oid.ToString()));

		Equal(oid, Resolver("oid").GetUserId(principal));
		Equal(sub, Resolver("sub", "oid").GetUserId(principal));
		Equal(oid, Resolver("oid", "sub").GetUserId(principal));
		// a present but non-Guid first claim does not fall through to a later one
		Null(Resolver("sub", "oid").GetUserId(Principal(("sub", "not-a-guid"), ("oid", oid.ToString()))));
	}
}
