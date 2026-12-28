using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avers.Data.Migrations
{
    /// <inheritdoc />
    public partial class FinanceRegisters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "finance");

            migrationBuilder.EnsureSchema(
                name: "finance_inbox");

            migrationBuilder.CreateTable(
                name: "Snapshots",
                schema: "finance_inbox",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Organization = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Period = table.Column<int>(type: "integer", nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Hash = table.Column<string>(type: "text", nullable: false),
                    Data = table.Column<byte[]>(type: "bytea", nullable: false),
                    Workbook = table.Column<byte[]>(type: "bytea", nullable: false),
                    SourceHash = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Snapshots", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Decisions",
                schema: "finance",
                columns: table => new
                {
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    SnapshotId = table.Column<Guid>(type: "uuid", nullable: false),
                    Organization = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Period = table.Column<int>(type: "integer", nullable: false),
                    Sequence = table.Column<int>(type: "integer", nullable: false),
                    UserId = table.Column<int>(type: "integer", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    AgentData = table.Column<string>(type: "text", nullable: true),
                    Action = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Decisions", x => x.RequestId);
                    table.ForeignKey(
                        name: "FK_Decisions_Snapshots_SnapshotId",
                        column: x => x.SnapshotId,
                        principalSchema: "finance_inbox",
                        principalTable: "Snapshots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Decisions_Organization_Period_Sequence",
                schema: "finance",
                table: "Decisions",
                columns: new[] { "Organization", "Period", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Decisions_SnapshotId",
                schema: "finance",
                table: "Decisions",
                column: "SnapshotId");

            migrationBuilder.CreateIndex(
                name: "IX_Snapshots_Organization_Period_Fingerprint",
                schema: "finance_inbox",
                table: "Snapshots",
                columns: new[] { "Organization", "Period", "Fingerprint" },
                unique: true);
            migrationBuilder.Sql("""
                CREATE FUNCTION finance.prevent_rewrite() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'Immutable finance register' USING ERRCODE = '42501';
                END $$;
                CREATE TRIGGER immutable_snapshot BEFORE UPDATE OR DELETE OR TRUNCATE ON finance_inbox."Snapshots"
                     FOR EACH STATEMENT EXECUTE FUNCTION finance.prevent_rewrite();
                CREATE TRIGGER immutable_decision BEFORE UPDATE OR DELETE OR TRUNCATE ON finance."Decisions"
                     FOR EACH STATEMENT EXECUTE FUNCTION finance.prevent_rewrite();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Decisions",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "Snapshots",
                schema: "finance_inbox");
            migrationBuilder.Sql("DROP FUNCTION finance.prevent_rewrite();");
        }
    }
}
