using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RdtClient.Data.Data;

#nullable disable

namespace RdtClient.Data.Migrations;

[DbContext(typeof(DataContext))]
[Migration("20261221120000_Torrents_Add_SlotRotation")]
public class Torrents_Add_SlotRotation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(name: "FastSeenAt", table: "Torrents", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>(name: "LastProgressAt", table: "Torrents", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<Int32>(name: "Rotations", table: "Torrents", type: "INTEGER", nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<Int64>(name: "SlotSeconds", table: "Torrents", type: "INTEGER", nullable: false, defaultValue: 0L);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "FastSeenAt", table: "Torrents");
        migrationBuilder.DropColumn(name: "LastProgressAt", table: "Torrents");
        migrationBuilder.DropColumn(name: "Rotations", table: "Torrents");
        migrationBuilder.DropColumn(name: "SlotSeconds", table: "Torrents");
    }
}
