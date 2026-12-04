using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OmniAI.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LocalCampaignStudio : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_stock_batch_recipient_outcome",
                table: "marketing_stock_alert_batch_recipients");

            migrationBuilder.CreateTable(
                name: "marketing_campaign_audit",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    campaign_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    action = table.Column<string>(type: "text", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_campaign_audit", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_marketing_campaign_audit_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "marketing_campaigns",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    spec = table.Column<string>(type: "jsonb", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_campaigns", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_marketing_campaigns_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "marketing_inbox_replies",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    reference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    subject = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    conversation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    message_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_inbox_replies", x => new { x.tenant_id, x.event_id });
                    table.ForeignKey(
                        name: "FK_marketing_inbox_replies_conversations_conversation_id",
                        column: x => x.conversation_id,
                        principalTable: "conversations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_marketing_inbox_replies_customers_tenant_id_customer_id",
                        columns: x => new { x.tenant_id, x.customer_id },
                        principalTable: "customers",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_marketing_inbox_replies_messages_message_id",
                        column: x => x.message_id,
                        principalTable: "messages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_marketing_inbox_replies_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "marketing_journey_events",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: true),
                    subject = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    data = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_journey_events", x => new { x.tenant_id, x.event_id });
                    table.ForeignKey(
                        name: "FK_marketing_journey_events_customers_tenant_id_customer_id",
                        columns: x => new { x.tenant_id, x.customer_id },
                        principalTable: "customers",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_marketing_journey_events_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "marketing_studio_examples",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reference = table.Column<string>(type: "text", nullable: false),
                    journey = table.Column<string>(type: "text", nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_studio_examples", x => new { x.tenant_id, x.reference });
                    table.ForeignKey(
                        name: "FK_marketing_studio_examples_customers_tenant_id_customer_id",
                        columns: x => new { x.tenant_id, x.customer_id },
                        principalTable: "customers",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_marketing_studio_examples_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "marketing_studio_settings",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    stopped = table.Column<bool>(type: "boolean", nullable: false),
                    frequency_cap = table.Column<int>(type: "integer", nullable: false),
                    channel_cap = table.Column<int>(type: "integer", nullable: false),
                    daily_budget_minor = table.Column<int>(type: "integer", nullable: true),
                    currency = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_studio_settings", x => x.tenant_id);
                    table.ForeignKey(
                        name: "FK_marketing_studio_settings_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "marketing_campaign_deliveries",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    campaign_id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    journey = table.Column<string>(type: "text", nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    channel = table.Column<string>(type: "text", nullable: false),
                    trigger_event_id = table.Column<string>(type: "text", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    cost_minor = table.Column<int>(type: "integer", nullable: false),
                    currency = table.Column<string>(type: "text", nullable: false),
                    message = table.Column<string>(type: "text", nullable: true),
                    identity = table.Column<string>(type: "text", nullable: true),
                    source_reference = table.Column<string>(type: "text", nullable: true),
                    hold_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    resource_key = table.Column<string>(type: "text", nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    attempted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_campaign_deliveries", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_marketing_campaign_deliveries_customers_tenant_id_customer_~",
                        columns: x => new { x.tenant_id, x.customer_id },
                        principalTable: "customers",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_marketing_campaign_deliveries_marketing_campaigns_tenant_id~",
                        columns: x => new { x.tenant_id, x.campaign_id },
                        principalTable: "marketing_campaigns",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_marketing_campaign_deliveries_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "marketing_simulated_provider_receipts",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    delivery_id = table.Column<Guid>(type: "uuid", nullable: false),
                    accepted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_simulated_provider_receipts", x => new { x.tenant_id, x.delivery_id });
                    table.ForeignKey(
                        name: "FK_marketing_simulated_provider_receipts_marketing_campaign_de~",
                        columns: x => new { x.tenant_id, x.delivery_id },
                        principalTable: "marketing_campaign_deliveries",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_marketing_simulated_provider_receipts_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_batch_recipient_outcome",
                table: "marketing_stock_alert_batch_recipients",
                sql: "(status IN ('pending', 'simulated') AND reason IS NULL) OR (status = 'skipped' AND reason IS NOT NULL AND reason IN ('withdrawn', 'customer_merged', 'already_simulated', 'consent_required', 'purchased', 'insufficient_stock', 'inventory_unavailable'))");

            migrationBuilder.CreateIndex(
                name: "IX_marketing_campaign_audit_tenant_id_campaign_id_at",
                table: "marketing_campaign_audit",
                columns: new[] { "tenant_id", "campaign_id", "at" });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_campaign_deliveries_tenant_id_campaign_id_custome~",
                table: "marketing_campaign_deliveries",
                columns: new[] { "tenant_id", "campaign_id", "customer_id", "trigger_event_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_marketing_campaign_deliveries_tenant_id_channel_source_refe~",
                table: "marketing_campaign_deliveries",
                columns: new[] { "tenant_id", "channel", "source_reference" },
                unique: true,
                filter: "source_reference IS NOT NULL AND status IN ('delivered', 'unknown', 'control')");

            migrationBuilder.CreateIndex(
                name: "IX_marketing_campaign_deliveries_tenant_id_customer_id_attempt~",
                table: "marketing_campaign_deliveries",
                columns: new[] { "tenant_id", "customer_id", "attempted_at" });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_campaign_deliveries_tenant_id_journey_subject_cus~",
                table: "marketing_campaign_deliveries",
                columns: new[] { "tenant_id", "journey", "subject", "customer_id", "trigger_event_id" },
                unique: true,
                filter: "status IN ('delivered', 'unknown', 'control')");

            migrationBuilder.CreateIndex(
                name: "IX_marketing_campaign_deliveries_tenant_id_resource_key_status",
                table: "marketing_campaign_deliveries",
                columns: new[] { "tenant_id", "resource_key", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_campaigns_next_run_at_tenant_id",
                table: "marketing_campaigns",
                columns: new[] { "next_run_at", "tenant_id" },
                filter: "status = 'approved' AND next_run_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_marketing_inbox_replies_conversation_id",
                table: "marketing_inbox_replies",
                column: "conversation_id");

            migrationBuilder.CreateIndex(
                name: "IX_marketing_inbox_replies_message_id",
                table: "marketing_inbox_replies",
                column: "message_id");

            migrationBuilder.CreateIndex(
                name: "IX_marketing_inbox_replies_tenant_id_conversation_id",
                table: "marketing_inbox_replies",
                columns: new[] { "tenant_id", "conversation_id" });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_inbox_replies_tenant_id_customer_id",
                table: "marketing_inbox_replies",
                columns: new[] { "tenant_id", "customer_id" });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_inbox_replies_tenant_id_source_reference_customer~",
                table: "marketing_inbox_replies",
                columns: new[] { "tenant_id", "source", "reference", "customer_id" });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_journey_events_tenant_id_customer_id_subject_occu~",
                table: "marketing_journey_events",
                columns: new[] { "tenant_id", "customer_id", "subject", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_journey_events_tenant_id_subject_kind_customer_id",
                table: "marketing_journey_events",
                columns: new[] { "tenant_id", "subject", "kind", "customer_id" });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_studio_examples_tenant_id_customer_id",
                table: "marketing_studio_examples",
                columns: new[] { "tenant_id", "customer_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "marketing_campaign_audit");

            migrationBuilder.DropTable(
                name: "marketing_inbox_replies");

            migrationBuilder.DropTable(
                name: "marketing_journey_events");

            migrationBuilder.DropTable(
                name: "marketing_simulated_provider_receipts");

            migrationBuilder.DropTable(
                name: "marketing_studio_examples");

            migrationBuilder.DropTable(
                name: "marketing_studio_settings");

            migrationBuilder.DropTable(
                name: "marketing_campaign_deliveries");

            migrationBuilder.DropTable(
                name: "marketing_campaigns");

            migrationBuilder.DropCheckConstraint(
                name: "ck_stock_batch_recipient_outcome",
                table: "marketing_stock_alert_batch_recipients");

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_batch_recipient_outcome",
                table: "marketing_stock_alert_batch_recipients",
                sql: "(status IN ('pending', 'simulated') AND reason IS NULL) OR (status = 'skipped' AND reason IS NOT NULL AND reason IN ('withdrawn', 'customer_merged', 'already_simulated', 'consent_required'))");
        }
    }
}
