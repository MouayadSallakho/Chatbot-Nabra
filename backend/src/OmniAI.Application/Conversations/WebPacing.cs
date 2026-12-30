using OmniAI.Application.Conversations.Persistence;
using OmniAI.Domain.Conversations;

namespace OmniAI.Application.Conversations;

/// <summary>
/// Server-selected timing for a single website turn. Relative durations are measured
/// from admission, so time already spent listening, retrieving and generating counts.
/// </summary>
public sealed record WebPacing(
    int ListeningMs = 1200,
    int MaxGroupMs = 3000,
    int MaxAddedMs = 2500,
    string? StyleInstruction = null,
    Func<CancellationToken, Task<bool>>? StillServing = null)
{
    private static readonly string[] Pauses =
    [
        "لحظة", "لحظه", "دقيقة", "ثانية", "نسيت قلك", "لحظة لو سمحت",
        "one moment", "hold on", "one second", "just a second", "just a moment", "please wait",
    ];

    /// <summary>Exact low-information inputs. The staff inbox uses the same list to avoid false alarms.</summary>
    public static IReadOnlyList<string> NoReplyInputs { get; } = Array.AsReadOnly<string>(
        [".", "..", "...", "....", "…", "?", "؟", "??", "؟؟", "???", "؟؟؟", "!", "!!", "!!!", .. Pauses]);

    private static bool Pause(string text) => Pauses.Contains(text.Trim(), StringComparer.OrdinalIgnoreCase);

    private static bool Fragment(string text) => NoReplyInputs.Contains(text.Trim(), StringComparer.OrdinalIgnoreCase);

    internal static bool RequestsTeam(string text) =>
        text.Trim().TrimEnd('?', '؟', '.', '!').ToLowerInvariant() is
            "i need a human" or "talk to a person" or "talk to an agent" or "speak to a human"
            or "بدي موظف" or "بدي أحكي مع موظف" or "بدي احكي مع موظف" or "أريد التحدث مع موظف";

    private static bool Greeting(string text) => text.Trim().ToLowerInvariant() is
        "hi" or "hello" or "hey" or "مرحبا" or "مرحبًا" or "مرحباً" or "أهلا" or "هلا" or "السلام عليكم";

    private static bool Urgent(string text) =>
        text.Contains("عاجل", StringComparison.Ordinal) || text.Contains("طارئ", StringComparison.Ordinal)
        || text.Contains("شكوى", StringComparison.Ordinal) || text.Contains("مستعجل", StringComparison.Ordinal)
        || text.Contains("urgent", StringComparison.OrdinalIgnoreCase)
        || text.Contains("emergency", StringComparison.OrdinalIgnoreCase)
        || text.Contains("complaint", StringComparison.OrdinalIgnoreCase);

    internal readonly record struct Window(string Question, int WaitMs, int DisplayLimitMs, bool RequiresStaff = false)
    {
        internal int TargetMs(int answerLength) =>
            Math.Min(DisplayLimitMs, 1200 + Math.Min(800, Question.Length * 12) + Math.Min(1500, answerLength * 9));
    }

    /// <summary>
    /// Do not resurrect unfinished phrases from before a takeover, a deliberate
    /// pause or an abandoned burst. This fence applies to model history as well
    /// as the question used to look up knowledge. It never edits the transcript.
    /// </summary>
    internal IReadOnlyList<ConversationMessageRecord> ActiveHistory(
        IReadOnlyList<ConversationMessageRecord> history, long boundary)
    {
        var maxGap = TimeSpan.FromMilliseconds(Math.Clamp(MaxGroupMs, 0, 10000));
        bool pending = true;
        for (int i = history.Count - 2; i >= 0; i--)
        {
            var item = history[i];
            pending &= item.Sender == MessageSender.Customer;
            if (item.IngestionSequence <= boundary
                || (item.Sender == MessageSender.Customer && Pause(item.Text))
                || (pending && ListeningMs > 0 && (history[i + 1].SentAt - item.SentAt).Duration() > maxGap))
            {
                return history.Skip(i + 1).ToArray();
            }
        }
        return history;
    }

    /// <summary>
    /// Only the contiguous visitor tail after the most recent control change can
    /// form a question. History stays in ingestion order even if two requests raced.
    /// No text from an earlier reply or a teammate becomes part of an FAQ match.
    /// </summary>
    internal Window Listen(IReadOnlyList<ConversationMessageRecord> history, ConversationContextPolicy context)
    {
        var last = history[^1];
        int maxGroup = Math.Clamp(MaxGroupMs, 0, 10000);
        int start = history.Count - 1;
        if (ListeningMs > 0)
        {
            while (start > 0 && history[start - 1].Sender == MessageSender.Customer)
            {
                start--;
            }
        }

        // A trailing question mark can belong to the preceding words, but a dot
        // followed by a question mark is still noise. An explicit pause wins.
        int end = history.Count - 1;
        while (end >= start && Fragment(history[end].Text))
        {
            if (Pause(history[end].Text)) { return new Window(string.Empty, 0, 0); }
            end--;
        }

        if (end < start) { return new Window(string.Empty, 0, 0); }

        // Never allow a truncated tail to turn an unreviewed request into an
        // approved FAQ. The extra history row is an overflow sentinel.
        var group = history.Skip(start);
        if (history.Count - start > context.MaxMessages
            || group.Sum(item => item.Text.Length) > context.MaxTotalCharacters
            || group.Any(item => item.Attachments is { Length: > 0 }))
        {
            return new Window(string.Empty, 0, 0, RequiresStaff: true);
        }

        int first = start;
        while (first < end && (Greeting(history[first].Text) || Fragment(history[first].Text))) { first++; }

        var question = string.Join(" ", history.Skip(first).Take(end - first + 1).Select(item => item.Text));
        if (RequestsTeam(question)) { return new Window(question, 0, 0, RequiresStaff: true); }

        if (Urgent(question))
        {
            return new Window(question, 0, 0);
        }

        int age = (int)Math.Clamp((last.SentAt - history[start].SentAt).TotalMilliseconds, 0, maxGroup);
        int remaining = maxGroup - age;
        return new Window(question, Math.Clamp(ListeningMs, 0, remaining), Math.Clamp(MaxAddedMs, 0, remaining));
    }
}
