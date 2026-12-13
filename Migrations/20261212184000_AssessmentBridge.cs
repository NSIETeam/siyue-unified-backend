using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Siyue.Server.Migrations;

[DbContext(typeof(Data))]
[Migration("20261212184000_AssessmentBridge")]
public sealed class AddAssessmentBridge : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        using var sql = new StreamReader(typeof(AddAssessmentBridge).Assembly
            .GetManifestResourceStream("Siyue.AssessmentBridge.sql")!);
        migration.Sql(sql.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migration) => migration.Sql("""
        LOCK TABLE "ProfileBindings", "AssessmentItems", "LearningEvents" IN ACCESS EXCLUSIVE MODE;
        DO $$ BEGIN
            IF EXISTS (SELECT FROM "ProfileBindings") OR EXISTS (SELECT FROM "AssessmentItems") THEN
                RAISE EXCEPTION 'Bindings or imported assessments exist: keep schema and disable feature instead';
            END IF;
        END $$;
        ALTER TABLE "LearningEvents" DROP COLUMN "AssessmentItemId", ALTER COLUMN "QuestionId" SET NOT NULL;
        DROP TABLE "AssessmentItems", "ProfileBindings";
        """);
}
