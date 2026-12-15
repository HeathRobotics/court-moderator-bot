using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CourtModerator.Api.Migrations;

/// <inheritdoc />
public partial class _20261215024155_AddAuditFloor : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "AuditEntries",
            columns: table => new
            {
                Seq = table.Column<long>(type: "bigint", nullable: false),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                EventType = table.Column<string>(type: "nvarchar(max)", nullable: false),
                PayloadJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                PrevHash = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Hash = table.Column<string>(type: "nvarchar(max)", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AuditEntries", x => x.Seq);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AuditEntries_CaseId",
            table: "AuditEntries",
            column: "CaseId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AuditEntries");
    }
}
