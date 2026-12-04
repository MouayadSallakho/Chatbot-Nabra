using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OmniAI.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MarketingDestinationProtection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "destination_key",
                table: "marketing_journey_events",
                type: "text",
                nullable: true,
                computedColumnSql: "CASE WHEN (data->>'identity') IS NULL OR (data->>'channel') NOT IN ('whatsapp','instagram','messenger') THEN NULL\r\nWHEN (data->>'channel')='whatsapp' AND (data->>'identity') ~ '^[+() .0-9-]+$' AND length(regexp_replace((data->>'identity'),'[^0-9]','','g')) BETWEEN 7 AND 15\r\n  THEN (data->>'channel') || ':' || regexp_replace((data->>'identity'),'[^0-9]','','g')\r\nELSE (data->>'channel') || ':' || (data->>'identity') END",
                stored: true);

            migrationBuilder.AddColumn<string>(
                name: "destination_key",
                table: "marketing_campaign_deliveries",
                type: "text",
                nullable: true,
                computedColumnSql: "CASE WHEN identity IS NULL OR channel NOT IN ('whatsapp','instagram','messenger') THEN NULL\r\nWHEN channel='whatsapp' AND identity ~ '^[+() .0-9-]+$' AND length(regexp_replace(identity,'[^0-9]','','g')) BETWEEN 7 AND 15\r\n  THEN channel || ':' || regexp_replace(identity,'[^0-9]','','g')\r\nELSE channel || ':' || identity END",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "IX_marketing_journey_events_tenant_id_destination_key_kind_occ~",
                table: "marketing_journey_events",
                columns: new[] { "tenant_id", "destination_key", "kind", "occurred_at" },
                filter: "destination_key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_marketing_campaign_deliveries_tenant_id_destination_key_att~",
                table: "marketing_campaign_deliveries",
                columns: new[] { "tenant_id", "destination_key", "attempted_at" },
                filter: "destination_key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_marketing_campaign_deliveries_tenant_id_destination_key_sub~",
                table: "marketing_campaign_deliveries",
                columns: new[] { "tenant_id", "destination_key", "subject", "journey" },
                filter: "destination_key IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_marketing_journey_events_tenant_id_destination_key_kind_occ~",
                table: "marketing_journey_events");

            migrationBuilder.DropIndex(
                name: "IX_marketing_campaign_deliveries_tenant_id_destination_key_att~",
                table: "marketing_campaign_deliveries");

            migrationBuilder.DropIndex(
                name: "IX_marketing_campaign_deliveries_tenant_id_destination_key_sub~",
                table: "marketing_campaign_deliveries");

            migrationBuilder.DropColumn(
                name: "destination_key",
                table: "marketing_journey_events");

            migrationBuilder.DropColumn(
                name: "destination_key",
                table: "marketing_campaign_deliveries");
        }
    }
}
