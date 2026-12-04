using OmniAI.Api.Security;
using OmniAI.Application.Marketing;
using OmniAI.Application.WebChat.Hosted;
using OmniAI.Application.WebChat.Protection;

namespace OmniAI.Api.WebChat;

internal static class HostedStockWaitlistEndpoints
{
    internal sealed record WaitlistRequest(string Variant, bool AffirmativeConsent = false);

    internal static void MapHostedStockWaitlist(this RouteGroupBuilder chat)
    {
        var waitlist = chat.MapGroup("/conversations/{conversationId:guid}/stock-waitlist");

        waitlist.MapGet("", async (Guid conversationId, string variant, HttpContext http,
            HostedStockWaitlistHandler handler, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var view = await handler.ReadAsync(conversationId, HostedChatEndpoints.ReadCredential(http), variant, token);
            return view is null ? Results.NotFound() : Results.Ok(view);
        }).WithName("GetHostedStockWaitlistRequest").Produces<VisitorStockAlertView>();

        MapChange(waitlist, "/request", requestAlert: true);
        MapChange(waitlist, "/withdraw", requestAlert: false);
    }

    private static void MapChange(RouteGroupBuilder waitlist, string path, bool requestAlert)
    {
        waitlist.MapPost(path, async (Guid conversationId, WaitlistRequest request, HttpContext http,
            IClientNetworkKeys networks, HostedStockWaitlistHandler handler, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var view = await handler.UpdateAsync(conversationId, HostedChatEndpoints.ReadCredential(http),
                ClientNetworkIdentity.Resolve(http, networks), request.Variant, requestAlert, request.AffirmativeConsent, token);
            return view is null ? Results.NotFound() : Results.Ok(view);
        }).AddEndpointFilter<AntiforgeryEndpointFilter>()
          .WithName(requestAlert ? "RequestHostedStockAlert" : "WithdrawHostedStockAlert")
          .Produces<VisitorStockAlertView>();
    }
}
