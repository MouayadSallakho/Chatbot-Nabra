using OmniAI.Api.Security;
using OmniAI.Application.Marketing;
using OmniAI.Application.WebChat.Hosted;
using OmniAI.Application.WebChat.Protection;

namespace OmniAI.Api.WebChat;

internal static class StandaloneStockWaitlistEndpoints
{
    internal static void MapStandaloneStockWaitlist(this RouteGroupBuilder chat)
    {
        var waitlist = chat.MapGroup("/{publicKey}/stock-waitlist");
        waitlist.MapGet("", async (string publicKey, string variant, HttpContext http, StockWaitlistCookie cookie,
            StandaloneStockWaitlistHandler handler, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var endpoint = await handler.ResolveAsync(publicKey, token);
            if (endpoint is null) { return Results.NotFound(); }
            var proof = cookie.Read(http, publicKey);
            var view = await handler.ReadAsync(endpoint, proof, variant, token);
            if (proof is null) { cookie.Issue(http, publicKey); }
            return view is null ? Results.NotFound() : Results.Ok(view);
        }).WithName("GetStandaloneStockWaitlistRequest").Produces<VisitorStockAlertView>();

        MapChange(waitlist, "/request", requestAlert: true);
        MapChange(waitlist, "/withdraw", requestAlert: false);
        waitlist.MapGet("/campaign-consent", async (string publicKey, string variant, HttpContext http, StockWaitlistCookie cookie,
            StandaloneStockWaitlistHandler handler, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var endpoint = await handler.ResolveAsync(publicKey, token);
            if (endpoint is null) { return Results.NotFound(); }
            var state = await handler.CampaignConsentAsync(endpoint, cookie.Read(http, publicKey), variant, null, token);
            return state is null ? Results.NotFound() : Results.Ok(state);
        }).WithName("ReadStorefrontCampaignConsent").Produces<StorefrontCampaignConsent>();
        waitlist.MapPost("/campaign-consent", async (string publicKey, StorefrontCampaignChoice choice, HttpContext http,
            IClientNetworkKeys networks, StockWaitlistCookie cookie, StandaloneStockWaitlistHandler handler, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            await handler.RequireWriteBudgetAsync(ClientNetworkIdentity.Resolve(http, networks), token);
            var endpoint = await handler.ResolveAsync(publicKey, token);
            if (endpoint is null) { return Results.NotFound(); }
            var state = await handler.CampaignConsentAsync(endpoint, cookie.Read(http, publicKey), choice.Variant, choice, token);
            return state is null ? Results.NotFound() : Results.Ok(state);
        }).AddEndpointFilter<AntiforgeryEndpointFilter>().WithName("RecordStorefrontCampaignConsent").Produces<StorefrontCampaignConsent>();
    }

    private static void MapChange(RouteGroupBuilder waitlist, string path, bool requestAlert)
    {
        waitlist.MapPost(path, async (string publicKey, HostedStockWaitlistEndpoints.WaitlistRequest request,
            HttpContext http, IClientNetworkKeys networks, StockWaitlistCookie cookie,
            StandaloneStockWaitlistHandler handler, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var client = await handler.RequireWriteBudgetAsync(ClientNetworkIdentity.Resolve(http, networks), token);
            var endpoint = await handler.ResolveAsync(publicKey, token);
            if (endpoint is null) { return Results.NotFound(); }
            if (cookie.Read(http, publicKey) is not { } proof)
            {
                // Establish the credential before a durable write, even if the caller skipped the form's GET.
                cookie.Issue(http, publicKey);
                return Results.StatusCode(StatusCodes.Status428PreconditionRequired);
            }
            var view = await handler.UpdateAsync(endpoint, proof, client, request.Variant, requestAlert, request.AffirmativeConsent, token);
            return view is null ? Results.NotFound() : Results.Ok(view);
        }).AddEndpointFilter<AntiforgeryEndpointFilter>()
          .WithName(requestAlert ? "RequestStandaloneStockAlert" : "WithdrawStandaloneStockAlert")
          .Produces<VisitorStockAlertView>()
          .Produces(StatusCodes.Status428PreconditionRequired);
    }
}
