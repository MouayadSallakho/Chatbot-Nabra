using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OmniAI.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LocalStockAlertConsent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "marketing_stock_alert_events",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    variant_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    sequence = table.Column<short>(type: "smallint", nullable: false),
                    action = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    capture_method = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    evidence_version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    evidence_text_en = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    evidence_text_ar = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_stock_alert_events", x => new { x.tenant_id, x.customer_id, x.variant_key, x.sequence });
                    table.CheckConstraint("ck_stock_alert_action", "action IN ('granted', 'withdrawn', 'queued', 'simulated', 'cancelled_merged')");
                    table.CheckConstraint("ck_stock_alert_grant_evidence", "action <> 'granted' OR (capture_method IS NOT NULL AND evidence_version IS NOT NULL AND evidence_text_en IS NOT NULL AND evidence_text_ar IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_marketing_stock_alert_events_customers_tenant_id_customer_id",
                        columns: x => new { x.tenant_id, x.customer_id },
                        principalTable: "customers",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_stock_alert_events_tenant_id_customer_id_variant_~",
                table: "marketing_stock_alert_events",
                columns: new[] { "tenant_id", "customer_id", "variant_key", "action" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "marketing_stock_alert_events");
        }
    }
}
