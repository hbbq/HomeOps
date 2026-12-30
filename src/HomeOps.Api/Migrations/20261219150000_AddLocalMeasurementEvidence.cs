using HomeOps.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HomeOps.Api.Migrations;

[DbContext(typeof(HomeOpsDbContext))]
[Migration("20261219150000_AddLocalMeasurementEvidence")]
public sealed class AddLocalMeasurementEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>("LocalMonitoringSince", "Devices", type: "datetimeoffset", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>("LocalReceivedAt", "MeasurementPoints", type: "datetimeoffset", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>("LocalReportedAt", "MeasurementPoints", type: "datetimeoffset", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("LocalMonitoringSince", "Devices");
        migrationBuilder.DropColumn("LocalReceivedAt", "MeasurementPoints");
        migrationBuilder.DropColumn("LocalReportedAt", "MeasurementPoints");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        HomeOpsDbContextModelSnapshot.ConfigureModel(modelBuilder);
}
