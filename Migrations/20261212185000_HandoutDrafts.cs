using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Siyue.Server.Migrations;

[DbContext(typeof(Data))]
[Migration("20261212185000_HandoutDrafts")]
public sealed class AddHandoutDrafts : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        using var sql = new StreamReader(typeof(AddHandoutDrafts).Assembly
            .GetManifestResourceStream("Siyue.HandoutDrafts.sql")!);
        migration.Sql(sql.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migration) => migration.Sql("""
        LOCK TABLE public."HandoutDrafts" IN ACCESS EXCLUSIVE MODE;
        DO $$ BEGIN
            IF EXISTS (SELECT FROM public."HandoutDrafts") THEN
                RAISE EXCEPTION 'Draft data or tombstones exist: disable feature instead';
            END IF;
        END $$;
        DROP TABLE public."HandoutDrafts";
        """);
}
