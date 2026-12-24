using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MicroZen.Api.Migrations
{
	/// <inheritdoc />
	public partial class AddOrganizationUserUniqueUserId : Migration
	{
		/// <inheritdoc />
		protected override void Up(MigrationBuilder migrationBuilder)
		{
			migrationBuilder.CreateIndex(
				name: "IX_OrganizationUsers_UserId",
				table: "OrganizationUsers",
				column: "UserId",
				unique: true,
				filter: "\"DeletedOn\" IS NULL");
		}

		/// <inheritdoc />
		protected override void Down(MigrationBuilder migrationBuilder)
		{
			migrationBuilder.DropIndex(
				name: "IX_OrganizationUsers_UserId",
				table: "OrganizationUsers");
		}
	}
}
