using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.Readers.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class FormatStats : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "format_stats",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    category = table.Column<string>(type: "text", nullable: false),
                    device = table.Column<string>(type: "text", nullable: false),
                    format = table.Column<string>(type: "text", nullable: false),
                    impressions = table.Column<long>(type: "bigint", nullable: false),
                    completions = table.Column<long>(type: "bigint", nullable: false),
                    depth0 = table.Column<long>(type: "bigint", nullable: false),
                    depth1 = table.Column<long>(type: "bigint", nullable: false),
                    depth2 = table.Column<long>(type: "bigint", nullable: false),
                    depth3 = table.Column<long>(type: "bigint", nullable: false),
                    depth4 = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_format_stats", x => new { x.tenant_id, x.day, x.kind, x.category, x.device, x.format });
                });

            migrationBuilder.CreateIndex(
                name: "IX_format_stats_day",
                table: "format_stats",
                column: "day");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "format_stats");
        }
    }
}
