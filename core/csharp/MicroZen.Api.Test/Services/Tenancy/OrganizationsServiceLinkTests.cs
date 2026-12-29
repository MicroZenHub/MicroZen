using System.Security.Claims;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MicroZen.Api.Context;
using MicroZen.Api.Security.Identity;
using MicroZen.Api.Security.Tenancy;
using MicroZen.Grpc.V1;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Services.Tenancy;

/// <summary>#154 3.2: an unlinked Google caller is provisioned only by UpsertOrganization(Id = 0); every other RPC is denied and writes nothing.</summary>
public class OrganizationsServiceLinkTests : TenantFixture
{
	private static OrganizationMessage Org(string name, int id = 0) =>
		new() { Id = id, Name = name, Description = "d", AvatarUrl = "a", WebsiteUrl = "w" };

	private static TestServerCallContext GoogleCall(string sub = "110248495921238986420", string email = "g@example.com") =>
		TestServerCallContext.CreateFor(new ClaimsPrincipal(new ClaimsIdentity(
			[new Claim("sub", sub), new Claim("iss", "https://accounts.google.com"), new Claim("email", email)], "Test")));

	/// <summary>Services wired like the host: real resolver, link service and tenant service over one fresh context per call.</summary>
	private (MicroZenContext Db, MicroZen.Api.Services.OrganizationsService Orgs, MicroZen.Api.Services.ClientsGrpcService Clients, MicroZen.Core.Api.Services.OrganizationUsersService Users) Wired()
	{
		var db = Fresh();
		var links = new IdentityLinkService(db, NullLogger<IdentityLinkService>.Instance);
		var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["MicroZen:Provider"] = "google" }).Build();
		var resolver = new CallerIdentityResolver(config, links);
		var tenants = new TenantAccessService(db);
		return (db, new(db, resolver, tenants, links), new(db, resolver, tenants), new(db, resolver, tenants));
	}

	private async Task<(int Users, int Links)> CountsAsync()
	{
		await using var db = Fresh();
		return (await db.OrganizationUsers.IgnoreQueryFilters().CountAsync(), await db.OrganizationUserIdentities.IgnoreQueryFilters().CountAsync());
	}

	[Fact]
	public async Task UnlinkedGoogleCaller_UpsertId0_CreatesOrganization_UserAndLink_CallerIsOnlyMember()
	{
		var (before, _) = await CountsAsync();
		var created = await Wired().Orgs.UpsertOrganization(Org("Mine"), GoogleCall());

		var (users, links) = await CountsAsync();
		Equal(before + 1, users);
		Equal(1, links);
		await using var db = Fresh();
		var user = await db.OrganizationUsers.Include(u => u.Organizations).SingleAsync(u => u.Email == "g@example.com");
		Equal(created.Id, Single(user.Organizations).Id);
		NotEqual("110248495921238986420", user.UserId.ToString());
		// the caller can now read it and only it
		var read = await Wired().Orgs.GetOrganization(new GetOrganizationRequest { Id = created.Id }, GoogleCall());
		Equal("Mine", read.Name);
		var mine = await Wired().Orgs.GetOrganizations(new MultipleOrganizationsRequest(), GoogleCall());
		Single(mine.Organizations);
	}

	[Fact]
	public async Task SecondUpsertId0_SameCaller_SecondOrganization_NoSecondUser()
	{
		var first = await Wired().Orgs.UpsertOrganization(Org("One"), GoogleCall());
		var second = await Wired().Orgs.UpsertOrganization(Org("Two"), GoogleCall());

		NotEqual(first.Id, second.Id);
		var (_, links) = await CountsAsync();
		Equal(1, links);
		await using var db = Fresh();
		var user = await db.OrganizationUsers.Include(u => u.Organizations).SingleAsync(u => u.Email == "g@example.com");
		Equal(2, user.Organizations.Count);
	}

	[Fact]
	public async Task LinkedCaller_ReadsAndChangesOwnOrganization_NotAnotherTenants()
	{
		var mine = await Wired().Orgs.UpsertOrganization(Org("Mine"), GoogleCall());
		var updated = await Wired().Orgs.UpsertOrganization(Org("Renamed", mine.Id), GoogleCall());
		Equal("Renamed", updated.Name);

		var denied = await ThrowsAsync<RpcException>(() => Wired().Orgs.GetOrganization(new GetOrganizationRequest { Id = OrgB }, GoogleCall()));
		Equal(StatusCode.PermissionDenied, denied.StatusCode);
		var missing = await ThrowsAsync<RpcException>(() => Wired().Orgs.GetOrganization(new GetOrganizationRequest { Id = 9999 }, GoogleCall()));
		Equal(StatusCode.NotFound, missing.StatusCode);
	}

	[Fact]
	public async Task UnlinkedCaller_OtherRpcs_PermissionDenied_AndNoRowsCreated()
	{
		var before = await CountsAsync();
		var calls = new List<Func<Task>>
		{
			() => Wired().Orgs.GetOrganization(new GetOrganizationRequest { Id = OrgA }, GoogleCall()),
			() => Wired().Orgs.GetOrganizations(new MultipleOrganizationsRequest(), GoogleCall()),
			() => Wired().Orgs.DisableOrganization(new DisableOrganizationRequest { Id = OrgA }, GoogleCall()),
			() => Wired().Orgs.EnableOrganization(new EnableOrganizationRequest { Id = OrgA }, GoogleCall()),
			() => Wired().Clients.GetClient(new ClientRequest { Id = ClientA }, GoogleCall()),
			() => Wired().Clients.GetManyClients(new ManyClientsRequest { Type = ClientType.Api }, GoogleCall()),
			() => Wired().Users.GetOrganizationUsers(new GetOrganizationUsersRequest { OrganizationId = OrgA }, GoogleCall()),
		};
		foreach (var call in calls)
		{
			var ex = await ThrowsAsync<RpcException>(call);
			Equal(StatusCode.PermissionDenied, ex.StatusCode);
			Equal("Caller identity is not recognized.", ex.Status.Detail);
		}

		Equal(before, await CountsAsync());
	}

	[Fact]
	public async Task UnlinkedCaller_UpsertNonZeroId_PermissionDenied_NothingCreated()
	{
		var before = await CountsAsync();
		var ex = await ThrowsAsync<RpcException>(() => Wired().Orgs.UpsertOrganization(Org("x", OrgA), GoogleCall()));

		Equal(StatusCode.PermissionDenied, ex.StatusCode);
		Equal(before, await CountsAsync());
	}

	[Fact]
	public async Task EmailOfExistingMember_DoesNotLinkOrGrantTheirOrganizations()
	{
		// UserA's stored email is "{guid}@example.com". A Google token claiming exactly that email is a new, empty user.
		var claimedEmail = $"{TenantTestKit.UserA}@example.com";
		var created = await Wired().Orgs.UpsertOrganization(Org("Attacker"), GoogleCall(sub: "999", email: claimedEmail));

		var ex = await ThrowsAsync<RpcException>(() => Wired().Orgs.GetOrganization(new GetOrganizationRequest { Id = OrgA }, GoogleCall(sub: "999", email: claimedEmail)));
		Equal(StatusCode.PermissionDenied, ex.StatusCode);
		var mine = await Wired().Orgs.GetOrganizations(new MultipleOrganizationsRequest(), GoogleCall(sub: "999", email: claimedEmail));
		Equal(created.Id, Single(mine.Organizations).Id);
	}

	[Fact]
	public async Task MachineToken_UpsertId0_PermissionDenied_NothingCreated()
	{
		var before = await CountsAsync();
		var machine = TestServerCallContext.CreateFor(new ClaimsPrincipal(new ClaimsIdentity(
			[new Claim("sub", "abc@clients"), new Claim("iss", "https://accounts.google.com"), new Claim("gty", "client-credentials")], "Test")));
		var ex = await ThrowsAsync<RpcException>(() => Wired().Orgs.UpsertOrganization(Org("m"), machine));

		Equal(StatusCode.PermissionDenied, ex.StatusCode);
		Equal(before, await CountsAsync());
	}
}
