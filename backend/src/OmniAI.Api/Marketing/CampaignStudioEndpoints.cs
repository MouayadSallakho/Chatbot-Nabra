using OmniAI.Api.Security;
using OmniAI.Application.Authorization;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Tenants;

namespace OmniAI.Api.Marketing;

internal static class CampaignStudioEndpoints
{
    internal sealed record ContactInput(string DisplayName);
    internal sealed record ExampleInput(string Reference);
    internal sealed record StudioEventResponse(bool Replayed);
    internal static void MapCampaignStudio(this IEndpointRouteBuilder endpoints)
    {
        var studio = endpoints.MapGroup("/api/tenants/{tenantId:guid}/marketing/studio")
            .WithTags("Local marketing studio").RequireAuthorization().AddEndpointFilter<AntiforgeryEndpointFilter>();
        var view = Guard(studio, null);
        var manage = Guard(studio, PlatformPermissions.MarketingManage);
        view.MapGet("/catalog", () => JourneyCatalog.All).WithName("MarketingJourneyCatalog");
        view.MapGet("/contacts", (Guid tenantId, string? search, ICampaignStudio store, CancellationToken token) =>
            store.ContactsAsync(tenantId, search, token)).WithName("StudioContacts");
        manage.MapPost("/contacts", (Guid tenantId, ContactInput body, ICampaignStudio store, CancellationToken token) =>
            store.CreateContactAsync(tenantId, body.DisplayName, token)).WithName("CreateStudioContact");
        manage.MapPost("/examples/{journey}", (Guid tenantId, string journey, ExampleInput body, TenantAuthorizer auth,
            ICampaignStudio store, CancellationToken token) => store.ExampleAsync(tenantId, journey, body.Reference,
            auth.RequireCurrentUser().Value, token)).WithName("CreateStudioExample");
        manage.MapPost("/events", async (Guid tenantId, JourneyEvent body, TenantAuthorizer auth, ICampaignStudio store, CancellationToken token) =>
            new StudioEventResponse(!await store.RecordEventAsync(tenantId, body, auth.RequireCurrentUser().Value, token)))
            .WithName("RecordStudioEvent");
        view.MapGet("/events", (Guid tenantId, Guid? customerId, string? subject, ICampaignStudio store, CancellationToken token) =>
            store.EventsAsync(tenantId, customerId, subject, token)).WithName("StudioEvents");
        manage.MapPost("/campaigns", (Guid tenantId, CampaignSpec body, TenantAuthorizer auth, ICampaignStudio store,
            CancellationToken token) => store.SaveAsync(tenantId, null, null, body, auth.RequireCurrentUser().Value, token))
            .WithName("CreateStudioCampaign");
        manage.MapPut("/campaigns/{id:guid}", (Guid tenantId, Guid id, CampaignEdit body, TenantAuthorizer auth,
            ICampaignStudio store, CancellationToken token) => store.SaveAsync(tenantId, id, body.Version, body.Spec,
            auth.RequireCurrentUser().Value, token)).WithName("EditStudioCampaign");
        view.MapGet("/campaigns", (Guid tenantId, ICampaignStudio store, CancellationToken token) =>
            store.ListAsync(tenantId, token)).WithName("StudioCampaigns");
        view.MapGet("/campaigns/{id:guid}", async (Guid tenantId, Guid id, ICampaignStudio store, CancellationToken token) =>
            await store.GetAsync(tenantId, id, token) is { } result ? Results.Ok(result) : Results.NotFound()).WithName("StudioCampaign");
        view.MapGet("/campaigns/{id:guid}/preview", (Guid tenantId, Guid id, int? offset, ICampaignStudio store, CancellationToken token) =>
            store.PreviewAsync(tenantId, id, offset ?? 0, token)).WithName("PreviewStudioCampaign");
        view.MapGet("/campaigns/{id:guid}/report", (Guid tenantId, Guid id, int? offset, ICampaignStudio store, CancellationToken token) =>
            store.ReportAsync(tenantId, id, offset ?? 0, token)).WithName("StudioCampaignReport");
        foreach (var action in new[] { "approve", "pause", "resume" })
        {
            var guard = action switch { "approve" => PlatformPermissions.MarketingApprove, "pause" => PlatformPermissions.MarketingManage, _ => PlatformPermissions.MarketingRun };
            Guard(studio, guard).MapPost("/campaigns/{id:guid}/" + action, (Guid tenantId, Guid id, CampaignCommand body,
                TenantAuthorizer auth, ICampaignStudio store, CancellationToken token) =>
                store.TransitionAsync(tenantId, id, body.Version, action, auth.RequireCurrentUser().Value, token))
                .WithName("StudioCampaign_" + action);
        }
        foreach (var action in new[] { "run", "reconcile" })
        {
            Guard(studio, PlatformPermissions.MarketingRun).MapPost("/campaigns/{id:guid}/" + action, (Guid tenantId, Guid id,
                CampaignCommand body, TenantAuthorizer auth, ICampaignStudio store, CancellationToken token) =>
                store.RunAsync(tenantId, id, body, auth.RequireCurrentUser().Value, action == "reconcile", token))
                .WithName("StudioCampaign_" + action);
        }
        view.MapGet("/settings", (Guid tenantId, ICampaignStudio store, CancellationToken token) =>
            store.SettingsAsync(tenantId, token)).WithName("StudioSettings");
        manage.MapPost("/settings", (Guid tenantId, StudioSettings body, TenantAuthorizer auth, ICampaignStudio store, CancellationToken token) =>
            store.StopAsync(tenantId, body, auth.RequireCurrentUser().Value, token)).WithName("SetStudioEmergencyStop");
    }

    private static RouteGroupBuilder Guard(RouteGroupBuilder studio, PermissionCode? extra)
    {
        return studio.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var auth = http.RequestServices.GetRequiredService<TenantAuthorizer>();
            var tenant = TenantId.From(Guid.Parse((string)http.Request.RouteValues["tenantId"]!));
            if (!await StockAlertEndpoints.CanViewAudienceAsync(auth, tenant, http.RequestAborted)
                || (extra is { } permission && !await auth.RequireAsync(tenant, permission, http.RequestAborted)))
            {
                return Results.NotFound();
            }
            try { return await next(context); }
            catch (StudioResourceNotFoundException) { return Results.NotFound(); }
            catch (StudioCampaignPacedException paced)
            {
                http.Response.Headers.RetryAfter = paced.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: paced.Message,
                    extensions: new Dictionary<string, object?> { ["code"] = "marketing.bulk.paced", ["retryAfterSeconds"] = paced.RetryAfterSeconds });
            }
        });
    }
}
