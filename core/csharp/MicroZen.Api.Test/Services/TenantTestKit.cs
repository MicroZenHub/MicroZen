using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MicroZen.Api.Context;
using MicroZen.Api.Entities;
using MicroZen.Api.Security.Identity;
using MicroZen.Api.Security.Tenancy;
using MicroZen.Grpc.V1;

namespace MicroZen.Core.Api.Test.Services;

/// <summary>Returns a fixed caller, so unit tests need no HttpContext.</summary>
internal sealed class FakeCallerIdentityResolver(Guid? userId, string? email = null) : ICallerIdentityResolver
{
	public Task<CallerResolution> ResolveAsync(ServerCallContext call, CancellationToken ct = default) =>
		Task.FromResult(new CallerResolution(userId));
	public string? GetEmail(ServerCallContext call) => email;
}

/// <summary>
/// Seeds organizations and members and builds services wired to a fake caller (#79).
/// Service construction always goes through the real <see cref="TenantAccessService"/>:
/// there is no "allow all" switch.
/// </summary>
internal static class TenantTestKit
{
	/// <summary>The caller used by tests that are not about tenancy.</summary>
	public static readonly Guid DefaultUser = new("11111111-1111-1111-1111-111111111111");
	public static readonly Guid UserA = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
	public static readonly Guid UserB = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
	public static readonly Guid UserNobody = new("00000000-0000-0000-0000-000000000099");

	/// <summary>Adds the organization (if absent) and makes <paramref name="userId"/> a live member.</summary>
	public static async Task SeedMemberAsync(DbContextOptions<MicroZenContext> options, Guid userId, int organizationId, string? organizationName = null)
	{
		await using var db = new MicroZenContext(options);
		var organization = await db.Organizations.IgnoreQueryFilters().FirstOrDefaultAsync(o => o.Id == organizationId);
		if (organization is null)
		{
			organization = new Organization { Id = organizationId, Name = organizationName ?? $"Org {organizationId}" };
			db.Organizations.Add(organization);
		}
		var user = await db.OrganizationUsers.Include(u => u.Organizations).FirstOrDefaultAsync(u => u.UserId == userId);
		if (user is null)
		{
			user = new OrganizationUser { UserId = userId, FirstName = "First", LastName = "Last", Email = $"{userId}@example.com", Organizations = [] };
			db.OrganizationUsers.Add(user);
		}
		user.Organizations.Add(organization);
		await db.SaveChangesAsync();
	}

	/// <summary>Adds clients with the given ids to an organization.</summary>
	public static async Task SeedClientsAsync(DbContextOptions<MicroZenContext> options, int organizationId, params int[] clientIds)
	{
		await using var db = new MicroZenContext(options);
		foreach (var id in clientIds)
			db.Clients.Add(new Client { Id = id, Name = $"Client {id}", Type = ClientType.Api, Description = $"Client {id}", OrganizationId = organizationId });
		await db.SaveChangesAsync();
	}

	public static MicroZen.Api.Services.ClientsGrpcService ClientsService(MicroZenContext db, Guid? caller = null) =>
		new(db, new FakeCallerIdentityResolver(caller ?? DefaultUser), new TenantAccessService(db));

	public static MicroZen.Api.Services.OrganizationsService OrganizationsService(MicroZenContext db, Guid? caller = null, string? email = null) =>
		new(db, new FakeCallerIdentityResolver(caller ?? DefaultUser, email), new TenantAccessService(db), new IdentityLinkService(db, NullLogger<IdentityLinkService>.Instance));

	public static MicroZen.Api.Services.ClientApiKeysService ApiKeysService(MicroZenContext db, Guid? caller = null) =>
		new(db, new FakeCallerIdentityResolver(caller ?? DefaultUser), new TenantAccessService(db));

	public static MicroZen.Core.Api.Services.OrganizationUsersService OrganizationUsersService(MicroZenContext db, Guid? caller = null) =>
		new(db, new FakeCallerIdentityResolver(caller ?? DefaultUser), new TenantAccessService(db));

	/// <summary>A service whose caller has no Guid subject (machine token and similar).</summary>
	public static ICallerIdentityResolver Unmappable { get; } = new FakeCallerIdentityResolver(null);
}
