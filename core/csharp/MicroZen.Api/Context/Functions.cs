using Microsoft.EntityFrameworkCore;
using MicroZen.Api.Entities.AuthCredentials;
using MicroZen.Api.Entities;
using MicroZen.Grpc.V1;

namespace MicroZen.Api.Context;

/// <summary>
/// Various helper and extension functions for the MicroZen Context.
/// </summary>
public static class Functions
{
	/// <summary>
	/// Migrate the database on app start.
	/// </summary>
	/// <param name="app">The <see cref="WebApplication"/></param>
	/// <returns></returns>
	public static void MigrateAndSeedDevDataOnStart(this WebApplication app)
	{
		using var scope = app.Services.CreateScope();
		var services = scope.ServiceProvider;

		var microZenContext = services.GetRequiredService<MicroZenContext>();
		// Migrations only apply to a relational provider. The integration tests host the
		// real pipeline on the EF Core InMemory provider, which does not support migrations.
		if (microZenContext.Database.IsRelational() && microZenContext.Database.GetPendingMigrations().Any())
			microZenContext.Database.Migrate();
		if (!app.Environment.IsDevelopment() || !app.Configuration.GetValue<bool>("SeedDevData")) return;
		if (microZenContext.Organizations.Any()) return;
		microZenContext.Add(
			new Organization()
			{
				Id = 1,
				Name = "MicroZen",
				Description = "The Zen of Microservices",
				AvatarUrl = "https://avatars.githubusercontent.com/u/165988785?s=400&u=5333fc798b08bfc8cf625c3c8ffdd81f95709f7a&v=4",
				WebsiteUrl = "https://micro-zen.com/",
				Clients = [
					new Client()
					{
						Id = 1,
						Name = "MicroZen API",
						Type = ClientType.Api,
						Description = "The MicroZen API",
						GitRepoUrl = "https://github.com/MicroZenHub/MicroZen",
						GitRepoIconImageUrl = "https://github.githubassets.com/images/modules/logos_page/GitHub-Mark.png",
						OAuth2Credentials = [
							new OAuth2ClientCredentials()
							{
								Id = 1,
								OAuth2GrantType = GrantType.ClientCredentials,
								Environment = "Development",
								OAuth2ClientId = "1599cy12a19050a19459",
								OAuth2ClientSecret = "mcz_82d5fd9daf7a4bdeba989c50a7415e1f_aceff126",
								AllowedScopes = "scope1,scope2",
								RequirePkce = true,
								Provider = Provider.Aws,
								ClientId = 1
							}
						],
						APIKeys = [
							new ClientAPIKey()
							{
								Id = new Guid("0bbc9369-dc40-4952-baa5-6f1e6dde43cc"),
								ApiKey = "mcz_82d5fd9daf7a4bdeba989c50a7415e1f_aceff126",
								ClientId = 1,
								ExpiresOn = DateTime.UtcNow.AddHours(12)
							}
						]
					}
				],
			}
		);
		// Nothing creates memberships outside org creation, so seeded data is only visible to
		// the developer whose token `sub` is configured here (#79).
		var seedUserId = app.Configuration.GetValue<Guid?>("SeedDevData:UserId");
		if (seedUserId is { } userId && userId != Guid.Empty)
		{
			var organization = microZenContext.Organizations.Local.First();
			microZenContext.Add(new OrganizationUser()
			{
				UserId = userId,
				Email = "dev@micro-zen.com",
				Organizations = [organization],
			});
		}
		else
			app.Logger.LogWarning(
				"SeedDevData:UserId is not set: the seeded organization has no members and will be invisible to every caller. Set it to your token's sub claim.");
		microZenContext.SaveChanges();
	}
}
