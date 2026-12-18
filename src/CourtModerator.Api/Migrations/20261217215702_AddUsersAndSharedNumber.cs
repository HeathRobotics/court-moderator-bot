using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CourtModerator.Api.Migrations;

/// <inheritdoc />
public partial class _20261217215702_AddUsersAndSharedNumber : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Parties_CaseId",
            table: "Parties");

        migrationBuilder.DropIndex(
            name: "IX_CaseNumbers_TwilioNumberE164",
            table: "CaseNumbers");

        migrationBuilder.AddColumn<Guid>(
            name: "UserId",
            table: "Parties",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RoutedBy",
            table: "Messages",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "CreatedByUserId",
            table: "Cases",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ShortId",
            table: "Cases",
            type: "nvarchar(4)",
            maxLength: 4,
            nullable: false,
            defaultValue: "");

        migrationBuilder.CreateTable(
            name: "ConsentRecords",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Method = table.Column<string>(type: "nvarchar(max)", nullable: false),
                ConsentTextVersion = table.Column<string>(type: "nvarchar(max)", nullable: false),
                At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                ClientIp = table.Column<string>(type: "nvarchar(max)", nullable: true),
                UserAgent = table.Column<string>(type: "nvarchar(max)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ConsentRecords", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "InvitationCodes",
            columns: table => new
            {
                Code = table.Column<string>(type: "nvarchar(450)", nullable: false),
                Note = table.Column<string>(type: "nvarchar(max)", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UsedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                UsedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InvitationCodes", x => x.Code);
            });

        migrationBuilder.CreateTable(
            name: "JoinCodes",
            columns: table => new
            {
                Code = table.Column<string>(type: "nvarchar(450)", nullable: false),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                RevokedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                UsedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_JoinCodes", x => x.Code);
            });

        migrationBuilder.CreateTable(
            name: "OtpChallenges",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                PhoneE164 = table.Column<string>(type: "nvarchar(450)", nullable: false),
                CodeHash = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Purpose = table.Column<string>(type: "nvarchar(max)", nullable: false),
                SignupJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                FailedAttempts = table.Column<int>(type: "int", nullable: false),
                ConsumedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                ClientIp = table.Column<string>(type: "nvarchar(max)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OtpChallenges", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "PendingRoutings",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Body = table.Column<string>(type: "nvarchar(max)", nullable: false),
                MessageSid = table.Column<string>(type: "nvarchar(max)", nullable: false),
                FromE164 = table.Column<string>(type: "nvarchar(max)", nullable: false),
                ToE164 = table.Column<string>(type: "nvarchar(max)", nullable: false),
                ReceivedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                OptionCaseIdsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Reasked = table.Column<bool>(type: "bit", nullable: false),
                ResolvedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                Resolution = table.Column<string>(type: "nvarchar(max)", nullable: true),
                RoutedCaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PendingRoutings", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "RoutingLog",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                EventType = table.Column<string>(type: "nvarchar(max)", nullable: false),
                PayloadJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RoutingLog", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "UnknownSenderReplies",
            columns: table => new
            {
                PhoneE164 = table.Column<string>(type: "nvarchar(450)", nullable: false),
                LastRepliedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UnknownSenderReplies", x => x.PhoneE164);
            });

        migrationBuilder.CreateTable(
            name: "Users",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                PhoneE164 = table.Column<string>(type: "nvarchar(450)", nullable: false),
                DisplayName = table.Column<string>(type: "nvarchar(max)", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Users", x => x.Id);
            });

        // Backfill existing data (SQL Server). Runs before the unique indexes are created so the
        // placeholder ShortId default ("") never collides.
        migrationBuilder.Sql(@"
INSERT INTO [Users] ([Id], [PhoneE164], [DisplayName], [CreatedAt])
SELECT NEWID(), p.[PhoneE164], MIN(p.[DisplayName]), SYSUTCDATETIME()
FROM [Parties] p
GROUP BY p.[PhoneE164];");

        migrationBuilder.Sql(@"
UPDATE p SET p.[UserId] = u.[Id]
FROM [Parties] p
JOIN [Users] u ON u.[PhoneE164] = p.[PhoneE164];");

        migrationBuilder.Sql(@"
WITH numbered AS (
    SELECT [Id], ROW_NUMBER() OVER (ORDER BY [CreatedAt], [Id]) AS rn
    FROM [Cases]
)
UPDATE c SET c.[ShortId] = CAST(1000 + n.rn AS nvarchar(4))
FROM [Cases] c
JOIN numbered n ON n.[Id] = c.[Id];");

        migrationBuilder.CreateIndex(
            name: "IX_Parties_CaseId_UserId",
            table: "Parties",
            columns: new[] { "CaseId", "UserId" },
            unique: true,
            filter: "[UserId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Parties_UserId",
            table: "Parties",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_Cases_ShortId",
            table: "Cases",
            column: "ShortId",
            unique: true,
            filter: "[Status] <> 'Closed'");

        migrationBuilder.CreateIndex(
            name: "IX_CaseNumbers_TwilioNumberE164",
            table: "CaseNumbers",
            column: "TwilioNumberE164");

        migrationBuilder.CreateIndex(
            name: "IX_OtpChallenges_PhoneE164_CreatedAt",
            table: "OtpChallenges",
            columns: new[] { "PhoneE164", "CreatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_RoutingLog_UserId",
            table: "RoutingLog",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_Users_PhoneE164",
            table: "Users",
            column: "PhoneE164",
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_Parties_Users_UserId",
            table: "Parties",
            column: "UserId",
            principalTable: "Users",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_Parties_Users_UserId",
            table: "Parties");

        migrationBuilder.DropTable(
            name: "ConsentRecords");

        migrationBuilder.DropTable(
            name: "InvitationCodes");

        migrationBuilder.DropTable(
            name: "JoinCodes");

        migrationBuilder.DropTable(
            name: "OtpChallenges");

        migrationBuilder.DropTable(
            name: "PendingRoutings");

        migrationBuilder.DropTable(
            name: "RoutingLog");

        migrationBuilder.DropTable(
            name: "UnknownSenderReplies");

        migrationBuilder.DropTable(
            name: "Users");

        migrationBuilder.DropIndex(
            name: "IX_Parties_CaseId_UserId",
            table: "Parties");

        migrationBuilder.DropIndex(
            name: "IX_Parties_UserId",
            table: "Parties");

        migrationBuilder.DropIndex(
            name: "IX_Cases_ShortId",
            table: "Cases");

        migrationBuilder.DropIndex(
            name: "IX_CaseNumbers_TwilioNumberE164",
            table: "CaseNumbers");

        migrationBuilder.DropColumn(
            name: "UserId",
            table: "Parties");

        migrationBuilder.DropColumn(
            name: "RoutedBy",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "CreatedByUserId",
            table: "Cases");

        migrationBuilder.DropColumn(
            name: "ShortId",
            table: "Cases");

        migrationBuilder.CreateIndex(
            name: "IX_Parties_CaseId",
            table: "Parties",
            column: "CaseId");

        migrationBuilder.CreateIndex(
            name: "IX_CaseNumbers_TwilioNumberE164",
            table: "CaseNumbers",
            column: "TwilioNumberE164",
            unique: true);
    }
}
