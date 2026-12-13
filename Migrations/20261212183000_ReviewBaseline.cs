using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Siyue.Server.Migrations;

// Reconcile the recovered PG chain with the already shipped shared-book and review models.
// Existing installations may already have these objects from an earlier SQL release.
[DbContext(typeof(Data))]
[Migration("20261212183000_ReviewBaseline")]
public sealed class ReviewBaseline : Migration
{
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        ALTER TABLE "Courses" ADD COLUMN IF NOT EXISTS "Retired" boolean NOT NULL DEFAULT false;
        ALTER TABLE "BookImports" ALTER COLUMN "ClassId" DROP NOT NULL;
        CREATE TABLE IF NOT EXISTS "CentralResearchSettings" (
            "Id" uuid NOT NULL,
            "DirectorStaffId" uuid,
            CONSTRAINT "PK_CentralResearchSettings" PRIMARY KEY ("Id"),
            CONSTRAINT "FK_CentralResearchSettings_Staff_DirectorStaffId" FOREIGN KEY ("DirectorStaffId") REFERENCES "Staff" ("Id") ON DELETE RESTRICT
        );
        CREATE INDEX IF NOT EXISTS "IX_CentralResearchSettings_DirectorStaffId" ON "CentralResearchSettings" ("DirectorStaffId");
        CREATE TABLE IF NOT EXISTS "ReviewSubmissions" (
            "Id" uuid NOT NULL,
            "Kind" text NOT NULL,
            "TargetId" uuid NOT NULL,
            "UploaderId" uuid NOT NULL,
            "SourceSha256" text NOT NULL,
            "State" text NOT NULL,
            "Revision" integer NOT NULL,
            "CreatedAt" bigint NOT NULL,
            "ReviewerId" uuid,
            "ReviewedAt" bigint,
            "Note" text,
            "SharedMatchJson" text NOT NULL,
            CONSTRAINT "PK_ReviewSubmissions" PRIMARY KEY ("Id"),
            CONSTRAINT "FK_ReviewSubmissions_Staff_ReviewerId" FOREIGN KEY ("ReviewerId") REFERENCES "Staff" ("Id") ON DELETE RESTRICT,
            CONSTRAINT "FK_ReviewSubmissions_Staff_UploaderId" FOREIGN KEY ("UploaderId") REFERENCES "Staff" ("Id") ON DELETE RESTRICT
        );
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_ReviewSubmissions_Kind_TargetId" ON "ReviewSubmissions" ("Kind", "TargetId");
        CREATE INDEX IF NOT EXISTS "IX_ReviewSubmissions_ReviewerId" ON "ReviewSubmissions" ("ReviewerId");
        CREATE INDEX IF NOT EXISTS "IX_ReviewSubmissions_State_CreatedAt" ON "ReviewSubmissions" ("State", "CreatedAt");
        CREATE INDEX IF NOT EXISTS "IX_ReviewSubmissions_UploaderId" ON "ReviewSubmissions" ("UploaderId");
        """);

    protected override void Down(MigrationBuilder migration) =>
        throw new NotSupportedException("Preserve existing reviews and shared books; roll back the application only.");
}
