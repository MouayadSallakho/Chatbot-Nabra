using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using OmniAI.Application.WebChat;
using OmniAI.Application.WebChat.Hosted;

namespace OmniAI.Api.WebChat;

internal sealed class StockWaitlistCookie(
    IDataProtectionProvider protection, IWebChatAccessTokens tokens, IHostEnvironment environment, TimeProvider clock)
{
    private const string Name = "nabra.stock-waitlist";
    private static readonly TimeSpan AccessWindow = TimeSpan.FromDays(90);

    public WaitlistBrowserProof? Read(HttpContext http, string publicKey)
    {
        if (!http.Request.Cookies.TryGetValue(Name, out var cookie)) { return null; }
        try
        {
            var parts = Protector(publicKey).Unprotect(cookie).Split('.');
            if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out var id)
                || !DateTimeOffset.TryParseExact(parts[1], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expiresAt)
                || expiresAt <= clock.GetUtcNow() || tokens.Recognise(parts[2]) is not { } hash)
            {
                return null;
            }

            return new WaitlistBrowserProof(id, hash, expiresAt);
        }
        catch (CryptographicException) { return null; }
    }

    public void Issue(HttpContext http, string publicKey)
    {
        var expires = clock.GetUtcNow() + AccessWindow;
        var payload = string.Create(CultureInfo.InvariantCulture, $"{Guid.NewGuid():N}.{expires:yyyyMMddHHmmss}.{tokens.Create().Token}");
        http.Response.Cookies.Append(Name, Protector(publicKey).Protect(payload), new CookieOptions
        {
            HttpOnly = true,
            Secure = !environment.IsDevelopment(),
            SameSite = SameSiteMode.Lax,
            Path = $"/api/public/webchat/{publicKey}",
            Expires = expires,
            IsEssential = true,
        });
    }

    private IDataProtector Protector(string publicKey) => protection.CreateProtector("OmniAI.StockWaitlist.v1", publicKey);
}
