using System.Reflection;
using Microsoft.EntityFrameworkCore;
using MicroZen.Data.Security.Encryption.Utils;
using MicroZen.Api.Entities;
using MicroZen.Api.Entities.AuthCredentials;
using MicroZen.Data.Security.Encryption.Extensions;
using static MicroZen.Data.Context.Variables;

namespace MicroZen.Api.Context;

/// <inheritdoc />
public class MicroZenContext : DbContext
{
	/// <inheritdoc />
	public MicroZenContext() { }

	/// <inheritdoc />
	public MicroZenContext(DbContextOptions<MicroZenContext> options) : base(options) { }

	/// <summary>
	/// The Clients DbSet.
	/// </summary>
	public DbSet<Client> Clients => Set<Client>();

	/// <summary>
	/// The ClientAPIKeys DbSet.
	/// </summary>
	public DbSet<ClientAPIKey> ClientAPIKeys => Set<ClientAPIKey>();

	/// <summary>
	/// Represents the database set for OAuth2 client credentials.
	/// </summary>
	public DbSet<OAuth2ClientCredentials> OAuth2ClientCredentials => Set<OAuth2ClientCredentials>();

	/// <summary>
	/// The Organizations DbSet.
	/// </summary>
	public DbSet<Organization> Organizations => Set<Organization>();

	/// <summary>
	/// The OrganizationUsers DbSet.
	/// </summary>
	public DbSet<OrganizationUser> OrganizationUsers => Set<OrganizationUser>();

	/// <summary>
	/// The OrganizationUserIdentities DbSet (external identity links, #154).
	/// </summary>
	public DbSet<OrganizationUserIdentity> OrganizationUserIdentities => Set<OrganizationUserIdentity>();

	/// <inheritdoc />
	protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
	{
		if (optionsBuilder.IsConfigured)
			return;

		var config = Config();
		var connectionString = config.GetConnectionString(MicroZenContextName);
		optionsBuilder.UseNpgsql(connectionString);
	}

	/// <inheritdoc />
	protected override void OnModelCreating(ModelBuilder modelBuilder)
	{
		modelBuilder.UseEncryption(new EncryptionProvider(
			Config()[EncryptionProvider.EncryptionKeyVarName] ??
			throw new ArgumentNullException(EncryptionProvider.EncryptionKeyVarName, "Please initialize your encryption key.")));
		modelBuilder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());

		// Global soft-delete query filter: every BaseEntity<>-derived type carries a
		// nullable DeletedOn timestamp. Applied here, after ApplyConfigurationsFromAssembly,
		// so every read excludes soft-deleted rows by default and new read sites cannot
		// forget it. Admin paths that must see deleted rows (e.g. EnableOrganization undelete)
		// opt out with IgnoreQueryFilters(). Join tables and OAuth2ClientCredentials have no
		// DeletedOn and are intentionally left unfiltered. This is model configuration only,
		// not schema, so no migration is required.
		modelBuilder.Entity<Client>().HasQueryFilter(e => e.DeletedOn == null);
		modelBuilder.Entity<Organization>().HasQueryFilter(e => e.DeletedOn == null);
		modelBuilder.Entity<ClientAPIKey>().HasQueryFilter(e => e.DeletedOn == null);
		modelBuilder.Entity<OrganizationUser>().HasQueryFilter(e => e.DeletedOn == null);
		// A link also disappears with its owner, which keeps a link of a soft-deleted user from resolving
		// and stops EF warning that a required navigation has a filtered principal.
		modelBuilder.Entity<OrganizationUserIdentity>().HasQueryFilter(e => e.DeletedOn == null && e.OrganizationUser.DeletedOn == null);
	}

	private static IConfigurationRoot Config() =>
		new ConfigurationBuilder()
			.SetBasePath(Directory.GetCurrentDirectory())
			.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
			.AddJsonFile($"appsettings.{Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development"}.json", optional: true)
			.AddEnvironmentVariables()
			.Build();
}
