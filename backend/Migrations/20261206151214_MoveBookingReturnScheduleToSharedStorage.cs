using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TravelAssistant.Migrations
{
    /// <inheritdoc />
    public partial class MoveBookingReturnScheduleToSharedStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ReturnScheduleId",
                table: "Bookings",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "Bookings" SET "ReturnScheduleId" = gen_random_uuid()
                WHERE COALESCE("ReturnStartDate"::text, "ReturnStartTime"::text, "ReturnStartLocation",
                    "ReturnEndDate"::text, "ReturnEndTime"::text, "ReturnEndLocation") IS NOT NULL;

                INSERT INTO "ItemSchedules" (
                    "Id", "ItemCoreId", "Kind", "FixedSlot", "StartDate", "StartTime",
                    "StartLocation", "EndDate", "EndTime", "EndLocation")
                SELECT "ReturnScheduleId", "ItemCoreId", 'Journey', 'Return', "ReturnStartDate",
                    "ReturnStartTime", "ReturnStartLocation", "ReturnEndDate", "ReturnEndTime", "ReturnEndLocation"
                FROM "Bookings" WHERE "ReturnScheduleId" IS NOT NULL;
                """);

            migrationBuilder.DropColumn(
                name: "ReturnEndDate",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "ReturnEndLocation",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "ReturnEndTime",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "ReturnStartDate",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "ReturnStartLocation",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "ReturnStartTime",
                table: "Bookings");

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_ItemCoreId_ReturnScheduleId",
                table: "Bookings",
                columns: new[] { "ItemCoreId", "ReturnScheduleId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Bookings_ItemSchedules_ItemCoreId_ReturnScheduleId",
                table: "Bookings",
                columns: new[] { "ItemCoreId", "ReturnScheduleId" },
                principalTable: "ItemSchedules",
                principalColumns: new[] { "ItemCoreId", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Bookings_ItemSchedules_ItemCoreId_ReturnScheduleId",
                table: "Bookings");

            migrationBuilder.DropIndex(
                name: "IX_Bookings_ItemCoreId_ReturnScheduleId",
                table: "Bookings");

            migrationBuilder.AddColumn<DateOnly>(
                name: "ReturnEndDate",
                table: "Bookings",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReturnEndLocation",
                table: "Bookings",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "ReturnEndTime",
                table: "Bookings",
                type: "time without time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ReturnStartDate",
                table: "Bookings",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReturnStartLocation",
                table: "Bookings",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "ReturnStartTime",
                table: "Bookings",
                type: "time without time zone",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "Bookings" AS booking
                SET "ReturnStartDate" = schedule."StartDate", "ReturnStartTime" = schedule."StartTime",
                    "ReturnStartLocation" = schedule."StartLocation", "ReturnEndDate" = schedule."EndDate",
                    "ReturnEndTime" = schedule."EndTime", "ReturnEndLocation" = schedule."EndLocation"
                FROM "ItemSchedules" AS schedule
                WHERE schedule."Id" = booking."ReturnScheduleId";

                DELETE FROM "ItemSchedules" AS schedule
                USING "Bookings" AS booking
                WHERE schedule."Id" = booking."ReturnScheduleId";
                """);

            migrationBuilder.DropColumn(
                name: "ReturnScheduleId",
                table: "Bookings");
        }
    }
}
