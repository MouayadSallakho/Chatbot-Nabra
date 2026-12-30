using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Net;
using System.Net.Http.Json;

namespace OmniAI.Api.IntegrationTests.WebChat;

/// <summary>
/// The embedded widget's own routes, over HTTP.
/// </summary>
/// <remarks>
/// <para>
/// <strong>No cookie is involved anywhere in this file, and that is the
/// point.</strong> A widget on somebody else's website is a third-party context,
/// where cookies are blocked by default in every current browser. The credential
/// travels in a header the iframe sets explicitly, so the widget behaves
/// identically whether or not third-party cookies exist.
/// </para>
/// <para>
/// <strong>The custom header is also the CSRF defence.</strong> It is not on the
/// CORS safelist, so a browser must preflight it — and this API answers no
/// preflight from any website. Combined with a credential that is not ambient,
/// there is nothing for a forged cross-site request to ride on.
/// </para>
/// </remarks>
public sealed class EmbeddedChatApiTests(WebChatApiFixture fixture)
    : IClassFixture<WebChatApiFixture>
{
    private const string OriginHeader = "X-OmniAI-Embed-Origin";
    private const string SessionHeader = "X-OmniAI-Embed-Session";
    private const string Website = "https://www.example.com";
    private const string OtherWebsite = "https://other.example.com";

    private static Uri Embed(string path) =>
        WebChatApiFixture.Relative($"/api/public/embed{path}");

    private sealed record ConfigPayload(
        string AgentName,
        bool IsAvailable,
        string? Greeting,
        string AccentColor,
        string LauncherPosition,
        string Theme);

    private sealed record StartedPayload(Guid ConversationId, string AgentName, string Credential);

    private sealed record MessagePayload(Guid Id, string Sender, string Text);

    private sealed record TurnPayload(MessagePayload CustomerMessage, MessagePayload Reply);

    private sealed record ProtectedTurn(MessagePayload CustomerMessage, MessagePayload? Reply, string Handling);

    private sealed record PagePayload(IReadOnlyList<MessagePayload> Items, long? NextCursor, Guid? SubmittedMessageId);

    private sealed record ConversationListPayload(IReadOnlyList<object> Items);

    /// <summary>Publishes a chat endpoint and approves one website for its widget.</summary>
    private async Task<(HttpClient Owner, Guid TenantId, string PublicKey)> PublishWidgetAsync(
        string agentName,
        params string[] origins)
    {
        (HttpClient owner, Guid tenantId, _) = await fixture.CreateOwnerAsync();
        (string publicKey, Guid endpointId) =
            await WebChatApiFixture.PublishChatAsync(owner, tenantId, agentName);

        await ApproveAsync(owner, tenantId, endpointId, origins);

        return (owner, tenantId, publicKey);
    }

    /// <summary>Replaces the approved websites, conditionally as the API requires.</summary>
    private static async Task ApproveAsync(
        HttpClient owner,
        Guid tenantId,
        Guid endpointId,
        params string[] origins)
    {
        Uri widget = WebChatApiFixture.Relative(
            $"/api/tenants/{tenantId}/website-chat/{endpointId}/widget");

        HttpResponseMessage read = await owner.GetAsync(widget);

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);

        HttpRequestMessage write = new(HttpMethod.Put, widget)
        {
            Content = JsonContent.Create(
                new
                {
                    greeting = (string?)null,
                    accentColor = "#2563eb",
                    launcherPosition = "Right",
                    theme = "System",
                    allowedOrigins = origins,
                }),
        };

        write.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag?.ToString());

        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(write)).StatusCode);
    }

    /// <summary>A request from the widget, carrying the headers the widget carries.</summary>
    private static HttpRequestMessage Request(
        HttpMethod method,
        string path,
        string? origin,
        string? credential = null,
        object? body = null)
    {
        HttpRequestMessage request = new(method, Embed(path));

        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation(OriginHeader, origin);
        }

        if (credential is not null)
        {
            request.Headers.TryAddWithoutValidation(SessionHeader, credential);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    private static async Task<StartedPayload> StartAsync(
        HttpClient visitor,
        string publicKey,
        string origin)
    {
        HttpResponseMessage started = await visitor.SendAsync(
            Request(HttpMethod.Post, $"/{publicKey}/conversations", origin, body: new { }));

        Assert.Equal(HttpStatusCode.OK, started.StatusCode);

        return await started.Content.ReadFromJsonAsync<StartedPayload>()
            ?? throw new InvalidOperationException("No conversation was returned.");
    }

    [Fact]
    public async Task Natural_website_turns_save_each_part_but_deliver_one_reply_and_respect_staff_priority()
    {
        var (owner, workspace, _) = await fixture.CreateOwnerAsync();
        Guid agent = await WebChatApiFixture.CreateActiveAgentAsync(owner, workspace, "Natural");
        var (key, endpoint) = await WebChatApiFixture.PublishAgentAsync(owner, workspace, agent);
        await ApproveAsync(owner, workspace, endpoint, Website);
        Uri path = WebChatApiFixture.Relative($"/api/tenants/{workspace}/ai-agents/{agent}/experience");
        var initial = await owner.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        var original = Assert.IsType<System.Net.Http.Headers.EntityTagHeaderValue>(initial.Headers.ETag);
        var settings = new
        {
            mode = "natural", listeningMs = 1800, maxGroupMs = 4800, maxAddedMs = 2400,
            typingIndicator = true, splitReplies = false, bubbleGapMs = 600, language = "auto",
            dialect = "standard", tone = "friendly", length = "short", emoji = "none",
        };
        async Task<HttpResponseMessage> Save(object value)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(value) };
            request.Headers.IfMatch.Add(original);
            return await owner.SendAsync(request);
        }
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await owner.PutAsJsonAsync(path, settings)).StatusCode);
        using var invalid = await Save(settings with { listeningMs = 9000 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var problem = await invalid.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ai-agents.experience.invalid", problem.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Save(settings)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Save(settings)).StatusCode);
        var (other, _, _) = await fixture.CreateOwnerAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path)).StatusCode);

        using var visitor = fixture.CreateClient();
        var config = await visitor.SendAsync(Request(HttpMethod.Get, $"/{key}", Website));
        var json = await config.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1800, json.GetProperty("pacing").GetProperty("listeningMs").GetInt32());
        Assert.False(json.GetProperty("pacing").TryGetProperty("tone", out _));
        var generator = fixture.ResetGenerator();
        var session = await StartAsync(visitor, key, Website);
        string messages = $"/conversations/{session.ConversationId}/messages";
        async Task<ProtectedTurn> Send(string id, string text)
        {
            using var response = await visitor.SendAsync(Request(HttpMethod.Post, messages, Website,
                session.Credential, new { clientMessageId = id, text }));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return Assert.IsType<ProtectedTurn>(await response.Content.ReadFromJsonAsync<ProtectedTurn>());
        }
        async Task<PagePayload> Read(int target)
        {
            for (int i = 0; i < 80; i++)
            {
                using var response = await visitor.SendAsync(Request(HttpMethod.Get, messages, Website, session.Credential));
                var page = Assert.IsType<PagePayload>(await response.Content.ReadFromJsonAsync<PagePayload>());
                if (page.Items.Count >= target) { return page; }
                await Task.Delay(25);
            }
            throw new TimeoutException("The persisted visitor message was not visible during the listening window.");
        }
        string last = Guid.NewGuid().ToString();
        var first = Send(Guid.NewGuid().ToString(), "مرحبا");
        await Read(1);
        var second = Send(Guid.NewGuid().ToString(), "ما هي ساعات");
        await Read(2);
        var third = Send(last, "العمل؟");
        var turns = await Task.WhenAll(first, second, third);
        Assert.Null(turns[0].Reply);
        Assert.Null(turns[1].Reply);
        Assert.NotNull(turns[2].Reply);
        Assert.Equal(turns[2], await Send(last, "العمل؟"));
        Assert.Equal(1, generator.Calls);
        var history = await Read(4);
        Assert.Equal(["Customer", "Customer", "Customer", "AiAgent"], history.Items.Select(m => m.Sender));

        var pending = Send(Guid.NewGuid().ToString(), "Can someone help?");
        await Read(5);
        var human = await Send(Guid.NewGuid().ToString(), "بدي موظف");
        Assert.Equal("Human", human.Handling);
        Assert.Null((await pending).Reply);
        Assert.Equal(1, generator.Calls);
        Assert.Equal(6, (await Read(6)).Items.Count);
        var result = await owner.GetFromJsonAsync<JsonElement>(path);
        var metric = Assert.Single(result.GetProperty("metrics").EnumerateArray());
        Assert.Equal("natural", metric.GetProperty("mode").GetString());
        Assert.Equal(5, metric.GetProperty("messages").GetInt32());
        Assert.Equal(1, metric.GetProperty("replies").GetInt32());
        Assert.Equal(2, metric.GetProperty("grouped").GetInt32());
        Assert.Equal(1, metric.GetProperty("conversations").GetInt32());
        Assert.True(metric.GetProperty("meanReplyMs").GetInt32() >= 1600);
        Assert.Contains("warm and conversational", generator.LastRequest!.Instructions, StringComparison.Ordinal);

        // A failed attempt remains in the staff transcript, but never becomes
        // a duplicate prompt when the visitor asks again with a fresh key.
        var reconnect = await StartAsync(visitor, key, Website);
        messages = $"/conversations/{reconnect.ConversationId}/messages";
        session = reconnect;
        const string retryText = "When does the lab open?";
        generator.PretendUnavailable = true;
        try
        {
            using var failed = await visitor.SendAsync(Request(HttpMethod.Post, messages, Website,
                reconnect.Credential, new { clientMessageId = Guid.NewGuid().ToString(), text = retryText }));
            Assert.False(failed.IsSuccessStatusCode);
        }
        finally
        {
            generator.PretendUnavailable = false;
        }
        Assert.NotNull((await Send(Guid.NewGuid().ToString(), retryText)).Reply);
        Assert.Single(generator.LastRequest!.Turns);
        Assert.Equal(["Customer", "Customer", "AiAgent"], (await Read(3)).Items.Select(m => m.Sender));
    }

    [Fact]
    public async Task Approved_website_answers_and_staff_requests_never_call_the_provider_or_leak_to_another_agent()
    {
        var (owner, workspace, _) = await fixture.CreateOwnerAsync();
        Guid agent = await WebChatApiFixture.CreateActiveAgentAsync(owner, workspace, "Lab");
        var (key, endpoint) = await WebChatApiFixture.PublishAgentAsync(owner, workspace, agent);
        await ApproveAsync(owner, workspace, endpoint, Website);
        var configuration = fixture.Services.GetRequiredService<IConfiguration>();
        const string prefix = "WebsiteFaq:Profiles:0:";
        var settings = new Dictionary<string, string>
        {
            ["WorkspaceId"] = workspace.ToString(),
            ["AgentId"] = agent.ToString(),
            ["Answers:0:Question"] = "ما هي ساعات العمل؟",
            ["Answers:0:Answer"] = "الساعات التجريبية من ٩ إلى ٤.",
        };
        using var visitor = fixture.CreateClient();
        var generator = fixture.ResetGenerator();

        async Task<ProtectedTurn> Send(StartedPayload chat, string text, string id)
        {
            var result = await visitor.SendAsync(Request(
                HttpMethod.Post, $"/conversations/{chat.ConversationId}/messages", Website, chat.Credential,
                new { clientMessageId = id, text }));
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            return Assert.IsType<ProtectedTurn>(await result.Content.ReadFromJsonAsync<ProtectedTurn>());
        }

        try
        {
            foreach (var setting in settings)
            {
                configuration[prefix + setting.Key] = setting.Value;
            }

            var session = await StartAsync(visitor, key, Website);
            var first = await Send(session, settings["Answers:0:Question"], Guid.NewGuid().ToString());
            Assert.Equal(settings["Answers:0:Answer"], first.Reply?.Text);
            var id = Guid.NewGuid().ToString();
            var handoff = await Send(session, "بدي موظف", id);
            Assert.Null(handoff.Reply);
            Assert.Equal("Human", handoff.Handling);
            Assert.Equal(handoff, await Send(session, "بدي موظف", id));
            var after = await Send(session, settings["Answers:0:Question"], Guid.NewGuid().ToString());
            Assert.Null(after.Reply);
            Assert.Equal("Human", after.Handling);
            var query = Request(HttpMethod.Get, $"/conversations/{session.ConversationId}/messages", Website, session.Credential);
            query.Headers.Add("X-Client-Message-Id", id);
            var history = await (await visitor.SendAsync(query)).Content.ReadFromJsonAsync<PagePayload>();
            Assert.NotNull(history);
            Assert.Equal(4, history.Items.Count);
            Assert.Equal(handoff.CustomerMessage.Id, history.SubmittedMessageId);
            var guest = await StartAsync(visitor, key, Website);
            var unknown = await Send(guest, "Where is my case?", Guid.NewGuid().ToString());
            Assert.Null(unknown.Reply);
            Assert.Equal("Human", unknown.Handling);
            Assert.Equal(0, generator.Calls);
            var queue = await owner.GetFromJsonAsync<JsonElement[]>(
                WebChatApiFixture.Relative($"/api/tenants/{workspace}/conversations/quality"));
            Assert.NotNull(queue);
            Assert.Equal(2, queue.Length);
            Assert.All(queue, row => Assert.Equal("Team", row.GetProperty("reason").GetString()));
            Assert.Contains(queue, row => row.GetProperty("conversationId").GetGuid() == guest.ConversationId);

            var (normalKey, normalEndpoint) = await WebChatApiFixture.PublishChatAsync(owner, workspace, "Ordinary");
            await ApproveAsync(owner, workspace, normalEndpoint, Website);
            var normal = await StartAsync(visitor, normalKey, Website);
            var other = await Send(normal, settings["Answers:0:Question"], Guid.NewGuid().ToString());
            Assert.NotNull(other.Reply);
            Assert.NotEqual(settings["Answers:0:Answer"], other.Reply.Text);
            Assert.Equal(1, generator.Calls);
        }
        finally
        {
            foreach (string name in settings.Keys)
            {
                configuration[prefix + name] = null;
            }
        }
    }

    [Fact]
    public async Task Feedback_requires_the_right_visitor_and_reply_and_only_appears_in_its_workspace()
    {
        var (owner, tenant, key) = await PublishWidgetAsync("Rated", Website);
        fixture.ResetGenerator();
        using var visitor = fixture.CreateClient();
        var session = await StartAsync(visitor, key, Website);
        var other = await StartAsync(visitor, key, Website);
        var send = await visitor.SendAsync(Request(HttpMethod.Post, $"/conversations/{session.ConversationId}/messages",
            Website, session.Credential, new { clientMessageId = Guid.NewGuid().ToString(), text = "Hello" }));
        var turn = await send.Content.ReadFromJsonAsync<TurnPayload>();
        Assert.NotNull(turn);

        async Task<HttpStatusCode> Rate(StartedPayload chat, Guid messageId, bool helpful, string? credential = null) =>
            (await visitor.SendAsync(Request(HttpMethod.Post, $"/conversations/{chat.ConversationId}/feedback",
                Website, credential ?? chat.Credential, new { messageId, helpful }))).StatusCode;

        Assert.Equal(HttpStatusCode.NotFound, await Rate(session, turn.Reply.Id, false, other.Credential));
        Assert.Equal(HttpStatusCode.NotFound, await Rate(other, turn.Reply.Id, false));
        Assert.Equal(HttpStatusCode.NotFound, await Rate(session, turn.CustomerMessage.Id, false));
        Assert.Equal(HttpStatusCode.NoContent, await Rate(session, turn.Reply.Id, false));
        Assert.Equal(HttpStatusCode.NoContent, await Rate(session, turn.Reply.Id, false));
        var url = WebChatApiFixture.Relative($"/api/tenants/{tenant}/conversations/quality");
        var queue = await owner.GetFromJsonAsync<JsonElement[]>(url);
        var item = Assert.Single(Assert.IsType<JsonElement[]>(queue));
        Assert.Equal(session.ConversationId, item.GetProperty("conversationId").GetGuid());
        Assert.Equal("Unhelpful", item.GetProperty("reason").GetString());
        var (stranger, _, _) = await fixture.CreateOwnerAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await Rate(session, turn.Reply.Id, true));
        Assert.Empty(Assert.IsType<JsonElement[]>(await owner.GetFromJsonAsync<JsonElement[]>(url)));
        Assert.Equal(1, fixture.Generator.Calls);
    }

    // ---- Who may run the widget ------------------------------------------

    [Fact]
    public async Task An_approved_website_is_told_what_to_render()
    {
        (_, _, string publicKey) = await PublishWidgetAsync("Embed ok", Website);

        HttpClient visitor = fixture.CreateClient();

        HttpResponseMessage response = await visitor.SendAsync(
            Request(HttpMethod.Get, $"/{publicKey}", Website));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        ConfigPayload? config = await response.Content.ReadFromJsonAsync<ConfigPayload>();

        Assert.NotNull(config);
        Assert.True(config.IsAvailable);
        Assert.Equal("Embed ok", config.AgentName);
        Assert.Equal("#2563eb", config.AccentColor);

        // Never cached: what a widget may do can change at any moment.
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OtherWebsite)]
    [InlineData("https://evil.www.example.com")]
    [InlineData("http://www.example.com")]
    [InlineData("null")]
    [InlineData("not-an-origin")]
    public async Task Anything_but_an_approved_website_gets_the_same_not_found(string? origin)
    {
        // One answer for every reason. Telling them apart would let somebody
        // holding a public key — which is in the customer's own HTML — discover
        // which websites a workspace has authorised.
        (_, _, string publicKey) = await PublishWidgetAsync("Embed refused", Website);

        HttpClient visitor = fixture.CreateClient();

        HttpResponseMessage response = await visitor.SendAsync(
            Request(HttpMethod.Get, $"/{publicKey}", origin));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task An_unknown_key_is_indistinguishable_from_an_unapproved_website()
    {
        HttpClient visitor = fixture.CreateClient();

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await visitor.SendAsync(
                Request(HttpMethod.Get, $"/{new string('z', 22)}", Website))).StatusCode);
    }

    [Fact]
    public async Task Removing_a_website_stops_the_widget_at_once()
    {
        (HttpClient owner, Guid tenantId, _) = await fixture.CreateOwnerAsync();
        (string publicKey, Guid endpointId) =
            await WebChatApiFixture.PublishChatAsync(owner, tenantId, "Embed revoked");

        await ApproveAsync(owner, tenantId, endpointId, Website);

        HttpClient visitor = fixture.CreateClient();

        StartedPayload started = await StartAsync(visitor, publicKey, Website);

        await ApproveAsync(owner, tenantId, endpointId, OtherWebsite);

        // The session is still valid and has not expired. What changed is the
        // allowlist, and it is re-read on every turn rather than trusted from the
        // session that was opened earlier.
        HttpResponseMessage refused = await visitor.SendAsync(
            Request(
                HttpMethod.Get,
                $"/conversations/{started.ConversationId}/messages",
                Website,
                started.Credential));

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
    }

    // ---- Nothing is created until somebody speaks -------------------------

    [Fact]
    public async Task Loading_a_customers_page_creates_no_conversation()
    {
        (HttpClient owner, Guid tenantId, string publicKey) =
            await PublishWidgetAsync("Embed lazy", Website);

        HttpClient visitor = fixture.CreateClient();

        // A page load, a reload, and a visitor opening the launcher all end here.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Assert.Equal(
                HttpStatusCode.OK,
                (await visitor.SendAsync(Request(HttpMethod.Get, $"/{publicKey}", Website)))
                    .StatusCode);
        }

        ConversationListPayload? conversations = await owner
            .GetFromJsonAsync<ConversationListPayload>(
                WebChatApiFixture.Relative($"/api/tenants/{tenantId}/conversations"));

        Assert.NotNull(conversations);
        Assert.Empty(conversations.Items);
    }

    // ---- The credential ---------------------------------------------------

    [Fact]
    public async Task Starting_returns_the_credential_in_the_body_and_sets_no_cookie()
    {
        (_, _, string publicKey) = await PublishWidgetAsync("Embed credential", Website);

        HttpClient visitor = fixture.CreateClient();

        HttpResponseMessage started = await visitor.SendAsync(
            Request(HttpMethod.Post, $"/{publicKey}/conversations", Website, body: new { }));

        Assert.Equal(HttpStatusCode.OK, started.StatusCode);

        // Not a cookie, because a third-party cookie would be blocked by default
        // in every current browser and the widget would silently stop working.
        Assert.False(started.Headers.Contains("Set-Cookie"));

        // The one and only time it crosses the wire, and never cached.
        Assert.Equal("no-store", started.Headers.CacheControl?.ToString());

        StartedPayload? payload = await started.Content.ReadFromJsonAsync<StartedPayload>();

        Assert.NotNull(payload);
        Assert.NotEmpty(payload.Credential);
    }

    [Fact]
    public async Task A_conversation_id_without_the_credential_reads_nothing()
    {
        (_, _, string publicKey) = await PublishWidgetAsync("Embed id only", Website);

        HttpClient visitor = fixture.CreateClient();

        StartedPayload started = await StartAsync(visitor, publicKey, Website);

        foreach (string? credential in new[] { null, "", new string('a', 43) })
        {
            HttpResponseMessage refused = await visitor.SendAsync(
                Request(
                    HttpMethod.Get,
                    $"/conversations/{started.ConversationId}/messages",
                    Website,
                    credential));

            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }
    }

    // ---- The wall between the two transports ------------------------------

    [Fact]
    public async Task An_embedded_credential_does_not_open_the_hosted_routes()
    {
        (_, _, string publicKey) = await PublishWidgetAsync("Embed to hosted", Website);

        HttpClient visitor = fixture.CreateClient();

        StartedPayload started = await StartAsync(visitor, publicKey, Website);

        // The hosted routes authenticate with a cookie. Presenting the embedded
        // credential as one would make the cookie's protections optional.
        HttpRequestMessage hosted = new(
            HttpMethod.Get,
            WebChatApiFixture.Relative(
                $"/api/public/webchat/conversations/{started.ConversationId}/messages"));

        hosted.Headers.TryAddWithoutValidation(
            "Cookie",
            $"omniai.webchat={started.Credential}");

        Assert.Equal(HttpStatusCode.NotFound, (await visitor.SendAsync(hosted)).StatusCode);
    }

    [Fact]
    public async Task A_hosted_credential_does_not_open_the_embedded_routes()
    {
        (HttpClient owner, Guid tenantId, _) = await fixture.CreateOwnerAsync();
        (string publicKey, Guid endpointId) =
            await WebChatApiFixture.PublishChatAsync(owner, tenantId, "Hosted to embed");

        await ApproveAsync(owner, tenantId, endpointId, Website);

        // A hosted start needs the antiforgery token, because the hosted routes
        // authenticate with a cookie. The embedded routes below deliberately do
        // not: this same client makes them with no token at all.
        HttpClient visitor = await fixture.CreateVisitorAsync();

        HttpResponseMessage hostedStart = await visitor.PostAsync(
            WebChatApiFixture.Relative($"/api/public/webchat/{publicKey}/conversations"),
            content: null);

        Assert.Equal(HttpStatusCode.OK, hostedStart.StatusCode);

        StartedPayload? hosted = await hostedStart.Content.ReadFromJsonAsync<StartedPayload>();
        string? cookie = WebChatApiFixture.ReadCookie(hostedStart, "omniai.webchat");

        Assert.NotNull(hosted);
        Assert.NotNull(cookie);

        // The hosted secret, presented the embedded way.
        HttpResponseMessage refused = await visitor.SendAsync(
            Request(
                HttpMethod.Get,
                $"/conversations/{hosted.ConversationId}/messages",
                Website,
                cookie));

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
    }

    // ---- A whole turn, through the ordinary runtime ------------------------

    [Fact]
    public async Task An_embedded_turn_is_stored_and_answered_like_any_other()
    {
        (HttpClient owner, Guid tenantId, string publicKey) =
            await PublishWidgetAsync("Embed turn", Website);

        fixture.ResetGenerator();

        HttpClient visitor = fixture.CreateClient();

        StartedPayload started = await StartAsync(visitor, publicKey, Website);

        string submission = Guid.NewGuid().ToString();
        HttpResponseMessage sent = await visitor.SendAsync(
            Request(
                HttpMethod.Post,
                $"/conversations/{started.ConversationId}/messages",
                Website,
                started.Credential,
                new { clientMessageId = submission, text = "Where is my order?" }));

        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);

        TurnPayload? turn = await sent.Content.ReadFromJsonAsync<TurnPayload>();

        Assert.NotNull(turn);
        Assert.Equal("Where is my order?", turn.CustomerMessage.Text);
        Assert.Equal("AiAgent", turn.Reply.Sender);

        // A dropped HTTP response must not require sending a second message.
        HttpRequestMessage Receipt(StartedPayload session, string key)
        {
            var request = Request(HttpMethod.Get, $"/conversations/{session.ConversationId}/messages", Website, session.Credential);
            request.Headers.Add("X-Client-Message-Id", key);
            return request;
        }

        HttpResponseMessage read = await visitor.SendAsync(Receipt(started, submission));

        PagePayload? page = await read.Content.ReadFromJsonAsync<PagePayload>();

        Assert.NotNull(page);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal(turn.CustomerMessage.Id, page.SubmittedMessageId);
        Assert.True(read.Headers.CacheControl?.NoStore);

        HttpResponseMessage replay = await visitor.SendAsync(Request(
            HttpMethod.Post, $"/conversations/{started.ConversationId}/messages", Website, started.Credential,
            new { clientMessageId = submission, text = "Where is my order?" }));
        Assert.Equal(turn, await replay.Content.ReadFromJsonAsync<TurnPayload>());
        var afterReplay = await visitor.SendAsync(Receipt(started, Guid.NewGuid().ToString()));
        var unchanged = await afterReplay.Content.ReadFromJsonAsync<PagePayload>();
        Assert.NotNull(unchanged);
        Assert.Equal(2, unchanged.Items.Count);
        Assert.Null(unchanged.SubmittedMessageId);

        // And the workspace sees the conversation, exactly as for a hosted one.
        ConversationListPayload? conversations = await owner
            .GetFromJsonAsync<ConversationListPayload>(
                WebChatApiFixture.Relative($"/api/tenants/{tenantId}/conversations"));

        Assert.NotNull(conversations);
        Assert.Single(conversations.Items);

        var other = await StartAsync(visitor, publicKey, Website);
        var unrelated = await visitor.SendAsync(Receipt(other, submission));
        var isolated = await unrelated.Content.ReadFromJsonAsync<PagePayload>();
        Assert.NotNull(isolated);
        Assert.Null(isolated.SubmittedMessageId);
        Assert.Empty(isolated.Items);
    }

    [Fact]
    public async Task The_api_grants_no_website_cross_origin_read_access()
    {
        // A widget never calls this API from the customer's origin: it calls from
        // the OmniAI iframe, where it is same-origin. So no response here may
        // carry a cross-origin grant, and "*" least of all.
        (_, _, string publicKey) = await PublishWidgetAsync("Embed cors", Website);

        HttpClient visitor = fixture.CreateClient();

        HttpRequestMessage request = Request(HttpMethod.Get, $"/{publicKey}", Website);

        request.Headers.TryAddWithoutValidation("Origin", Website);

        HttpResponseMessage response = await visitor.SendAsync(request);

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }
}
