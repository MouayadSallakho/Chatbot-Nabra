using OmniAI.Application.Ai;
using OmniAI.Application.Ai.Usage;
using OmniAI.Application.Conversations.Persistence;
using OmniAI.Application.Knowledge;
using OmniAI.Application.WebChat;
using OmniAI.Application.WebChat.Persistence;
using OmniAI.Domain.AiAgents;
using OmniAI.Domain.Conversations;
using OmniAI.Domain.Tenants;
using OmniAI.Domain.Ai;

namespace OmniAI.Application.Conversations;

/// <summary>One customer turn, described without reference to any channel.</summary>
/// <param name="ClientMessageId">
/// The idempotency key. Website chat takes it from the browser; WhatsApp uses
/// Meta's message id, which serves the same purpose — the same value arriving
/// twice must produce one message and at most one generation.
/// </param>
public sealed record CustomerTurn(
    TenantId TenantId,
    ConversationId ConversationId,
    AiAgent Agent,
    ClientMessageId ClientMessageId,
    string Text,
    DateTimeOffset SentAt,
    string[]? Attachments = null,
    bool IsWebsite = false,
    WebPacing? Pacing = null);

/// <summary>What a customer turn produced.</summary>
/// <param name="CustomerMessage">The message the customer sent, as stored.</param>
/// <param name="Reply">
/// The published answer, or <see langword="null"/> for a staff turn, a
/// suppressed fragment, or a submission superseded by a newer message.
/// </param>
/// <param name="Handling">Who was answering when the turn ran.</param>
/// <param name="WasReplay">
/// <see langword="true"/> when this turn had already been settled and nothing
/// new was written. Channels use it to decide whether anything needs sending.
/// </param>
/// <param name="Grouped">Another submission won the listening interval.</param>
/// <param name="Interrupted">Generation or a pending reply lost ownership before publication.</param>
public sealed record CustomerTurnOutcome(
    ConversationMessageRef CustomerMessage,
    ConversationMessageRef? Reply,
    ConversationHandling Handling,
    bool WasReplay,
    bool Grouped = false,
    bool Interrupted = false);

