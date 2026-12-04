using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OmniAI.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StockWaitlistVisitorRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_stock_alert_action",
                table: "marketing_stock_alert_events");

            migrationBuilder.DropCheckConstraint(
                name: "ck_stock_alert_grant_evidence",
                table: "marketing_stock_alert_events");

            migrationBuilder.AddColumn<Guid>(
                name: "original_customer_id",
                table: "web_chat_sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "actor_id",
                table: "marketing_stock_alert_events",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "visitor_conversation_id",
                table: "marketing_stock_alert_events",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_marketing_stock_alert_events_tenant_id_variant_key_customer~",
                table: "marketing_stock_alert_events",
                columns: new[] { "tenant_id", "variant_key", "customer_id" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_alert_action",
                table: "marketing_stock_alert_events",
                sql: "action IN ('granted', 'withdrawn', 'queued', 'simulated', 'cancelled_merged', 'visitor_requested', 'visitor_withdrawn')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_alert_actor",
                table: "marketing_stock_alert_events",
                sql: "(action IN ('visitor_requested', 'visitor_withdrawn') AND visitor_conversation_id IS NOT NULL AND actor_id IS NULL) OR (action NOT IN ('visitor_requested', 'visitor_withdrawn') AND visitor_conversation_id IS NULL AND actor_id IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_alert_grant_evidence",
                table: "marketing_stock_alert_events",
                sql: "action NOT IN ('granted', 'visitor_requested') OR (capture_method IS NOT NULL AND evidence_version IS NOT NULL AND evidence_text_en IS NOT NULL AND evidence_text_ar IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_marketing_stock_alert_events_tenant_id_variant_key_customer~",
                table: "marketing_stock_alert_events");

            migrationBuilder.DropCheckConstraint(
                name: "ck_stock_alert_action",
                table: "marketing_stock_alert_events");

            migrationBuilder.DropCheckConstraint(
                name: "ck_stock_alert_actor",
                table: "marketing_stock_alert_events");

            migrationBuilder.DropCheckConstraint(
                name: "ck_stock_alert_grant_evidence",
                table: "marketing_stock_alert_events");

            migrationBuilder.DropColumn(
                name: "original_customer_id",
                table: "web_chat_sessions");

            migrationBuilder.DropColumn(
                name: "visitor_conversation_id",
                table: "marketing_stock_alert_events");

            migrationBuilder.AlterColumn<Guid>(
                name: "actor_id",
                table: "marketing_stock_alert_events",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_alert_action",
                table: "marketing_stock_alert_events",
                sql: "action IN ('granted', 'withdrawn', 'queued', 'simulated', 'cancelled_merged')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_alert_grant_evidence",
                table: "marketing_stock_alert_events",
                sql: "action <> 'granted' OR (capture_method IS NOT NULL AND evidence_version IS NOT NULL AND evidence_text_en IS NOT NULL AND evidence_text_ar IS NOT NULL)");
        }
    }
}
