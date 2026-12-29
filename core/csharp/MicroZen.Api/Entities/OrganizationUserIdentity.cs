using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MicroZen.Api.Entities.Shared;
using MicroZen.Grpc.V1;

namespace MicroZen.Api.Entities;

/// <summary>
/// Links one external identity (provider, issuer, subject) to an <see cref="OrganizationUser"/> (#154).
/// Used for providers whose <c>sub</c> is not a Guid (Auth0, Google).
/// </summary>
/// <remarks>
/// <see cref="Issuer"/> and <see cref="Subject"/> are plain text on purpose: encryption uses a random IV per
/// write, so an encrypted column cannot be found by equality. The table is never returned over gRPC.
/// </remarks>
[EntityTypeConfiguration(typeof(OrganizationUserIdentityConfig))]
public class OrganizationUserIdentity : BaseEntity<Empty>
{
	/// <summary>
	/// The unique identifier of the link.
	/// </summary>
	public int Id { get; set; }

	/// <summary>
	/// The <see cref="OrganizationUser.Id"/> this identity belongs to.
	/// </summary>
	public int OrganizationUserId { get; set; }

	/// <summary>
	/// The user this identity belongs to.
	/// </summary>
	public virtual OrganizationUser OrganizationUser { get; set; } = null!;

	/// <summary>
	/// The provider, taken from host configuration and never from a claim.
	/// </summary>
	public Provider Provider { get; set; }

	/// <summary>
	/// The validated <c>iss</c> claim, normalized.
	/// </summary>
	public required string Issuer { get; set; }

	/// <summary>
	/// The validated <c>sub</c> claim.
	/// </summary>
	public required string Subject { get; set; }

	/// <inheritdoc />
	public override Empty ToMessage() => new();
}

/// <inheritdoc />
public class OrganizationUserIdentityConfig : IEntityTypeConfiguration<OrganizationUserIdentity>
{
	/// <summary>The maximum length of <see cref="OrganizationUserIdentity.Issuer"/> and <see cref="OrganizationUserIdentity.Subject"/>.</summary>
	public const int MaxLength = 512;

	/// <inheritdoc />
	public void Configure(EntityTypeBuilder<OrganizationUserIdentity> builder)
	{
		builder.ToTable("OrganizationUserIdentities");
		builder.HasKey(i => i.Id);
		builder.Property(i => i.Provider).IsRequired();
		builder.Property(i => i.Issuer).IsRequired().HasMaxLength(MaxLength);
		builder.Property(i => i.Subject).IsRequired().HasMaxLength(MaxLength);
		// A link is meaningless without its user. No hard delete exists today; soft delete is the normal path.
		builder.HasOne(i => i.OrganizationUser)
			.WithMany()
			.HasForeignKey(i => i.OrganizationUserId)
			.IsRequired()
			.OnDelete(DeleteBehavior.Cascade);
		builder.HasIndex(i => i.OrganizationUserId);
		// One live link per external identity. A soft-deleted link frees the identity.
		builder.HasIndex(i => new { i.Provider, i.Issuer, i.Subject }).IsUnique().HasFilter("\"DeletedOn\" IS NULL");
	}
}
