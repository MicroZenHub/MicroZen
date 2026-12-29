using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MicroZen.Api.Migrations
{
	/// <inheritdoc />
	public partial class AddOrganizationUserIdentities : Migration
	{
		/// <inheritdoc />
		protected override void Up(MigrationBuilder migrationBuilder)
		{
			migrationBuilder.CreateTable(
				name: "OrganizationUserIdentities",
				columns: table => new
				{
					Id = table.Column<int>(type: "integer", nullable: false)
						.Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
					OrganizationUserId = table.Column<int>(type: "integer", nullable: false),
					Provider = table.Column<int>(type: "integer", nullable: false),
					Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
					Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
					CreatedOn = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
					CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
					ModifiedOn = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
					ModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
					DeletedOn = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
					DeletedBy = table.Column<Guid>(type: "uuid", nullable: true)
				},
				constraints: table =>
				{
					table.PrimaryKey("PK_OrganizationUserIdentities", x => x.Id);
					table.ForeignKey(
						name: "FK_OrganizationUserIdentities_OrganizationUsers_OrganizationUs~",
						column: x => x.OrganizationUserId,
						principalTable: "OrganizationUsers",
						principalColumn: "Id",
						onDelete: ReferentialAction.Cascade);
				});

			migrationBuilder.CreateIndex(
				name: "IX_OrganizationUserIdentities_OrganizationUserId",
				table: "OrganizationUserIdentities",
				column: "OrganizationUserId");

			migrationBuilder.CreateIndex(
				name: "IX_OrganizationUserIdentities_Provider_Issuer_Subject",
				table: "OrganizationUserIdentities",
				columns: new[] { "Provider", "Issuer", "Subject" },
				unique: true,
				filter: "\"DeletedOn\" IS NULL");
		}

		/// <inheritdoc />
		protected override void Down(MigrationBuilder migrationBuilder)
		{
			migrationBuilder.DropTable(
				name: "OrganizationUserIdentities");
		}
	}
}
