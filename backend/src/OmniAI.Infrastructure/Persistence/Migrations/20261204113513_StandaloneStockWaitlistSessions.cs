using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OmniAI.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StandaloneStockWaitlistSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_stock_alert_actor",
                table: "marketing_stock_alert_events");

            migrationBuilder.AddColumn<Guid>(
                name: "waitlist_session_id",
                table: "marketing_stock_alert_events",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "marketing_waitlist_sessions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    endpoint_id = table.Column<Guid>(type: "uuid", nullable: false),
                    ai_agent_id = table.Column<Guid>(type: "uuid", nullable: false),
                    credential_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketing_waitlist_sessions", x => x.id);
                    table.UniqueConstraint("AK_marketing_waitlist_sessions_tenant_id_customer_id_id", x => new { x.tenant_id, x.customer_id, x.id });
                    table.CheckConstraint("ck_waitlist_session_lifetime", "expires_at > created_at");
                    table.ForeignKey(
                        name: "FK_marketing_waitlist_sessions_ai_agents_ai_agent_id_tenant_id",
                        columns: x => new { x.ai_agent_id, x.tenant_id },
                        principalTable: "ai_agents",
                        principalColumns: new[] { "id", "tenant_id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_marketing_waitlist_sessions_customers_tenant_id_customer_id",
                        columns: x => new { x.tenant_id, x.customer_id },
                        principalTable: "customers",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_marketing_waitlist_sessions_web_chat_endpoints_endpoint_id_~",
                        columns: x => new { x.endpoint_id, x.tenant_id },
                        principalTable: "web_chat_endpoints",
                        principalColumns: new[] { "id", "tenant_id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_stock_alert_events_tenant_id_customer_id_waitlist~",
                table: "marketing_stock_alert_events",
                columns: new[] { "tenant_id", "customer_id", "waitlist_session_id" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_alert_actor",
                table: "marketing_stock_alert_events",
                sql: "(action IN ('visitor_requested', 'visitor_withdrawn') AND num_nonnulls(visitor_conversation_id, waitlist_session_id) = 1 AND actor_id IS NULL) OR (action NOT IN ('visitor_requested', 'visitor_withdrawn') AND visitor_conversation_id IS NULL AND waitlist_session_id IS NULL AND actor_id IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_marketing_waitlist_sessions_ai_agent_id_tenant_id",
                table: "marketing_waitlist_sessions",
                columns: new[] { "ai_agent_id", "tenant_id" });

            migrationBuilder.CreateIndex(
                name: "IX_marketing_waitlist_sessions_credential_hash",
                table: "marketing_waitlist_sessions",
                column: "credential_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_marketing_waitlist_sessions_endpoint_id_tenant_id",
                table: "marketing_waitlist_sessions",
                columns: new[] { "endpoint_id", "tenant_id" });

            migrationBuilder.AddForeignKey(
                name: "FK_marketing_stock_alert_events_marketing_waitlist_sessions_te~",
                table: "marketing_stock_alert_events",
                columns: new[] { "tenant_id", "customer_id", "waitlist_session_id" },
                principalTable: "marketing_waitlist_sessions",
                principalColumns: new[] { "tenant_id", "customer_id", "id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_marketing_stock_alert_events_marketing_waitlist_sessions_te~",
                table: "marketing_stock_alert_events");

            migrationBuilder.DropTable(
                name: "marketing_waitlist_sessions");

            migrationBuilder.DropIndex(
                name: "IX_marketing_stock_alert_events_tenant_id_customer_id_waitlist~",
                table: "marketing_stock_alert_events");

            migrationBuilder.DropCheckConstraint(
                name: "ck_stock_alert_actor",
                table: "marketing_stock_alert_events");

            migrationBuilder.DropColumn(
                name: "waitlist_session_id",
                table: "marketing_stock_alert_events");

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_alert_actor",
                table: "marketing_stock_alert_events",
                sql: "(action IN ('visitor_requested', 'visitor_withdrawn') AND visitor_conversation_id IS NOT NULL AND actor_id IS NULL) OR (action NOT IN ('visitor_requested', 'visitor_withdrawn') AND visitor_conversation_id IS NULL AND actor_id IS NOT NULL)");
        }
    }
}
