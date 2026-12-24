using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using MicroZen.Grpc.Entities;
using MicroZen.Grpc.V1;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Services.Tenancy;

/// <summary>
/// #79: one test per RPC proving a caller in org A cannot read or change org B's data, and
/// that the same caller still can for org A. By-id cross-tenant calls answer PermissionDenied; an id that
/// exists nowhere answers NotFound (#79 decision).
/// </summary>
public class CrossTenantDenialTests : TenantFixture
{
	private static readonly Guid UserA = TenantTestKit.UserA;

	private static async Task<StatusCode> CodeOf(Func<Task> act) => (await ThrowsAsync<RpcException>(act)).StatusCode;

	// ---- ClientsGrpcService ---------------------------------------------------------

	[Fact]
	public async Task GetClient_OtherOrg_PermissionDenied_OwnOrg_Succeeds()
	{
		// GIVEN a caller in org A WHEN reading org B's client THEN NotFound
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).GetClient(new ClientRequest { Id = ClientB }, Call)));
		// AND its own client reads back
		Equal(ClientA, (await Clients(UserA).GetClient(new ClientRequest { Id = ClientA }, Call)).Id);
	}

	[Fact]
	public async Task UpdateClient_OtherOrg_PermissionDenied_AndRowUnchanged()
	{
		// GIVEN an update aimed at org B's client, even with an org A organization id in the body
		var request = new ClientMessage { Id = ClientB, Name = "Hijacked", Type = ClientType.Api, Description = "x", OrganizationId = OrgA };

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).UpdateClient(request, Call)));

		// THEN org B's client is unchanged
		await using var db = Fresh();
		var b = await db.Clients.SingleAsync(c => c.Id == ClientB);
		Equal("Client 20", b.Name);
		Equal(OrgB, b.OrganizationId);
	}

	[Fact]
	public async Task UpdateClient_OwnOrg_Succeeds_StampsModifiedBy_AndCannotMoveOrg()
	{
		var request = new ClientMessage { Id = ClientA, Name = "Renamed", Type = ClientType.Api, Description = "d", OrganizationId = OrgB };

		await Clients(UserA).UpdateClient(request, Call);

		await using var db = Fresh();
		var a = await db.Clients.SingleAsync(c => c.Id == ClientA);
		Equal("Renamed", a.Name);
		Equal(UserA, a.ModifiedBy);
		Equal(OrgA, a.OrganizationId);
	}

	[Fact]
	public async Task DeleteClient_OtherOrg_PermissionDenied_AndRowUnchanged()
	{
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).DeleteClient(new DeleteClientRequest { Id = ClientB }, Call)));

		await using var db = Fresh();
		Null((await db.Clients.SingleAsync(c => c.Id == ClientB)).DeletedOn);
	}

	[Fact]
	public async Task DeleteClient_OwnOrg_Succeeds_StampsDeletedBy()
	{
		await Clients(UserA).DeleteClient(new DeleteClientRequest { Id = ClientA }, Call);

		await using var db = Fresh();
		var a = await db.Clients.IgnoreQueryFilters().SingleAsync(c => c.Id == ClientA);
		NotNull(a.DeletedOn);
		Equal(UserA, a.DeletedBy);
	}

	[Fact]
	public async Task AuthorizeClients_OtherOrgsClient_PermissionDenied_AndAllowListUnchanged()
	{
		// GIVEN org A trying to edit org B's client allow-list with org A's credential
		var request = new AuthorizeClientsRequest { Id = ClientB };
		request.AuthorizedClients.Add(new AuthorizedClient { Id = CredA, Type = CredentialsType.Oauth2 });

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).AuthorizeClients(request, Call)));

		await using var db = Fresh();
		Empty((await db.Clients.Include(c => c.AllowedClientOAuth2Credentials).SingleAsync(c => c.Id == ClientB)).AllowedClientOAuth2Credentials);
	}

	[Fact]
	public async Task AuthorizeClients_CredentialOfOtherOrg_PermissionDenied_AndAllowListUnchanged()
	{
		// GIVEN org A's client trying to allow-list org B's credential (would leak B's secret)
		var request = new AuthorizeClientsRequest { Id = ClientA };
		request.AuthorizedClients.Add(new AuthorizedClient { Id = CredB, Type = CredentialsType.Oauth2 });

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).AuthorizeClients(request, Call)));

		await using var db = Fresh();
		Empty((await db.Clients.Include(c => c.AllowedClientOAuth2Credentials).SingleAsync(c => c.Id == ClientA)).AllowedClientOAuth2Credentials);
	}

	[Fact]
	public async Task AuthorizeClients_OwnCredential_Succeeds()
	{
		var request = new AuthorizeClientsRequest { Id = ClientA };
		request.AuthorizedClients.Add(new AuthorizedClient { Id = CredA, Type = CredentialsType.Oauth2 });

		var response = await Clients(UserA).AuthorizeClients(request, Call);

		Single(response.AuthorizedClients);
		await using var db = Fresh();
		Single((await db.Clients.Include(c => c.AllowedClientOAuth2Credentials).SingleAsync(c => c.Id == ClientA)).AllowedClientOAuth2Credentials);
	}

	[Fact]
	public async Task DisallowClients_OtherOrg_PermissionDenied_AndAllowListUnchanged()
	{
		// GIVEN org B's client allows its own credential
		await using (var seed = Fresh())
		{
			var b = await seed.Clients.Include(c => c.AllowedClientOAuth2Credentials).SingleAsync(c => c.Id == ClientB);
			b.AllowedClientOAuth2Credentials.Add(await seed.OAuth2ClientCredentials.SingleAsync(c => c.Id == CredB));
			await seed.SaveChangesAsync();
		}
		var request = new DisallowClientsRequest { Id = ClientB };
		request.DisallowedClients.Add(new AuthorizedClient { Id = CredB, Type = CredentialsType.Oauth2 });

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).DisallowClients(request, Call)));

		await using var db = Fresh();
		Single((await db.Clients.Include(c => c.AllowedClientOAuth2Credentials).SingleAsync(c => c.Id == ClientB)).AllowedClientOAuth2Credentials);
	}

	[Theory]
	[InlineData(OrgB)]
	[InlineData(0)]
	[InlineData(9999)]
	public async Task CreateClient_OrgCallerIsNotIn_PermissionDenied_AndNothingInserted(int organizationId)
	{
		var request = new ClientMessage { Name = "New", Type = ClientType.Api, Description = "d", OrganizationId = organizationId };

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).CreateClient(request, Call)));

		await using var db = Fresh();
		Equal(2, await db.Clients.CountAsync());
	}

	[Fact]
	public async Task CreateClient_OwnOrg_Succeeds_StampsAuditColumns()
	{
		var request = new ClientMessage { Name = "New", Type = ClientType.Api, Description = "d", OrganizationId = OrgA };

		var created = await Clients(UserA).CreateClient(request, Call);

		await using var db = Fresh();
		var row = await db.Clients.SingleAsync(c => c.Id == created.Id);
		Equal(UserA, row.CreatedBy);
		Equal(UserA, row.ModifiedBy);
	}

	[Fact]
	public async Task GetManyClients_ReturnsOnlyOwnOrg_WithTotalAndPagingOverOwnOrgOnly()
	{
		// GIVEN 12 clients in org A (plus A's seeded one) and org B's clients, all named alike
		await using (var seed = Fresh())
		{
			for (var i = 0; i < 12; i++)
			{
				seed.Clients.Add(new MicroZen.Api.Entities.Client { Name = $"Shared {i:D2}", Type = ClientType.Api, Description = "d", OrganizationId = OrgA });
				seed.Clients.Add(new MicroZen.Api.Entities.Client { Name = $"Shared {i:D2}", Type = ClientType.Api, Description = "d", OrganizationId = OrgB });
			}
			await seed.SaveChangesAsync();
		}

		// WHEN org A pages through the list
		var page1 = await Clients(UserA).GetManyClients(new ManyClientsRequest { Type = ClientType.Api, Page = 1, Skip = 10 }, Call);
		var page2 = await Clients(UserA).GetManyClients(new ManyClientsRequest { Type = ClientType.Api, Page = 2, Skip = 10 }, Call);

		// THEN Total counts only A (13), page 1 is full with a next page, page 2 has the last 3, no next page
		Equal(13, page1.Total);
		Equal(10, page1.Clients.Count);
		NotEmpty(page1.NextUrl);
		Equal(3, page2.Clients.Count);
		True(string.IsNullOrEmpty(page2.NextUrl));
		All(page1.Clients.Concat(page2.Clients), c => Equal(OrgA, c.OrganizationId));
	}

	[Fact]
	public async Task GetManyClients_SearchDoesNotSurfaceOtherOrgsClients()
	{
		var response = await Clients(UserA).GetManyClients(new ManyClientsRequest { Type = ClientType.Api, SearchTerm = "Client 20" }, Call);

		Empty(response.Clients);
		Equal(0, response.Total);
	}

	// ---- OrganizationsService -------------------------------------------------------

	[Fact]
	public async Task GetOrganization_OtherOrg_PermissionDenied_OwnOrg_Succeeds()
	{
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Orgs(UserA).GetOrganization(new GetOrganizationRequest { Id = OrgB }, Call)));
		Equal(OrgA, (await Orgs(UserA).GetOrganization(new GetOrganizationRequest { Id = OrgA }, Call)).Id);
	}

	[Theory]
	[InlineData("")]
	[InlineData("org")]
	[InlineData("Org B")]
	public async Task GetOrganizations_ReturnsOnlyOwnOrg_WithAndWithoutSearch(string term)
	{
		var request = new MultipleOrganizationsRequest();
		if (term.Length > 0) request.SearchTerm = term;

		var response = await Orgs(UserA).GetOrganizations(request, Call);

		if (term == "Org B") Empty(response.Organizations);
		else Equal(OrgA, Single(response.Organizations).Id);
	}

	[Fact]
	public async Task UpsertOrganization_OtherOrgsId_PermissionDenied_AndOrgUnchanged()
	{
		var request = new OrganizationMessage { Id = OrgB, Name = "Hijacked" };

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Orgs(UserA).UpsertOrganization(request, Call)));

		await using var db = Fresh();
		Equal("Org B", (await db.Organizations.SingleAsync(o => o.Id == OrgB)).Name);
		Equal(2, await db.Organizations.CountAsync());
	}

	[Fact]
	public async Task UpsertOrganization_OwnOrg_Updates_StampsModifiedBy()
	{
		await Orgs(UserA).UpsertOrganization(new OrganizationMessage { Id = OrgA, Name = "Renamed A" }, Call);

		await using var db = Fresh();
		var a = await db.Organizations.SingleAsync(o => o.Id == OrgA);
		Equal("Renamed A", a.Name);
		Equal(UserA, a.ModifiedBy);
	}

	[Fact]
	public async Task UpsertOrganization_NonExistentNonZeroId_NotFound_AndNothingCreated()
	{
		// documents the behavior change: an unknown id no longer silently creates an org (Q6)
		Equal(StatusCode.NotFound, await CodeOf(() => Orgs(UserA).UpsertOrganization(new OrganizationMessage { Id = 12345, Name = "Ghost" }, Call)));

		await using var db = Fresh();
		Equal(2, await db.Organizations.CountAsync());
	}

	[Fact]
	public async Task DisableOrganization_OtherOrg_PermissionDenied_AndOrgUnchanged()
	{
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Orgs(UserA).DisableOrganization(new DisableOrganizationRequest { Id = OrgB }, Call)));

		await using var db = Fresh();
		Null((await db.Organizations.SingleAsync(o => o.Id == OrgB)).DeletedOn);
	}

	[Fact]
	public async Task DisableOrganization_OwnOrg_Succeeds_StampsDeletedBy()
	{
		await Orgs(UserA).DisableOrganization(new DisableOrganizationRequest { Id = OrgA }, Call);

		await using var db = Fresh();
		var a = await db.Organizations.IgnoreQueryFilters().SingleAsync(o => o.Id == OrgA);
		NotNull(a.DeletedOn);
		Equal(UserA, a.DeletedBy);
	}

	[Fact]
	public async Task EnableOrganization_OtherOrgSoftDeleted_PermissionDenied_AndStaysDeleted()
	{
		await SoftDeleteOrgAsync(OrgB);

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Orgs(UserA).EnableOrganization(new EnableOrganizationRequest { Id = OrgB }, Call)));

		await using var db = Fresh();
		NotNull((await db.Organizations.IgnoreQueryFilters().SingleAsync(o => o.Id == OrgB)).DeletedOn);
	}

	[Fact]
	public async Task EnableOrganization_OwnSoftDeletedOrg_Succeeds_AndRestoresAccess()
	{
		// GIVEN org A soft-deleted: its clients are hidden from its own member
		await SoftDeleteOrgAsync(OrgA);
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Clients(UserA).GetClient(new ClientRequest { Id = ClientA }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Users(UserA).GetOrganizationUsers(new GetOrganizationUsersRequest { OrganizationId = OrgA }, Call)));

		// WHEN the member re-enables it
		await Orgs(UserA).EnableOrganization(new EnableOrganizationRequest { Id = OrgA }, Call);

		// THEN access is back
		Equal(ClientA, (await Clients(UserA).GetClient(new ClientRequest { Id = ClientA }, Call)).Id);
	}

	[Fact]
	public async Task EnableOrganization_BySoftDeletedMember_PermissionDenied()
	{
		// GIVEN org A is soft-deleted and so is its only member row
		await SoftDeleteOrgAsync(OrgA);
		await using (var seed = Fresh())
		{
			(await seed.OrganizationUsers.SingleAsync(u => u.UserId == UserA)).DeletedOn = DateTime.UtcNow;
			await seed.SaveChangesAsync();
		}

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Orgs(UserA).EnableOrganization(new EnableOrganizationRequest { Id = OrgA }, Call)));

		await using var db = Fresh();
		NotNull((await db.Organizations.IgnoreQueryFilters().SingleAsync(o => o.Id == OrgA)).DeletedOn);
	}

	private async Task SoftDeleteOrgAsync(int orgId)
	{
		await using var db = Fresh();
		(await db.Organizations.SingleAsync(o => o.Id == orgId)).DeletedOn = DateTime.UtcNow;
		await db.SaveChangesAsync();
	}

	[Fact]
	public async Task ByIdCalls_OnIdsThatExistNowhere_AreNotFound()
	{
		Equal(StatusCode.NotFound, await CodeOf(() => Clients(UserA).GetClient(new ClientRequest { Id = 9999 }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Clients(UserA).UpdateClient(new ClientMessage { Id = 9999, Name = "x", Type = ClientType.Api, Description = "d" }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Clients(UserA).DeleteClient(new DeleteClientRequest { Id = 9999 }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Clients(UserA).DisallowClients(new DisallowClientsRequest { Id = 9999 }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Orgs(UserA).GetOrganization(new GetOrganizationRequest { Id = 9999 }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Orgs(UserA).DisableOrganization(new DisableOrganizationRequest { Id = 9999 }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Orgs(UserA).EnableOrganization(new EnableOrganizationRequest { Id = 9999 }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Users(UserA).GetOrganizationUsers(new GetOrganizationUsersRequest { OrganizationId = 9999 }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Keys(UserA).UpdateClientApiKey(new UpdateClientApiKeyRequest { ApiKey = "nope" }, Call)));
		Equal(StatusCode.NotFound, await CodeOf(() => Keys(UserA).DisableClientApiKey(new DisableClientApiKeyRequest { ApiKey = "nope" }, Call)));
		var allow = new AuthorizeClientsRequest { Id = ClientA };
		allow.AuthorizedClients.Add(new AuthorizedClient { Id = 9999, Type = CredentialsType.Oauth2 });
		Equal(StatusCode.NotFound, await CodeOf(() => Clients(UserA).AuthorizeClients(allow, Call)));
	}

	// ---- OrganizationUsersService ---------------------------------------------------

	[Fact]
	public async Task GetOrganizationUsers_OtherOrg_PermissionDenied_OwnOrg_ReturnsOwnMembersOnly()
	{
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Users(UserA).GetOrganizationUsers(new GetOrganizationUsersRequest { OrganizationId = OrgB }, Call)));

		var own = await Users(UserA).GetOrganizationUsers(new GetOrganizationUsersRequest { OrganizationId = OrgA }, Call);
		Equal(UserA.ToString(), Single(own.Users).UserId);
	}

	// ---- ClientApiKeysService -------------------------------------------------------

	[Fact]
	public async Task RequestClientApiKey_ClientOfOtherOrg_PermissionDenied_AndNoKeyCreated()
	{
		var request = new RequestClientApiKeyRequest { ClientId = ClientB, ExpiresOn = DateTime.UtcNow.AddDays(1).ToTimestamp() };

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Keys(UserA).RequestClientApiKey(request, Call)));

		await using var db = Fresh();
		Equal(2, await db.ClientAPIKeys.CountAsync());
	}

	[Fact]
	public async Task RequestClientApiKey_OwnClient_Succeeds_StampsAuditColumns()
	{
		var request = new RequestClientApiKeyRequest { ClientId = ClientA, ExpiresOn = DateTime.UtcNow.AddDays(1).ToTimestamp() };

		var response = await Keys(UserA).RequestClientApiKey(request, Call);

		await using var db = Fresh();
		var key = await db.ClientAPIKeys.SingleAsync(k => k.ApiKey == response.ApiKey);
		Equal(UserA, key.CreatedBy);
		Equal(UserA, key.ModifiedBy);
	}

	[Fact]
	public async Task RequestClientApiKey_NonExistentClient_NotFound()
	{
		var request = new RequestClientApiKeyRequest { ClientId = 9999, ExpiresOn = DateTime.UtcNow.AddDays(1).ToTimestamp() };

		Equal(StatusCode.NotFound, await CodeOf(() => Keys(UserA).RequestClientApiKey(request, Call)));
	}

	[Fact]
	public async Task UpdateClientApiKey_OtherOrgsKey_PermissionDenied_AndKeyUnchanged()
	{
		var request = new UpdateClientApiKeyRequest { ApiKey = KeyB, ExpiresOn = DateTime.UtcNow.AddDays(5).ToTimestamp() };

		Equal(StatusCode.PermissionDenied, await CodeOf(() => Keys(UserA).UpdateClientApiKey(request, Call)));

		await using var db = Fresh();
		Null((await db.ClientAPIKeys.SingleAsync(k => k.ApiKey == KeyB)).ExpiresOn);
	}

	[Fact]
	public async Task UpdateClientApiKey_OwnKey_Succeeds_StampsModifiedBy()
	{
		await Keys(UserA).UpdateClientApiKey(new UpdateClientApiKeyRequest { ApiKey = KeyA, ExpiresOn = DateTime.UtcNow.AddDays(5).ToTimestamp() }, Call);

		await using var db = Fresh();
		Equal(UserA, (await db.ClientAPIKeys.SingleAsync(k => k.ApiKey == KeyA)).ModifiedBy);
	}

	[Fact]
	public async Task DisableClientApiKey_OtherOrgsKey_PermissionDenied_AndKeyStillValid()
	{
		Equal(StatusCode.PermissionDenied, await CodeOf(() => Keys(UserA).DisableClientApiKey(new DisableClientApiKeyRequest { ApiKey = KeyB }, Call)));

		await using var db = Fresh();
		Null((await db.ClientAPIKeys.SingleAsync(k => k.ApiKey == KeyB)).DeletedOn);
	}

	[Fact]
	public async Task DisableClientApiKey_OwnKey_Succeeds_StampsDeletedBy()
	{
		await Keys(UserA).DisableClientApiKey(new DisableClientApiKeyRequest { ApiKey = KeyA }, Call);

		await using var db = Fresh();
		var key = await db.ClientAPIKeys.IgnoreQueryFilters().SingleAsync(k => k.ApiKey == KeyA);
		NotNull(key.DeletedOn);
		Equal(UserA, key.DeletedBy);
	}
}
