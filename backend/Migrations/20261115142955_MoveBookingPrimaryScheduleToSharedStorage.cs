using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TravelAssistant.Migrations
{
    /// <inheritdoc />
    public partial class MoveBookingPrimaryScheduleToSharedStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PrimaryScheduleId",
                table: "Bookings",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "Bookings" SET "PrimaryScheduleId" = gen_random_uuid();

                INSERT INTO "ItemSchedules" (
                    "Id", "ItemCoreId", "Kind", "FixedSlot", "StartDate", "StartTime",
                    "EndDate", "EndTime", "Location", "StartLocation", "EndLocation")
                SELECT "PrimaryScheduleId", "ItemCoreId",
                    CASE
                        WHEN "Category" IN ('Flight', 'RailBusFerry', 'LocalTransport') THEN 'Journey'
                        WHEN "Category" = 'Accommodation' THEN 'Stay'
                        WHEN "Category" = 'CarHire' THEN 'Rental'
                        ELSE 'Event'
                    END,
                    CASE WHEN "Category" IN ('Flight', 'RailBusFerry') THEN 'Outbound' ELSE 'Primary' END,
                    "StartDate", "StartTime", "EndDate", "EndTime", "Location", "StartLocation", "EndLocation"
                FROM "Bookings";
                """);

            migrationBuilder.AlterColumn<Guid>(
                name: "PrimaryScheduleId",
                table: "Bookings",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.DropColumn(
                name: "EndDate",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "EndLocation",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "EndTime",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "Location",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "StartDate",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "StartLocation",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "StartTime",
                table: "Bookings");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_ItemSchedules_ItemCoreId_Id",
                table: "ItemSchedules",
                columns: new[] { "ItemCoreId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_ItemCoreId_PrimaryScheduleId",
                table: "Bookings",
                columns: new[] { "ItemCoreId", "PrimaryScheduleId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Bookings_ItemSchedules_ItemCoreId_PrimaryScheduleId",
                table: "Bookings",
                columns: new[] { "ItemCoreId", "PrimaryScheduleId" },
                principalTable: "ItemSchedules",
                principalColumns: new[] { "ItemCoreId", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Bookings_ItemSchedules_ItemCoreId_PrimaryScheduleId",
                table: "Bookings");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_ItemSchedules_ItemCoreId_Id",
                table: "ItemSchedules");

            migrationBuilder.DropIndex(
                name: "IX_Bookings_ItemCoreId_PrimaryScheduleId",
                table: "Bookings");

            migrationBuilder.AddColumn<DateOnly>(
                name: "EndDate",
                table: "Bookings",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EndLocation",
                table: "Bookings",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "EndTime",
                table: "Bookings",
                type: "time without time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Location",
                table: "Bookings",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "StartDate",
                table: "Bookings",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StartLocation",
                table: "Bookings",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "StartTime",
                table: "Bookings",
                type: "time without time zone",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "Bookings" AS booking
                SET "StartDate" = schedule."StartDate",
                    "StartTime" = schedule."StartTime",
                    "EndDate" = schedule."EndDate",
                    "EndTime" = schedule."EndTime",
                    "Location" = schedule."Location",
                    "StartLocation" = schedule."StartLocation",
                    "EndLocation" = schedule."EndLocation"
                FROM "ItemSchedules" AS schedule
                WHERE schedule."Id" = booking."PrimaryScheduleId";

                DELETE FROM "ItemSchedules" AS schedule
                USING "Bookings" AS booking
                WHERE schedule."Id" = booking."PrimaryScheduleId";
                """);

            migrationBuilder.AlterColumn<DateOnly>(
                name: "StartDate",
                table: "Bookings",
                type: "date",
                nullable: false,
                oldClrType: typeof(DateOnly),
                oldType: "date",
                oldNullable: true);

            migrationBuilder.DropColumn(
                name: "PrimaryScheduleId",
                table: "Bookings");
        }
    }
}
