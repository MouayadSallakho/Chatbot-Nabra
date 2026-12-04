using System.Globalization;
using System.Text;

namespace OmniAI.Application.Conversations;

/// <summary>Recognizes explicit delivery and billing vocabulary in the first customer message.</summary>
public static class RoutingIntent
{
    public const string Delivery = "delivery";
    public const string Billing = "billing";

    private static readonly HashSet<string> DeliveryWords = new(StringComparer.Ordinal)
    {
        "delivery", "shipment", "parcel", "tracking", "shipping", "courier",
        "توصيل", "التوصيل", "بالتوصيل", "للتوصيل", "شحنة", "الشحنة", "شحنتي", "شحن", "الشحن", "التتبع",
    };

    private static readonly HashSet<string> BillingWords = new(StringComparer.Ordinal)
    {
        "invoice", "invoices", "billing", "refund", "payment", "charged", "receipt",
        "فاتورة", "الفاتورة", "بالفاتورة", "للفاتورة", "فاتورتي", "فواتير", "الفواتير", "دفع", "الدفع", "بالدفع", "ايصال",
    };

    private static readonly string[] DeliveryPhrases =
    [
        "وين صار طلبي", "وين طلبي", "اين طلبي", "متى يصل طلبي", "موعد وصول الطلب", "تتبع الطلب",
        "where is my order", "where s my order", "track my order", "order tracking", "my order arrive",
    ];

    private static bool HasWord(string[] words, HashSet<string> vocabulary) =>
        words.Any(word => vocabulary.Contains(word) ||
            (word.Length > 1 && word[0] is 'و' or 'ف' && vocabulary.Contains(word[1..])));

    public static string? Detect(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = new StringBuilder(text.Length + 2).Append(' ');
        foreach (char c in text)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c == 'ـ') { continue; }
            if (char.IsLetterOrDigit(c))
            {
                normalized.Append(c is 'أ' or 'إ' or 'آ' or 'ٱ' ? 'ا' : char.ToLowerInvariant(c));
            }
            else if (normalized[^1] != ' ') { normalized.Append(' '); }
        }
        normalized.Append(' ');
        string phrase = normalized.ToString();
        string[] words = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool delivery = HasWord(words, DeliveryWords) || DeliveryPhrases.Any(p => phrase.Contains(" " + p + " ", StringComparison.Ordinal));
        bool billing = HasWord(words, BillingWords);
        if (delivery == billing) { return null; }
        return delivery ? Delivery : Billing;
    }
}
