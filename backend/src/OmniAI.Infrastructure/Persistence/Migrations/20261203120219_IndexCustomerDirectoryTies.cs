using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OmniAI.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IndexCustomerDirectoryTies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_conversations_tenant_last_activity",
                table: "conversations");

            migrationBuilder.CreateIndex(
                name: "ix_conversations_tenant_last_activity",
                table: "conversations",
                columns: new[] { "tenant_id", "last_activity_at", "customer_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_conversations_tenant_last_activity",
                table: "conversations");

            migrationBuilder.CreateIndex(
                name: "ix_conversations_tenant_last_activity",
                table: "conversations",
                columns: new[] { "tenant_id", "last_activity_at" });
        }
    }
}
