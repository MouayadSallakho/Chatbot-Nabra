using OmniAI.Application.Ai;
using OmniAI.Application.Ai.Usage;
using OmniAI.Application.Conversations.Persistence;
using OmniAI.Application.WebChat;
using OmniAI.Application.WebChat.Persistence;
using OmniAI.Application.WebChat.Protection;
using OmniAI.Domain.Ai;
using OmniAI.Domain.Conversations;

namespace OmniAI.Application.Conversations;

public sealed partial class CustomerTurnRunner
{
    /// <summary>
    /// Persist before listening. No lock is held during the listening interval,
    /// provider calls or display pacing. Every submission owns just its own turn;
    /// each decision to spend or publish checks the durable transcript again.
    /// </summary>
    private async Task<CustomerTurnOutcome> RunPacedAsync(
        CustomerTurn turn, WebPacing pacing, Func<CancellationToken, Task>? beforeGeneration, CancellationToken token)
    {
        long start = _clock.GetTimestamp();
        ConversationTurn opened;
        bool staff;
        await using (await _lock.AcquireAsync(turn.ConversationId.Value, token).ConfigureAwait(false))
        {
            var replay = await ReplayAsync(turn, token).ConfigureAwait(false);
            if (replay is not null) { return replay; }
            await RequireAccessAsync(pacing, token).ConfigureAwait(false);
            var handling = await _store.ReadHandlingAsync(turn.ConversationId, token).ConfigureAwait(false)
                ?? throw new WebChatUnavailableException();
            staff = handling == ConversationHandling.Human || WebsiteFaqPolicy.RequestsTeam(turn.Text)
                || WebPacing.RequestsTeam(turn.Text);
            opened = await (staff
                ? _store.BeginHumanTurnAsync(turn.ConversationId, turn.ClientMessageId, turn.Text, turn.SentAt, turn.Attachments, token)
                : _store.BeginTurnAsync(turn.ConversationId, turn.ClientMessageId, turn.Text, turn.SentAt, turn.Attachments, token))
                .ConfigureAwait(false) ?? throw new WebChatTurnInProgressException();
        }

        await Announce(turn, CancellationToken.None).ConfigureAwait(false);
        var customer = new ConversationMessageRef(opened.CustomerMessageId.Value, turn.Text, turn.SentAt, 0);
        if (staff)
        {
            return new CustomerTurnOutcome(customer, null, ConversationHandling.Human, WasReplay: false);
        }

        try
        {
            var result = await ListenAndReplyAsync(turn, pacing, beforeGeneration, start, opened, customer, token)
                .ConfigureAwait(false);
            await Announce(turn, CancellationToken.None).ConfigureAwait(false);
            return result;
        }
        catch (Exception) when (!opened.IsSettled)
        {
            // A disconnected tab cannot leave an accepted turn generating forever.
            // Failure is terminal for this key, even if a provider was already called.
            await _store.FailTurnAsync(opened, _clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            await Announce(turn, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<CustomerTurnOutcome> ListenAndReplyAsync(
        CustomerTurn turn, WebPacing pacing, Func<CancellationToken, Task>? beforeGeneration,
        long start, ConversationTurn opened, ConversationMessageRef customer, CancellationToken token)
    {
        var history = await _conversations.ListRecentMessagesAsync(turn.ConversationId, _context.MaxMessages + 1, token)
            .ConfigureAwait(false);
        var initial = await _store.ReadWebReplyControlAsync(turn.ConversationId, token).ConfigureAwait(false);
        if (history.Count == 0 || history[^1].Id != customer.Id)
        {
            return await SkipAsync(initial, interrupted: false).ConfigureAwait(false);
        }
        customer = customer with { IngestionSequence = history[^1].IngestionSequence };
        // The visitor may submit the same complete question under a fresh key
        // after a disconnect. Never concatenate it with the failed submission.
        history = pacing.ActiveHistory(history, Math.Max(initial.LastHandlingSequence, initial.LastFailedSequence));
        var window = pacing.Listen(history, _context);
        await WaitUntilAsync(window.WaitMs).ConfigureAwait(false);
        string? answer = null;

        CustomerTurn question;
        await using (await _lock.AcquireAsync(turn.ConversationId.Value, token).ConfigureAwait(false))
        {
            var state = await CheckAsync().ConfigureAwait(false);
            if (!Current(state))
            {
                return await SkipAsync(state, interrupted: false).ConfigureAwait(false);
            }
            // The previous request may have disconnected after this request
            // captured the transcript. Only shrink the original snapshot.
            TrimFailedPrefix(state);
            question = turn with { Text = window.Question };
            if (window.RequiresStaff) { return await FinishAsync(null).ConfigureAwait(false); }
            if (window.Question.Length == 0) { return await SkipAsync(state, interrupted: false).ConfigureAwait(false); }
            if (websiteFaq?.TryResolve(question, out answer) == true)
            {
                if (answer is null)
                {
                    return await FinishAsync(null).ConfigureAwait(false);
                }
            }
            else if (beforeGeneration is not null)
            {
                try
                {
                    // Meter just the winning submission, never the suppressed ones.
                    await beforeGeneration(token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is PublicChatRateLimitedException or PublicChatProtectionUnavailableException)
                {
                    // The visitor's message is already durable. Keep it with a
                    // person instead of losing it or making an unmetered call.
                    return await FinishAsync(null).ConfigureAwait(false);
                }
            }
        }

        if (answer is null)
        {
            // The immutable history avoids accidentally sending a newer message
            // under this turn's identity if a correction arrived during retrieval.
            var request = await BuildRequestAsync(question, token, history).ConfigureAwait(false);
            await using (await _lock.AcquireAsync(turn.ConversationId.Value, token).ConfigureAwait(false))
            {
                var state = await CheckAsync().ConfigureAwait(false);
                if (!Current(state))
                {
                    return await SkipAsync(state, interrupted: true).ConfigureAwait(false);
                }
                if (TrimFailedPrefix(state))
                {
                    if (window.Question.Length == 0) { return await SkipAsync(state, interrupted: true).ConfigureAwait(false); }
                    // Evidence retrieved for a different question is unsafe to
                    // reuse. Never issue another paid lookup on this submission.
                    if (request.Grounding.Count != 0) { return await FinishAsync(null).ConfigureAwait(false); }
                    request = AiTextGenerationRequest.Create(request.Instructions, _context.SelectTurns(history), []);
                }
            }
            var result = await _generator.GenerateAsync(
                request, AiUsageContext.For(turn.TenantId, AiUsagePurpose.ConversationGeneration), token)
                .ConfigureAwait(false);
            answer = result?.Text ?? throw new AiResponseInvalidException();
        }

        await WaitUntilAsync(window.TargetMs(answer.Length)).ConfigureAwait(false);
        await using (await _lock.AcquireAsync(turn.ConversationId.Value, token).ConfigureAwait(false))
        {
            await RequireAccessAsync(pacing, token).ConfigureAwait(false);
            return await FinishAsync(answer).ConfigureAwait(false);
        }

        async Task<WebReplyControl> CheckAsync()
        {
            await RequireAccessAsync(pacing, token).ConfigureAwait(false);
            return await _store.ReadWebReplyControlAsync(turn.ConversationId, token).ConfigureAwait(false);
        }

        bool Current(WebReplyControl state) => state.CanAnswer(opened.CustomerMessageId, customer.IngestionSequence);

        bool TrimFailedPrefix(WebReplyControl state)
        {
            if (state.LastFailedSequence < history[0].IngestionSequence) { return false; }
            history = pacing.ActiveHistory(history, state.LastFailedSequence);
            window = pacing.Listen(history, _context);
            return true;
        }

        async Task<CustomerTurnOutcome> SkipAsync(WebReplyControl state, bool interrupted)
        {
            await _store.SettleWithoutReplyAsync(opened, _clock.GetUtcNow(), CancellationToken.None)
                .ConfigureAwait(false);
            bool grouped = !interrupted && state.Open && state.Handling == ConversationHandling.Ai
                && state.NewestMessageId != opened.CustomerMessageId;
            return new CustomerTurnOutcome(customer, null, state.Handling, WasReplay: false,
                Grouped: grouped, Interrupted: interrupted);
        }

        async Task<CustomerTurnOutcome> FinishAsync(string? reply)
        {
            var result = await _store.FinishWebTurnAsync(
                opened, customer.IngestionSequence, reply, _clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            return new CustomerTurnOutcome(customer, result.Reply, result.Handling, WasReplay: false,
                Interrupted: result.Interrupted);
        }

        async Task WaitUntilAsync(int ms)
        {
            var delay = TimeSpan.FromMilliseconds(ms) - _clock.GetElapsedTime(start);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _clock, token).ConfigureAwait(false);
            }
        }
    }

    private static async Task RequireAccessAsync(WebPacing pacing, CancellationToken token)
    {
        if (pacing.StillServing is not null && !await pacing.StillServing(token).ConfigureAwait(false))
        {
            throw new WebChatUnavailableException();
        }
    }
}
