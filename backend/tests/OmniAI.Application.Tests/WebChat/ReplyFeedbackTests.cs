using OmniAI.Application.Conversations;
using OmniAI.Application.WebChat.Hosted;
using OmniAI.Application.WebChat.Protection;
using OmniAI.Domain.WebChat;
using OmniAI.Testing;

namespace OmniAI.Application.Tests.WebChat;

public sealed class ReplyFeedbackTests
{
    [Theory]
    [InlineData(WebChatClientMode.Hosted)]
    [InlineData(WebChatClientMode.Embedded)]
    public async Task Feedback_requires_the_public_write_allowance_before_persistence(WebChatClientMode mode)
    {
        var harness = Harness.Build();
        var session = await harness.StartAsync();
        var clock = new FixedTimeProvider(Harness.Noon);
        var access = new PublicWebChatAccess(harness.World, harness.World, harness.Tokens, clock);
        var store = new CountingStore();
        var handler = new RateReplyHandler(access, store, harness.Protection, clock);
        var vote = new RateReply(Guid.NewGuid(), true);
        harness.Protection.Request = PublicChatDecision.Reject(TimeSpan.FromSeconds(15));

        await Assert.ThrowsAsync<PublicChatRateLimitedException>(() => handler.HandleAsync(
            session.Conversation.ConversationId, session.AccessToken, mode, Harness.Visitor, vote, CancellationToken.None));
        Assert.Equal(0, store.Writes);
    }

    private sealed class CountingStore : ISupportQualityStore
    {
        public int Writes { get; private set; }

        public Task<bool> RateAsync(Guid conversation, Guid message, bool helpful, DateTimeOffset now, CancellationToken token)
        {
            Writes++;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<QualityItem>> QueueAsync(Guid tenant, DateTimeOffset now, CancellationToken token)
            => throw new NotSupportedException();
    }
}
