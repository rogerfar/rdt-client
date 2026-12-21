using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RdtClient.Data.Data;

#nullable disable

namespace RdtClient.Data.Migrations;

[DbContext(typeof(DataContext))]
[Migration("20261221120000_Torrents_Add_ProviderFailover")]
public class Torrents_Add_ProviderFailover : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<String>(name: "ProviderFailover", table: "Torrents", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>(name: "ProviderAdded", table: "Torrents", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>(name: "RdProgressChanged", table: "Torrents", type: "TEXT", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "ProviderFailover", table: "Torrents");
        migrationBuilder.DropColumn(name: "ProviderAdded", table: "Torrents");
        migrationBuilder.DropColumn(name: "RdProgressChanged", table: "Torrents");
    }
}
