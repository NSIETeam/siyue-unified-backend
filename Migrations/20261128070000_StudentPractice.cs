using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Siyue.Server.Migrations;

[DbContext(typeof(Data))]
[Migration("20261128070000_StudentPractice")]
public sealed class AddStudentPractice : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        migration.CreateTable("StudentPractices", table => new {
            Id = table.Column<Guid>(nullable: false),
            StudentId = table.Column<Guid>(nullable: false),
            ClassId = table.Column<Guid>(nullable: false),
            CourseId = table.Column<Guid>(nullable: false),
            Number = table.Column<int>(nullable: false),
            Revision = table.Column<int>(nullable: false),
            Basis = table.Column<string>(nullable: false),
            ItemsJson = table.Column<string>(nullable: false),
            DocumentId = table.Column<Guid>(nullable: true),
            ResultsJson = table.Column<string>(nullable: true),
            ReviewedAt = table.Column<long>(nullable: true)
        }, constraints: table => table.PrimaryKey("PK_StudentPractices", x => x.Id));
        migration.CreateIndex("IX_StudentPractices_ClassId_CourseId_StudentId_Number", "StudentPractices",
            new[] { "ClassId", "CourseId", "StudentId", "Number" }, unique: true);
    }

    protected override void Down(MigrationBuilder migration) => migration.DropTable("StudentPractices");
}
