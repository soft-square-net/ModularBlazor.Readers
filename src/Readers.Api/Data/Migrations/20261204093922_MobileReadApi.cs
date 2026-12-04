using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.Readers.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class MobileReadApi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "archived",
                table: "documents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "blocks",
                table: "documents",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "concepts",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    concept_id = table.Column<int>(type: "integer", nullable: false),
                    labels = table.Column<string>(type: "jsonb", nullable: false),
                    related = table.Column<string>(type: "jsonb", nullable: false),
                    retired = table.Column<bool>(type: "boolean", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_concepts", x => new { x.tenant_id, x.concept_id });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "concepts");

            migrationBuilder.DropColumn(
                name: "archived",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "blocks",
                table: "documents");
        }
    }
}
