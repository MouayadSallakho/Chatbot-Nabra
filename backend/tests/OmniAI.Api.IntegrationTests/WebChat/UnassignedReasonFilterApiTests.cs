using System.Net;
using System.Net.Http.Json;

namespace OmniAI.Api.IntegrationTests.WebChat;

public sealed class UnassignedReasonFilterApiTests(WebChatApiFixture fixture) : IClassFixture<WebChatApiFixture>
{
    private const string ChatRoot = "/api/public/webchat";
    private sealed record StartedConversation(Guid ConversationId);
    private sealed record Member(Guid UserId);
    private sealed record FilteredRow(Guid Id);
    private sealed record FilteredInbox(int Total, FilteredRow[] Items);

    [Fact]
    public async Task Routing_reason_filters_before_count_and_pagination_and_removes_assigned_rows()
    {
        var (owner, tenant, _) = await fixture.CreateOwnerAsync();
        var (key, _) = await WebChatApiFixture.PublishChatAsync(owner, tenant, "Routing");
        fixture.ResetGenerator().Reply = "Received.";
        var (general, guest) = await StartVisitorConversationAsync(key, "Hello");
        var root = $"/api/tenants/{tenant}/conversations";
        var hours = new { enabled = true, shifts = Array.Empty<object>(), afterHoursRoleId = (Guid?)null };
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PutAsJsonAsync(WebChatApiFixture.Relative(root + "/routing/hours"), hours)).StatusCode);
        var (first, _) = await StartVisitorConversationAsync(key, "firstnight");
        var (second, _) = await StartVisitorConversationAsync(key, "secondnight");
        async Task<FilteredInbox> List(string query) =>
            (await owner.GetFromJsonAsync<FilteredInbox>(WebChatApiFixture.Relative(root + "?" + query)))!;

        const string night = "unassignedReason=noOnCallTeam";
        var page1 = await List(night + "&pageSize=1&page=1");
        var page2 = await List(night + "&pageSize=1&page=2");
        Assert.Equal(2, page1.Total);
        Assert.Equal(2, page2.Total);
        Assert.Equal(new[] { first.ConversationId, second.ConversationId }.Order(),
            new[] { Assert.Single(page1.Items).Id, Assert.Single(page2.Items).Id }.Order());
        Assert.Equal(first.ConversationId, Assert.Single((await List(night + "&channel=WebChat&search=firstnight")).Items).Id);
        Assert.Equal(0, (await List(night + "&channel=Instagram")).Total);
        Assert.Equal(general.ConversationId, Assert.Single((await List("unassignedReason=noMatchingRule")).Items).Id);
        Assert.Empty((await List("unassignedReason=noEligibleMember")).Items);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync(WebChatApiFixture.Relative(root + "?unassignedReason=typo"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync(WebChatApiFixture.Relative(root + "?" + night + "&status=Closed"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(WebChatApiFixture.Relative(root + "?" + night))).StatusCode);
        var (other, otherTenant, _) = await fixture.CreateOwnerAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(WebChatApiFixture.Relative(root + "?" + night))).StatusCode);
        var foreign = await other.GetFromJsonAsync<FilteredInbox>(WebChatApiFixture.Relative($"/api/tenants/{otherTenant}/conversations?" + night));
        Assert.Empty(foreign!.Items);

        var member = Assert.Single((await owner.GetFromJsonAsync<Member[]>(WebChatApiFixture.Relative(root + "/assignees")))!);
        var detail = await owner.GetAsync(WebChatApiFixture.Relative($"{root}/{first.ConversationId}"));
        detail.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Put, WebChatApiFixture.Relative($"{root}/{first.ConversationId}/assignment"))
        {
            Content = JsonContent.Create(new { member = member.UserId }),
        };
        request.Headers.IfMatch.Add(detail.Headers.ETag!);
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(request)).StatusCode);
        var remaining = await List(night);
        Assert.Equal(1, remaining.Total);
        Assert.Equal(second.ConversationId, Assert.Single(remaining.Items).Id);
    }

    private async Task<(StartedConversation Conversation, HttpClient Visitor)> StartVisitorConversationAsync(string key, string question)
    {
        HttpClient visitor = await fixture.CreateVisitorAsync();
        HttpResponseMessage started = await visitor.PostAsync(
            WebChatApiFixture.Relative($"{ChatRoot}/{key}/conversations"),
            content: null);

        StartedConversation conversation =
            (await started.Content.ReadFromJsonAsync<StartedConversation>())!;

        var sent = await visitor.PostAsJsonAsync(
            WebChatApiFixture.Relative(
                $"{ChatRoot}/conversations/{conversation.ConversationId}/messages"),
            new { clientMessageId = "m1", text = question });
        sent.EnsureSuccessStatusCode();
        return (conversation, visitor);
    }
}
