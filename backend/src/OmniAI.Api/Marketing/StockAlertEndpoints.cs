using OmniAI.Api.Security;
using OmniAI.Application.Authorization;
using OmniAI.Application.Marketing;
using OmniAI.Domain;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Tenants;

namespace OmniAI.Api.Marketing;

internal static class StockAlertEndpoints
{
    internal sealed record StockAlertRequest(Guid CustomerId, string Variant, bool AffirmativeConsent = false);

    public static void MapStockAlertEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/tenants/{tenantId:guid}/marketing/inbox/replies", async (Guid tenantId, MarketingReplyRequest request,
            TenantAuthorizer authorizer, MarketingInboxHandler handler, CancellationToken token) =>
        {
            var tenant = TenantId.From(tenantId);
            if (!await CanViewAudienceAsync(authorizer, tenant, token)
                || !await authorizer.RequireAsync(tenant, PlatformPermissions.MarketingManage, token)
                || !await authorizer.RequireAsync(tenant, PlatformPermissions.ConversationsView, token)
                || !await authorizer.RequireAsync(tenant, PlatformPermissions.ConversationsReply, token)) { return Results.NotFound(); }
            var reply = await handler.ReplyAsync(tenant, authorizer.RequireCurrentUser().Value, request, token);
            return reply is null ? Results.NotFound() : Results.Ok(reply);
        }).RequireAuthorization().AddEndpointFilter<AntiforgeryEndpointFilter>().WithName("SimulateMarketingInboxReply")
          .WithTags("Marketing simulations").Produces<MarketingReplyResult>();

        var group = endpoints.MapGroup("/api/tenants/{tenantId:guid}/marketing/stock-alerts")
            .WithTags("Marketing stock alert simulations")
            .RequireAuthorization()
            .AddEndpointFilter<AntiforgeryEndpointFilter>();

        group.MapGet("", async (Guid tenantId, Guid customerId, string variant, TenantAuthorizer authorizer,
            IStockAlertStore store, CancellationToken token) =>
        {
            if (!await authorizer.RequireAsync(TenantId.From(tenantId), PlatformPermissions.MarketingView, token))
            {
                return Results.NotFound();
            }

            var preview = await store.GetAsync(tenantId, customerId, variant, token);
            return preview is null ? Results.NotFound() : Results.Ok(preview);
        }).WithName("GetMarketingStockAlert").Produces<StockAlertView>();

        group.MapGet("/waitlist", async (Guid tenantId, string variant, int quantity, int? page,
            TenantAuthorizer authorizer, IStockAlertStore store, CancellationToken token) =>
        {
            if (!await CanViewAudienceAsync(authorizer, TenantId.From(tenantId), token))
            {
                return Results.NotFound();
            }
            return Results.Ok(await store.PreviewWaitlistAsync(tenantId, variant, quantity, page ?? 1, token));
        }).WithName("PreviewMarketingStockWaitlist").Produces<StockWaitlistView>();

        StockAlertBatchEndpoints.Map(group);
        MapAction(group, "/consent", StockAlertAction.Grant);
        MapAction(group, "/withdraw", StockAlertAction.Withdraw);
        MapAction(group, "/queue", StockAlertAction.Queue);
        MapAction(group, "/simulate", StockAlertAction.Run);
    }

    internal static async Task<bool> CanViewAudienceAsync(TenantAuthorizer authorizer, TenantId tenant, CancellationToken token) =>
        await authorizer.RequireAsync(tenant, PlatformPermissions.MarketingView, token)
        && await authorizer.RequireAsync(tenant, PlatformPermissions.CustomersView, token);

    private static void MapAction(RouteGroupBuilder group, string route, StockAlertAction action)
    {
        group.MapPost(route, async (Guid tenantId, StockAlertRequest request, TenantAuthorizer authorizer,
            IStockAlertStore store, TimeProvider clock, CancellationToken token) =>
        {
            if (!await authorizer.RequireAsync(TenantId.From(tenantId), PlatformPermissions.MarketingManage, token))
            {
                return Results.NotFound();
            }

            if (action == StockAlertAction.Grant && !request.AffirmativeConsent)
            {
                throw new DomainValidationException("Confirm the customer's one-time stock alert request.")
                {
                    Code = "marketing.consent.required",
                    Field = "affirmativeConsent",
                };
            }

            var result = await store.ApplyAsync(tenantId, request.CustomerId, request.Variant, action,
                authorizer.RequireCurrentUser().Value, clock.GetUtcNow(), token);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).WithName($"MarketingStockAlert{action}").Produces<StockAlertView>();
    }
}
