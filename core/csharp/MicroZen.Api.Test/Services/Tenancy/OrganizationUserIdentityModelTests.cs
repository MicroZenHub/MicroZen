using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MicroZen.Api.Entities;
using MicroZen.Grpc.V1;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Services.Tenancy;

/// <summary>#154 PR 1: model shape of the identity link table (index, soft-delete filter, FK, columns).</summary>
public class OrganizationUserIdentityModelTests : TenantFixture
{
	private IEntityType Entity()
	{
		using var db = Fresh();
		return db.Model.FindEntityType(typeof(OrganizationUserIdentity))!;
	}

	private static OrganizationUserIdentity Link(int organizationUserId, string subject, string issuer = "https://tenant.example/", Provider provider = Provider.Auth0) =>
		new() { OrganizationUserId = organizationUserId, Provider = provider, Issuer = issuer, Subject = subject };

	private async Task<int> UserIdOf(Guid userId)
	{
		await using var db = Fresh();
		return await db.OrganizationUsers.Where(u => u.UserId == userId).Select(u => u.Id).SingleAsync();
	}

	[Fact]
	public void Table_IsNamed_OrganizationUserIdentities_AndExposedOnTheContext()
	{
		Equal("OrganizationUserIdentities", Entity().GetTableName());
		using var db = Fresh();
		NotNull(db.OrganizationUserIdentities);
	}

	[Fact]
	public void UniqueIndex_OverProviderIssuerSubject_FilteredToLiveRows()
	{
		var index = Single(Entity().GetIndexes(), i => i.IsUnique);
		Equal(["Provider", "Issuer", "Subject"], index.Properties.Select(p => p.Name).ToArray());
		Equal("\"DeletedOn\" IS NULL", index.GetFilter());
	}

	[Fact]
	public void ForeignKeyIndex_OverOrganizationUserId_IsNotUnique()
	{
		var index = Single(Entity().GetIndexes(), i => !i.IsUnique);
		Equal(["OrganizationUserId"], index.Properties.Select(p => p.Name).ToArray());
		Null(index.GetFilter());
	}

	[Fact]
	public void ForeignKey_ToOrganizationUser_IsRequired_AndCascades()
	{
		var fk = Single(Entity().GetForeignKeys());
		Equal(typeof(OrganizationUser), fk.PrincipalEntityType.ClrType);
		Equal(["OrganizationUserId"], fk.Properties.Select(p => p.Name).ToArray());
		True(fk.IsRequired);
		Equal(DeleteBehavior.Cascade, fk.DeleteBehavior);
	}

	[Fact]
	public void Columns_AreRequired_Width512_AndNotEncrypted()
	{
		var entity = Entity();
		foreach (var name in new[] { "Issuer", "Subject" })
		{
			var property = entity.FindProperty(name)!;
			False(property.IsNullable);
			Equal(512, property.GetMaxLength());
			// an encrypted column carries a value converter and a random IV, so it could not be found by equality
			Null(property.GetValueConverter());
		}
		Null(entity.FindProperty("Provider")!.GetValueConverter());
		Equal(typeof(Provider), entity.FindProperty("Provider")!.ClrType);
	}

	[Fact]
	public void KeyAndAuditColumns_Exist()
	{
		var entity = Entity();
		Equal(["Id"], entity.FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray());
		foreach (var name in new[] { "CreatedOn", "CreatedBy", "ModifiedOn", "ModifiedBy", "DeletedOn", "DeletedBy" })
			NotNull(entity.FindProperty(name));
	}

	[Fact]
	public void QueryFilter_IsRegistered()
	{
		NotEmpty(Entity().GetDeclaredQueryFilters());
	}

	[Fact]
	public async Task Filter_HidesSoftDeletedLink_ButKeepsLiveLink()
	{
		var ownerId = await UserIdOf(TenantTestKit.UserA);
		await using (var db = Fresh())
		{
			db.OrganizationUserIdentities.Add(Link(ownerId, "live"));
			db.OrganizationUserIdentities.Add(Link(ownerId, "gone"));
			await db.SaveChangesAsync();
			var gone = await db.OrganizationUserIdentities.SingleAsync(i => i.Subject == "gone");
			gone.DeletedOn = DateTime.UtcNow;
			await db.SaveChangesAsync();
		}

		await using var read = Fresh();
		Equal(["live"], await read.OrganizationUserIdentities.Select(i => i.Subject).ToListAsync());
		Equal(2, await read.OrganizationUserIdentities.IgnoreQueryFilters().CountAsync());
	}

	[Fact]
	public async Task Filter_HidesLinkOfSoftDeletedOwner()
	{
		var ownerId = await UserIdOf(TenantTestKit.UserA);
		await using (var db = Fresh())
		{
			db.OrganizationUserIdentities.Add(Link(ownerId, "owned-by-a"));
			db.OrganizationUserIdentities.Add(Link(await UserIdOf(TenantTestKit.UserB), "owned-by-b"));
			await db.SaveChangesAsync();
			var owner = await db.OrganizationUsers.SingleAsync(u => u.Id == ownerId);
			owner.DeletedOn = DateTime.UtcNow;
			await db.SaveChangesAsync();
		}

		await using var read = Fresh();
		Equal(["owned-by-b"], await read.OrganizationUserIdentities.Select(i => i.Subject).ToListAsync());
		// the link row itself is still live; only its owner is deleted
		Equal(2, await read.OrganizationUserIdentities.IgnoreQueryFilters().CountAsync(i => i.DeletedOn == null));
	}

	[Fact]
	public async Task Link_RoundTrips_AndKeepsIssuerAndSubjectCaseExactly()
	{
		var ownerId = await UserIdOf(TenantTestKit.UserA);
		await using (var db = Fresh())
		{
			db.OrganizationUserIdentities.Add(Link(ownerId, "auth0|AbC", "https://Tenant.example/", Provider.Auth0));
			await db.SaveChangesAsync();
		}

		await using var read = Fresh();
		var row = await read.OrganizationUserIdentities.Include(i => i.OrganizationUser).SingleAsync();
		Equal("auth0|AbC", row.Subject);
		Equal("https://Tenant.example/", row.Issuer);
		Equal(Provider.Auth0, row.Provider);
		Equal(TenantTestKit.UserA, row.OrganizationUser.UserId);
		Equal(new Google.Protobuf.WellKnownTypes.Empty(), row.ToMessage());
	}

	[Fact]
	public void NoFindAsync_OnTheIdentityTable_InApiSource()
	{
		// FindAsync resolves from the change tracker and skips global query filters, so it must never read this table
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "MicroZen.Api", "Entities")))
			dir = dir.Parent;
		NotNull(dir);
		var offenders = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "MicroZen.Api"), "*.cs", SearchOption.AllDirectories)
			.Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
			.Where(f => Regex.IsMatch(File.ReadAllText(f), @"(OrganizationUserIdentities|Set<OrganizationUserIdentity>\(\))\s*\.\s*Find(Async)?\s*\("))
			.ToList();
		Empty(offenders);
	}
}
