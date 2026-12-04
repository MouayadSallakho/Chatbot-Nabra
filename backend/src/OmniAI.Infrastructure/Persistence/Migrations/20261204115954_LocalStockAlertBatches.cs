using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OmniAI.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LocalStockAlertBatches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "marketing_stock_alert_batches",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    variant_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    quantity = table.Column<int>(type: "integer", nullable: false),
                    prepared_by = table.Column<Guid>(type: "uuid", nullable: false),
                    prepared_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_by = table.Column<Guid>(type: "uuid", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_stock_alert_batches", x => new { x.tenant_id, x.event_id });
                    table.CheckConstraint("ck_stock_batch_completion", "(completed_at IS NULL) = (completed_by IS NULL)");
                    table.CheckConstraint("ck_stock_batch_quantity", "quantity >= 0");
                    table.ForeignKey(
                        name: "FK_marketing_stock_alert_batches_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "marketing_stock_alert_batch_recipients",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    reason = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_stock_alert_batch_recipients", x => new { x.tenant_id, x.event_id, x.customer_id });
                    table.CheckConstraint("ck_stock_batch_recipient_outcome", "(status IN ('pending', 'simulated') AND reason IS NULL) OR (status = 'skipped' AND reason IS NOT NULL AND reason IN ('withdrawn', 'customer_merged', 'already_simulated', 'consent_required'))");
                    table.ForeignKey(
                        name: "FK_marketing_stock_alert_batch_recipients_customers_tenant_id_~",
                        columns: x => new { x.tenant_id, x.customer_id },
                        principalTable: "customers",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_marketing_stock_alert_batch_recipients_marketing_stock_aler~",
                        columns: x => new { x.tenant_id, x.event_id },
                        principalTable: "marketing_stock_alert_batches",
                        principalColumns: new[] { "tenant_id", "event_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_stock_alert_batch_recipients_tenant_id_customer_id",
                table: "marketing_stock_alert_batch_recipients",
                columns: new[] { "tenant_id", "customer_id" });

            migrationBuilder.CreateIndex(
                name: "ix_stock_batch_recipient_fifo",
                table: "marketing_stock_alert_batch_recipients",
                columns: new[] { "tenant_id", "event_id", "requested_at", "customer_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "marketing_stock_alert_batch_recipients");

            migrationBuilder.DropTable(
                name: "marketing_stock_alert_batches");
        }
    }
}
