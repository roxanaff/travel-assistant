using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TravelAssistant.Migrations
{
    /// <inheritdoc />
    public partial class MoveItinerarySchedulesToSharedStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ItineraryItems_TripId",
                table: "ItineraryItems");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ItemSchedules_DurationWithoutEnd",
                table: "ItemSchedules");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ItemSchedules_DurationWithoutEnd",
                table: "ItemSchedules",
                sql: "\"DurationMinutes\" IS NULL OR ((\"DurationMinutes\" > 0 OR "
                    + "(\"DurationMinutes\" = 0 AND \"Kind\" = 'Event')) "
                    + "AND \"EndDate\" IS NULL AND \"EndTime\" IS NULL)");

            migrationBuilder.AddColumn<Guid>(
                name: "ItemCoreId",
                table: "ItineraryItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ScheduleId",
                table: "ItineraryItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "ItineraryItems"
                SET "ItemCoreId" = gen_random_uuid(), "ScheduleId" = gen_random_uuid();

                INSERT INTO "ItemCores" ("Id", "TripId", "Revision", "CreatedAtUtc")
                SELECT "ItemCoreId", "TripId", gen_random_uuid(), "CreatedAtUtc"
                FROM "ItineraryItems";

                INSERT INTO "ItemSchedules" (
                    "Id", "ItemCoreId", "Kind", "FixedSlot", "StartDate", "StartTime", "DurationMinutes", "Location")
                SELECT "ScheduleId", "ItemCoreId", 'Event', 'Primary', "Date", "StartTime", "DurationMinutes", "Location"
                FROM "ItineraryItems";
                """);

            migrationBuilder.DropColumn(
                name: "Date",
                table: "ItineraryItems");

            migrationBuilder.DropColumn(
                name: "DurationMinutes",
                table: "ItineraryItems");

            migrationBuilder.DropColumn(
                name: "Location",
                table: "ItineraryItems");

            migrationBuilder.DropColumn(
                name: "StartTime",
                table: "ItineraryItems");

            migrationBuilder.AlterColumn<Guid>(
                name: "ItemCoreId",
                table: "ItineraryItems",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "ScheduleId",
                table: "ItineraryItems",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ItineraryItems_ItemCoreId_ScheduleId",
                table: "ItineraryItems",
                columns: new[] { "ItemCoreId", "ScheduleId" });

            migrationBuilder.CreateIndex(
                name: "IX_ItineraryItems_TripId_ItemCoreId",
                table: "ItineraryItems",
                columns: new[] { "TripId", "ItemCoreId" });

            migrationBuilder.AddForeignKey(
                name: "FK_ItineraryItems_ItemCores_TripId_ItemCoreId",
                table: "ItineraryItems",
                columns: new[] { "TripId", "ItemCoreId" },
                principalTable: "ItemCores",
                principalColumns: new[] { "TripId", "Id" });

            migrationBuilder.AddForeignKey(
                name: "FK_ItineraryItems_ItemSchedules_ItemCoreId_ScheduleId",
                table: "ItineraryItems",
                columns: new[] { "ItemCoreId", "ScheduleId" },
                principalTable: "ItemSchedules",
                principalColumns: new[] { "ItemCoreId", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ItineraryItems_ItemCores_TripId_ItemCoreId",
                table: "ItineraryItems");

            migrationBuilder.DropForeignKey(
                name: "FK_ItineraryItems_ItemSchedules_ItemCoreId_ScheduleId",
                table: "ItineraryItems");

            migrationBuilder.DropIndex(
                name: "IX_ItineraryItems_ItemCoreId_ScheduleId",
                table: "ItineraryItems");

            migrationBuilder.DropIndex(
                name: "IX_ItineraryItems_TripId_ItemCoreId",
                table: "ItineraryItems");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ItemSchedules_DurationWithoutEnd",
                table: "ItemSchedules");

            migrationBuilder.AddColumn<DateOnly>(
                name: "Date",
                table: "ItineraryItems",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DurationMinutes",
                table: "ItineraryItems",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Location",
                table: "ItineraryItems",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "StartTime",
                table: "ItineraryItems",
                type: "time without time zone",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "ItineraryItems" AS activity
                SET "Date" = schedule."StartDate",
                    "StartTime" = schedule."StartTime",
                    "DurationMinutes" = schedule."DurationMinutes",
                    "Location" = schedule."Location"
                FROM "ItemSchedules" AS schedule
                WHERE schedule."Id" = activity."ScheduleId";

                DELETE FROM "ItemCores" AS core
                USING "ItineraryItems" AS activity
                WHERE core."Id" = activity."ItemCoreId";
                """);

            migrationBuilder.DropColumn(
                name: "ItemCoreId",
                table: "ItineraryItems");

            migrationBuilder.DropColumn(
                name: "ScheduleId",
                table: "ItineraryItems");

            migrationBuilder.CreateIndex(
                name: "IX_ItineraryItems_TripId",
                table: "ItineraryItems",
                column: "TripId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ItemSchedules_DurationWithoutEnd",
                table: "ItemSchedules",
                sql: "\"DurationMinutes\" IS NULL OR (\"DurationMinutes\" > 0 AND \"EndDate\" IS NULL AND \"EndTime\" IS NULL)");
        }
    }
}
