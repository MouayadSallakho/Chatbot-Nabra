using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using OmniAI.Api.Security;
using OmniAI.Application.Authorization;
using OmniAI.Application.Marketing;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Tenants;

namespace OmniAI.Api.Marketing;

internal static class MarketingPreferenceEndpoints
{
    private sealed record Link(Guid Tenant, DeliveredRecipient Recipient, DateTimeOffset ExpiresAt);
    internal sealed record PreferenceRequest(string Token, string? Scope = null, Guid? RequestId = null);

    internal static void MapMarketingPreferences(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/tenants/{tenantId:guid}/marketing/preferences/link", async (Guid tenantId, DeliveredRecipient recipient,
            IMarketingInbox inbox, TenantAuthorizer auth, IDataProtectionProvider protection, TimeProvider clock, HttpContext http, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var tenant = TenantId.From(tenantId);
            if (!await StockAlertEndpoints.CanViewAudienceAsync(auth, tenant, token)
                || !await auth.RequireAsync(tenant, PlatformPermissions.MarketingManage, token)) { return Results.NotFound(); }
            if (recipient.CustomerId == Guid.Empty || string.IsNullOrWhiteSpace(recipient.Reference)
                || await inbox.PreferencesAsync(tenantId, recipient, token) is null) { return Results.NotFound(); }
            var value = new Link(tenantId, recipient, clock.GetUtcNow().AddDays(30));
            return Results.Ok(new { token = Protector(protection).Protect(JsonSerializer.Serialize(value)) });
        }).RequireAuthorization().AddEndpointFilter<AntiforgeryEndpointFilter>().WithName("LocalCampaignPreferenceLink");

        var group = endpoints.MapGroup("/api/public/marketing/preferences");
        foreach (var action in new[] { "read", "withdraw" })
        {
            group.MapPost("/" + action, async (PreferenceRequest request, IMarketingInbox inbox, IDataProtectionProvider protection,
                TimeProvider clock, HttpContext http, CancellationToken token) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (Read(request.Token, protection, clock) is not { } link) { return Results.NotFound(); }
                if (action == "read")
                {
                    var view = await inbox.PreferencesAsync(link.Tenant, link.Recipient, token);
                    return view is null ? Results.NotFound() : Results.Ok(view);
                }
                if (request.RequestId is not { } id || id == Guid.Empty || request.Scope is not ("request" or "channel" or "all")) { return Results.BadRequest(); }
                return await inbox.WithdrawAsync(link.Tenant, link.Recipient, request.Scope, id, token) ? Results.NoContent() : Results.NotFound();
            }).WithName("MarketingPreference_" + action);
        }
    }

    private static IDataProtector Protector(IDataProtectionProvider provider) => provider.CreateProtector("OmniAI.Marketing.RecipientPreferences.v1");
    private static Link? Read(string? token, IDataProtectionProvider provider, TimeProvider clock)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096) { return null; }
        try
        {
            var link = JsonSerializer.Deserialize<Link>(Protector(provider).Unprotect(token));
            return link?.ExpiresAt > clock.GetUtcNow() ? link : null;
        }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
    }
}