/// <summary>
/// Runs one customer turn: store what they said, and answer it if the AI is the
/// one answering.
/// </summary>
/// <remarks>
/// <strong>This is the whole of the conversation runtime that is not about a
/// transport.</strong> It was extracted from the website chat handler when
/// WhatsApp arrived, rather than copied — a second pipeline would be a second
/// place for the advisory lock, the idempotency replay, the human-mode check and
/// the retrieval policy to drift, and the drift would show up as one channel
/// quietly spending money the other does not, or answering a conversation a
/// colleague had taken over.
/// <para>
/// <strong>What stays outside.</strong> Everything a channel knows and this does
/// not: credentials, origins, sessions, network-level flood limits, message-size
/// bounds, and how to deliver the answer. A channel authorises its caller,
/// resolves a conversation, and hands over a <see cref="CustomerTurn"/>.
/// </para>
/// <para>
/// <strong>The generation budget is a hook, not a dependency.</strong> Website
/// chat meters anonymous public traffic against Phase 16's per-workspace budget;
/// a WhatsApp message has already been paid for in a different sense and arrives
/// through a signed webhook. Both need <em>a</em> decision before spending, and
/// neither should be forced to adopt the other's. The caller passes what applies
/// to it, or nothing.
/// </para>
/// </remarks>
public sealed partial class CustomerTurnRunner(
    IWebChatRuntimeStore store,
    IConversationRepository conversations,
    IAiTextGenerator generator,
    IConversationLock conversationLock,
    IConversationRealtimeNotifier realtime,
    KnowledgeRetriever knowledge,
    ConversationContextPolicy context,
    TimeProvider clock,
    SupportActivity? supportActivity = null,
    WebsiteFaqPolicy? websiteFaq = null)
{
    private readonly IWebChatRuntimeStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    private readonly IConversationRepository _conversations =
        conversations ?? throw new ArgumentNullException(nameof(conversations));

    private readonly IAiTextGenerator _generator =
        generator ?? throw new ArgumentNullException(nameof(generator));

    private readonly IConversationLock _lock =
        conversationLock ?? throw new ArgumentNullException(nameof(conversationLock));

    private readonly IConversationRealtimeNotifier _realtime =
        realtime ?? throw new ArgumentNullException(nameof(realtime));

    private readonly KnowledgeRetriever _knowledge =
        knowledge ?? throw new ArgumentNullException(nameof(knowledge));

    private readonly ConversationContextPolicy _context =
        context ?? throw new ArgumentNullException(nameof(context));

    private readonly TimeProvider _clock =
        clock ?? throw new ArgumentNullException(nameof(clock));

    /// <summary>
    /// Stores the customer's message and, in AI mode, answers it.
    /// </summary>
    /// <param name="beforeGeneration">
    /// Run inside the conversation lock, past both idempotency checks, and only
    /// when the AI is going to be called. A channel that meters spending raises
    /// its own refusal from here; one that does not passes
    /// <see langword="null"/>.
    /// </param>
    /// <exception cref="WebChatTurnInProgressException">
    /// The same key is already being answered.
    /// </exception>
    /// <exception cref="WebChatTurnAlreadyFailedException">
    /// The same key already failed. It is not retried, because a reply costs
    /// money and may have been half-produced.
    /// </exception>
    public async Task<CustomerTurnOutcome> RunAsync(
        CustomerTurn turn,
        Func<CancellationToken, Task>? beforeGeneration = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(turn);
        using var activity = supportActivity?.Enter();

        // The cheap path for the overwhelmingly common duplicate: a redelivery
        // of something already answered. Settled without taking the lock, so a
        // repeat never queues behind a live turn.
        CustomerTurnOutcome? settled = await ReplayAsync(turn, cancellationToken)
            .ConfigureAwait(false);

        if (settled is not null)
        {
            return settled;
        }

        if (turn.IsWebsite && turn.Pacing is { } pacing)
        {
            return await RunPacedAsync(turn, pacing, beforeGeneration, cancellationToken)
                .ConfigureAwait(false);
        }

        await using IAsyncDisposable hold = await _lock
            .AcquireAsync(turn.ConversationId.Value, cancellationToken)
            .ConfigureAwait(false);

        // Asked again inside the lock. The first check raced with anything
        // already running; this one cannot, so two deliveries of one message can
        // never both call the provider.
        settled = await ReplayAsync(turn, cancellationToken).ConfigureAwait(false);

        if (settled is not null)
        {
            return settled;
        }

        // Who is answering, read inside the lock. Earlier would be reading a
        // value a takeover is free to change while this queues.
        ConversationHandling handling =
            await _store.ReadHandlingAsync(turn.ConversationId, cancellationToken)
                .ConfigureAwait(false)
            ?? ConversationHandling.Ai;

        bool answeredByAi = handling == ConversationHandling.Ai && turn.Text.Length > 0;

        // Only this server-selected web profile is allowed to bypass the normal generation
        // path. Decide under the ownership lock, after both replay checks, before any spend.
        string? faqReply = null;
        bool reviewedOnly = answeredByAi && turn.IsWebsite &&
            (WebsiteFaqPolicy.RequestsTeam(turn.Text) || websiteFaq?.TryResolve(turn, out faqReply) == true);
        if (reviewedOnly && faqReply is null)
        {
            ConversationTurn? waiting = await _store
                .BeginHumanTurnAsync(turn.ConversationId, turn.ClientMessageId, turn.Text, turn.SentAt, turn.Attachments, cancellationToken)
                .ConfigureAwait(false);

            if (waiting is null)
            {
                throw new WebChatTurnInProgressException();
            }

            await Announce(turn, CancellationToken.None).ConfigureAwait(false);
            return new CustomerTurnOutcome(
                new ConversationMessageRef(waiting.CustomerMessageId.Value, turn.Text, turn.SentAt, IngestionSequence: 0),
                Reply: null,
                ConversationHandling.Human,
                WasReplay: false);
        }

        if (answeredByAi && !reviewedOnly && beforeGeneration is not null)
        {
            // Before the customer's message is stored, so a refusal leaves no
            // trace: no message, no turn, nothing claiming a generation happened.
            await beforeGeneration(cancellationToken).ConfigureAwait(false);
        }

        DateTimeOffset now = _clock.GetUtcNow();

        // Committed before the provider is called. What the customer said is a
        // fact from the moment they said it, and it must outlive a failed reply.
        ConversationTurn? opened = await _store
            .BeginTurnAsync(
                turn.ConversationId,
                turn.ClientMessageId,
                turn.Text,
                turn.SentAt,
                turn.Attachments,
                cancellationToken)
            .ConfigureAwait(false);

        if (opened is null)
        {
            // The unique index refused it: a duplicate committed between the
            // check above and this write. Nothing spent, nothing stored.
            throw new WebChatTurnInProgressException();
        }

        ConversationMessageRef customer = new(
            opened.CustomerMessageId.Value,
            turn.Text,
            turn.SentAt,
            IngestionSequence: 0);

        if (!answeredByAi)
        {
            await _store
                .SettleWithoutReplyAsync(opened, _clock.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);

            await Announce(turn, cancellationToken).ConfigureAwait(false);

            return new CustomerTurnOutcome(
                customer,
                Reply: null,
                handling,
                WasReplay: false);
        }

        if (faqReply is not null)
        {
            ConversationMessageRef reply = await _store
                .CompleteTurnAsync(opened, faqReply, _clock.GetUtcNow(), CancellationToken.None)
                .ConfigureAwait(false);
            await Announce(turn, CancellationToken.None).ConfigureAwait(false);
            return new CustomerTurnOutcome(customer, reply, ConversationHandling.Ai, WasReplay: false);
        }

        // Phase 38.7a (BA-13): the message is stored and the AI is about to be
        // asked, which can take as long as the provider's timeout. An open inbox
        // is told now, so it shows the message and that no reply exists yet;
        // AnswerAsync announces again once the turn settles. Before the request
        // is built, because building it already calls the embedding provider.
        // Quietly and with no token: the message is committed, so neither a
        // broken backplane nor an abandoned request may undo or skip this. A
        // replay never gets here: both checks above return or refuse first.
        await Announce(turn, CancellationToken.None).ConfigureAwait(false);

        return await AnswerAsync(turn, opened, customer, now, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Produces the reply, and settles the turn either way.</summary>
    private async Task<CustomerTurnOutcome> AnswerAsync(
        CustomerTurn turn,
        ConversationTurn opened,
        ConversationMessageRef customer,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        AiTextGenerationResult result;

        try
        {
            // Inside the try, and that placement is the design: building the
            // request retrieves knowledge, which embeds the customer's message
            // through a paid provider that can fail. When it does, the turn has
            // to end up durably failed like any other provider failure.
            AiTextGenerationRequest request =
                await BuildRequestAsync(turn, cancellationToken).ConfigureAwait(false);

            result = await _generator
                .GenerateAsync(
                    request,

                    // The workspace comes from the turn being answered, not from
                    // whatever request happens to be in flight.
                    AiUsageContext.For(turn.TenantId, AiUsagePurpose.ConversationGeneration),
                    cancellationToken)
                .ConfigureAwait(false);

            if (result is null)
            {
                throw new AiResponseInvalidException();
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            await _store
                .FailTurnAsync(opened, _clock.GetUtcNow(), CancellationToken.None)
                .ConfigureAwait(false);

            // The turn is settled as failed, which an open inbox shows. This is
            // the second announcement of the attempt (the first followed the
            // stored message, Phase 38.7a); a replay of the same key is refused
            // before it reaches either. Quietly, and
            // with no token, so neither a broken backplane nor an abandoned
            // request can replace the failure the caller is about to see.
            await Announce(turn, CancellationToken.None).ConfigureAwait(false);

            throw;
        }

        ConversationMessageRef reply = await _store
            .CompleteTurnAsync(opened, result.Text, _clock.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);

        await Announce(turn, cancellationToken).ConfigureAwait(false);

        return new CustomerTurnOutcome(customer, reply, ConversationHandling.Ai, WasReplay: false);
    }

    /// <summary>
    /// Assembles the provider request from the agent's current configuration and
    /// the conversation so far.
    /// </summary>
    /// <remarks>
    /// Identical for every channel, which is the point. The instructions are read
    /// now rather than snapshotted; history is replayed in ingestion order and
    /// never sorted by time; retrieval is the ordinary knowledge runtime.
    /// </remarks>
    private async Task<AiTextGenerationRequest> BuildRequestAsync(
        CustomerTurn turn,
        CancellationToken cancellationToken,
        IReadOnlyList<ConversationMessageRecord>? snapshot = null)
    {
        IReadOnlyList<ConversationMessageRecord> history = snapshot ?? await _conversations
            .ListRecentMessagesAsync(
                turn.ConversationId,
                _context.MaxMessages + 1,
                cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<AiTurn> turns = _context.SelectTurns(history);

        if (turns.Count == 0)
        {
            throw new AiResponseInvalidException();
        }

        IReadOnlyList<KnowledgeExcerpt> excerpts = await _knowledge
            .RetrieveAsync(
                turn.TenantId,
                turn.Agent.Id,
                turn.Text,
                limit: null,
                AiUsagePurpose.ConversationRetrievalEmbedding,
                cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<GroundingItem> grounding =
            [.. excerpts.Select(excerpt => GroundingItem.Create(excerpt.DocumentTitle, excerpt.Text))];

        string instructions = turn.Agent.Instructions.Value;
        if (turn.IsWebsite && turn.Pacing?.StyleInstruction is { Length: > 0 } style
            && instructions.Length + style.Length + 2 <= AgentInstructions.MaxLength)
        {
            // Only a server-selected style directive belongs here. Neither a visitor
            // message nor a retrieved excerpt is ever promoted to instructions.
            instructions = string.Concat(instructions, "\n\n", style);
        }

        return AiTextGenerationRequest.Create(instructions, turns, grounding);
    }

    /// <summary>Replays a turn that is already settled, or answers null.</summary>
    private async Task<CustomerTurnOutcome?> ReplayAsync(
        CustomerTurn turn,
        CancellationToken cancellationToken)
    {
        ConversationTurn? existing = await _store
            .FindTurnAsync(turn.ConversationId, turn.ClientMessageId, cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            return null;
        }

        switch (existing.Status)
        {
            case ConversationTurnStatus.Completed:
                ConversationMessageRef? reply = await _store
                    .FindReplyAsync(existing, cancellationToken)
                    .ConfigureAwait(false);

                ConversationMessageRef? customer = await _store
                    .FindCustomerMessageAsync(existing, cancellationToken)
                    .ConfigureAwait(false);

                if (customer is null)
                {
                    // Every completed turn names the message that started it.
                    // Missing it means the rows have been tampered with.
                    throw new AiResponseInvalidException();
                }

                // A grouped website submission and a human turn both have no reply.
                // Never switch an AI chat to human mode on the strength of a retry.
                var handling = turn.IsWebsite && reply is null
                    ? await _store.ReadHandlingAsync(turn.ConversationId, cancellationToken).ConfigureAwait(false)
                        ?? ConversationHandling.Human
                    : reply is null ? ConversationHandling.Human : ConversationHandling.Ai;
                return new CustomerTurnOutcome(customer, reply, handling, WasReplay: true);

            case ConversationTurnStatus.Failed:
                throw new WebChatTurnAlreadyFailedException();

            default:
                throw new WebChatTurnInProgressException();
        }
    }

    private Task Announce(CustomerTurn turn, CancellationToken cancellationToken) =>
        _realtime.AnnounceQuietlyAsync(turn.TenantId, turn.ConversationId, cancellationToken);
}
