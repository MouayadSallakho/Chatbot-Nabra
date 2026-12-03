using OmniAI.Application.Authorization;
using OmniAI.Application.Conversations;
using OmniAI.Domain.Authorization;
using OmniAI.Domain.Tenants;

namespace OmniAI.Api.Conversations;

internal static class InboxOrganizationEndpoints
{
    internal static void MapOrganization(this RouteGroupBuilder workspace)
    {
        var routes = workspace.MapGroup("");
        routes.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var tenant = TenantId.From(Guid.Parse((string)http.Request.RouteValues["tenantId"]!));
            var auth = http.RequestServices.GetRequiredService<TenantAuthorizer>();
            return await auth.RequireAsync(tenant, PlatformPermissions.ConversationsView, http.RequestAborted)
                ? await next(context) : Results.NotFound();
        });

        routes.MapGet("/tags", async (Guid tenantId, IInboxOrganizationStore store, CancellationToken ct) =>
            Results.Ok(await store.TagsAsync(TenantId.From(tenantId), null, ct)));
        routes.MapGet("/{conversationId:guid}/tags", async (Guid tenantId, Guid conversationId, IInboxOrganizationStore store, CancellationToken ct) =>
            await store.TagsAsync(TenantId.From(tenantId), conversationId, ct) is { } tags ? Results.Ok(tags) : Results.NotFound());
        routes.MapPut("/{conversationId:guid}/tags", (Guid tenantId, Guid conversationId, TagInput request, IInboxOrganizationStore store, TenantAuthorizer auth, CancellationToken ct) =>
            ChangeTag(tenantId, conversationId, request.Name, false, store, auth, ct));
        routes.MapDelete("/{conversationId:guid}/tags", (Guid tenantId, Guid conversationId, string name, IInboxOrganizationStore store, TenantAuthorizer auth, CancellationToken ct) =>
            ChangeTag(tenantId, conversationId, name, true, store, auth, ct));

        routes.MapGet("/saved-views", async (Guid tenantId, IInboxOrganizationStore store, TenantAuthorizer auth, CancellationToken ct) =>
            Results.Ok(await store.ViewsAsync(TenantId.From(tenantId), auth.RequireCurrentUser(), ct)));
        routes.MapPut("/saved-views", async (Guid tenantId, SavedInboxView view, IInboxOrganizationStore store, TenantAuthorizer auth, CancellationToken ct) =>
        {
            await store.SaveAsync(TenantId.From(tenantId), auth.RequireCurrentUser(), view.Validated(), ct);
            return Results.NoContent();
        });
        routes.MapDelete("/saved-views", async (Guid tenantId, string name, IInboxOrganizationStore store, TenantAuthorizer auth, CancellationToken ct) =>
        {
            await store.DeleteAsync(TenantId.From(tenantId), auth.RequireCurrentUser(), name, ct);
            return Results.NoContent();
        });
    }

    private static async Task<IResult> ChangeTag(Guid tenantId, Guid conversationId, string name, bool remove,
        IInboxOrganizationStore store, TenantAuthorizer auth, CancellationToken ct)
    {
        var tenant = TenantId.From(tenantId);
        if (!await auth.RequireAsync(tenant, PlatformPermissions.ConversationsAssign, ct)) { return Results.NotFound(); }
        return await store.ChangeTagAsync(tenant, conversationId, InboxLabel.Clean(name), remove, ct)
            ? Results.NoContent() : Results.NotFound();
    }
}
