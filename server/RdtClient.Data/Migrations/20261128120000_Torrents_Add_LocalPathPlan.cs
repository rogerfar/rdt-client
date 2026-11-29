using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RdtClient.Data.Data;

#nullable disable

namespace RdtClient.Data.Migrations;

[DbContext(typeof(DataContext))]
[Migration("20261128120000_Torrents_Add_LocalPathPlan")]
public class Torrents_Add_LocalPathPlan : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(name: "LocalPathOptions", table: "Torrents", type: "INTEGER", nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<string>(name: "LocalPathPlan", table: "Torrents", type: "TEXT", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "LocalPathPlan", table: "Torrents");
        migrationBuilder.DropColumn(name: "LocalPathOptions", table: "Torrents");
    }
}
