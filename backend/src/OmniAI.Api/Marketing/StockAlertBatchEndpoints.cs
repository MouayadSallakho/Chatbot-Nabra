using System.Text.Json.Serialization;
using OmniAI.Application.Authorization;
using OmniAI.Application.Marketing;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Tenants;

namespace OmniAI.Api.Marketing;

internal static class StockAlertBatchEndpoints
{
    internal sealed record RestockUpdate(string EventId, string Variant, [property: JsonRequired] int Quantity);

    internal static void Map(RouteGroupBuilder stockAlerts)
    {
        var batches = stockAlerts.MapGroup("/batches");

        batches.MapPost("", async (Guid tenantId, RestockUpdate update, TenantAuthorizer authorizer,
            IStockAlertStore store, TimeProvider clock, CancellationToken token) =>
        {
            if (!await CanManageAsync(authorizer, tenantId, token)) { return Results.NotFound(); }
            return Results.Ok(await store.PrepareBatchAsync(tenantId, update.EventId, update.Variant, update.Quantity,
                authorizer.RequireCurrentUser().Value, clock.GetUtcNow(), token));
        }).WithName("PrepareMarketingStockAlertBatch").Produces<StockAlertBatchView>()
          .ProducesProblem(StatusCodes.Status409Conflict);

        batches.MapGet("/{eventId}", async (Guid tenantId, string eventId, int? page, HttpContext http, TenantAuthorizer authorizer,
            IStockAlertStore store, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!await StockAlertEndpoints.CanViewAudienceAsync(authorizer, TenantId.From(tenantId), token)) { return Results.NotFound(); }
            var result = await store.GetBatchAsync(tenantId, eventId, page ?? 1, token);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).WithName("GetMarketingStockAlertBatch").Produces<StockAlertBatchView>().Produces(StatusCodes.Status404NotFound);

        batches.MapPost("/{eventId}/run", async (Guid tenantId, string eventId, TenantAuthorizer authorizer,
            IStockAlertStore store, TimeProvider clock, CancellationToken token) =>
        {
            if (!await CanManageAsync(authorizer, tenantId, token)) { return Results.NotFound(); }
            var result = await store.RunBatchAsync(tenantId, eventId, authorizer.RequireCurrentUser().Value, clock.GetUtcNow(), token);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).WithName("RunMarketingStockAlertBatch").Produces<StockAlertBatchView>().Produces(StatusCodes.Status404NotFound);
    }

    private static async Task<bool> CanManageAsync(TenantAuthorizer authorizer, Guid tenantId, CancellationToken token)
    {
        var tenant = TenantId.From(tenantId);
        return await StockAlertEndpoints.CanViewAudienceAsync(authorizer, tenant, token)
            && await authorizer.RequireAsync(tenant, PlatformPermissions.MarketingManage, token);
    }
}
