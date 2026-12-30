using System.Collections.Frozen;
using System.Text;
using OmniAI.Domain.Conversations;

namespace OmniAI.Application.Conversations;

/// <summary>Server-owned, workspace/agent allowlist. The staff request is independent of it.</summary>
public sealed class WebsiteFaqOptions
{
    public const string SectionName = "WebsiteFaq";
    public WebsiteFaqProfile[] Profiles { get; set; } = [];
}

public sealed class WebsiteFaqProfile
{
    public Guid WorkspaceId { get; set; }
    public Guid AgentId { get; set; }
    public WebsiteFaqAnswer[] Answers { get; set; } = [];
}

public sealed class WebsiteFaqAnswer
{
    public string Question { get; set; } = string.Empty;
    public string Answer { get; set; } = string.Empty;
}

/// <summary>
/// A private website rehearsal can be limited to a lab's reviewed public FAQ.
/// The only automated path returns a configured answer verbatim. Unknown phrases,
/// extra clauses, missing evidence and conflicting entries all require the team.
/// Neither history, indexed text nor the visitor can extend this permission.
/// </summary>
public sealed class WebsiteFaqPolicy
{
    private readonly bool _reviewedOnly;
    private readonly FrozenDictionary<(Guid Workspace, Guid Agent), FrozenDictionary<string, string?>> _profiles;

    public WebsiteFaqPolicy(WebsiteFaqOptions options, bool reviewedOnly = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        _reviewedOnly = reviewedOnly;
        Dictionary<(Guid Workspace, Guid Agent), FrozenDictionary<string, string?>> profiles = [];
        foreach (var profile in options.Profiles)
        {
            // A cleared configuration row can survive as an empty object after reload.
            if (profile.WorkspaceId == Guid.Empty && profile.AgentId == Guid.Empty &&
                profile.Answers.All(a => string.IsNullOrWhiteSpace(a.Question) && string.IsNullOrWhiteSpace(a.Answer)))
            {
                continue;
            }

            if (profile.WorkspaceId == Guid.Empty || profile.AgentId == Guid.Empty)
            {
                throw new ArgumentException("Website FAQ profiles require both workspace and agent IDs.", nameof(options));
            }

            Dictionary<string, string?> approved = new(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in profile.Answers)
            {
                string key = QuestionKey(entry.Question);
                string answer = entry.Answer.Trim();
                if (key.Length == 0 || answer.Length == 0 || answer.Length > Message.MaxTextLength)
                {
                    throw new ArgumentException("Website FAQ entries require a question and a valid reply.", nameof(options));
                }

                // An edit to one copy must never make config ordering decide the customer's price.
                if (approved.TryGetValue(key, out string? previous) && previous != answer)
                {
                    approved[key] = null;
                }
                else
                {
                    approved[key] = answer;
                }
            }

            if (!profiles.TryAdd((profile.WorkspaceId, profile.AgentId), approved.ToFrozenDictionary(approved.Comparer)))
            {
                throw new ArgumentException("Website FAQ profiles must be unique per workspace and agent.", nameof(options));
            }
        }

        _profiles = profiles.ToFrozenDictionary();
    }

    /// <summary>False means ordinary runtime. True with no answer requires staff handling.</summary>
    internal bool TryResolve(CustomerTurn turn, out string? approvedAnswer)
    {
        approvedAnswer = null;
        if (!_profiles.TryGetValue((turn.TenantId.Value, turn.Agent.Id.Value), out var entries))
        {
            // Dedicated pilot hosts must never fall back to generation while a profile is
            // being added, temporarily absent or incorrectly mapped to a different agent.
            return _reviewedOnly;
        }

        if (turn.TenantId == turn.Agent.TenantId && turn.Attachments is not { Length: > 0 })
        {
            entries.TryGetValue(QuestionKey(turn.Text), out approvedAnswer);
        }
        return true;
    }

    // The widget exposes exactly these two commands. Do not broaden this into
    // keyword matching on unconfigured agents or other channels.
    internal static bool RequestsTeam(string text) => text.Trim() is "بدي موظف" or "I need a human";

    private static string QuestionKey(string text)
    {
        // Keep identifiers, amounts, words and order intact. No partial or nearest match.
        string normalized = text.Normalize(NormalizationForm.FormC).TrimEnd('?', '؟', '.', '!', ' ');
        return string.Join(' ', normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
