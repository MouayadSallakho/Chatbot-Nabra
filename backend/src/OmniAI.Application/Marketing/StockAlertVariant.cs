using OmniAI.Domain;

namespace OmniAI.Application.Marketing;

public static class StockAlertVariant
{
    public static string Normalize(string? value)
    {
        var key = value?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(key) || key.Length > 64 || key.Any(char.IsControl))
        {
            throw new DomainValidationException("A variant identifier must contain 1 to 64 printable characters.")
            {
                Code = "marketing.variant.invalid",
            };
        }
        return key;
    }
}
