using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Siyue.Server.Migrations;
[DbContext(typeof(Data))]
[Migration("20261106080000_LectureArchive")]
public class LectureArchive : Migration {
 protected override void Up(MigrationBuilder m) => m.AddColumn<bool>(name:"Archived",table:"Lectures",type:"boolean",nullable:false,defaultValue:false);
 protected override void Down(MigrationBuilder m) => m.DropColumn(name:"Archived",table:"Lectures");
}
