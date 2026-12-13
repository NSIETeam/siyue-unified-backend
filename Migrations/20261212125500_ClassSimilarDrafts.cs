using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Siyue.Server.Migrations;

[DbContext(typeof(Data))]
[Migration("20261212125500_ClassSimilarDrafts")]
public sealed class AddClassSimilarDrafts : Migration
{
    // December 12's earlier release created this relation with SQL, without inserting an
    // EF history row. Adopt that exact shape; never drop an existing draft to make EF pass.
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        CREATE TABLE IF NOT EXISTS public."ClassSimilarDrafts" (
            "Id" uuid NOT NULL,
            "ClassId" uuid NOT NULL,
            "CourseId" uuid NOT NULL,
            "QuestionId" uuid NOT NULL,
            "QuestionRevision" integer NOT NULL,
            "Revision" integer NOT NULL,
            "State" text NOT NULL,
            "Error" text NULL,
            "PayloadJson" text NOT NULL,
            CONSTRAINT "PK_ClassSimilarDrafts" PRIMARY KEY ("Id")
        );
        CREATE INDEX IF NOT EXISTS "IX_ClassSimilarDrafts_ClassId_State"
            ON public."ClassSimilarDrafts" ("ClassId", "State");
        DO $$
        DECLARE shape text[];
        BEGIN
            SELECT array_agg(attname::text || ':' || atttypid::regtype::text ||
                             CASE WHEN attnotnull THEN ':required' ELSE ':nullable' END ORDER BY attname COLLATE "C")
            INTO shape FROM pg_attribute
            WHERE attrelid = 'public."ClassSimilarDrafts"'::regclass AND attnum > 0 AND NOT attisdropped;
            IF shape IS DISTINCT FROM ARRAY[
                'ClassId:uuid:required','CourseId:uuid:required','Error:text:nullable',
                'Id:uuid:required','PayloadJson:text:required','QuestionId:uuid:required',
                'QuestionRevision:integer:required','Revision:integer:required','State:text:required'
            ] OR NOT EXISTS (
                SELECT FROM pg_constraint WHERE conrelid = 'public."ClassSimilarDrafts"'::regclass
                    AND contype = 'p' AND pg_get_constraintdef(oid) = 'PRIMARY KEY ("Id")'
            ) OR NOT EXISTS (
                SELECT FROM pg_index WHERE indrelid = 'public."ClassSimilarDrafts"'::regclass
                    AND indexrelid = 'public."IX_ClassSimilarDrafts_ClassId_State"'::regclass AND indisvalid
                    AND pg_get_indexdef(indexrelid) =
                    'CREATE INDEX "IX_ClassSimilarDrafts_ClassId_State" ON public."ClassSimilarDrafts" USING btree ("ClassId", "State")'
            ) THEN
                RAISE EXCEPTION 'Existing ClassSimilarDrafts shape differs from the released contract';
            END IF;
        END $$;
        """);

    protected override void Down(MigrationBuilder migration) =>
        throw new NotSupportedException("Class-level draft data may predate EF history; do not drop it on rollback.");
}
