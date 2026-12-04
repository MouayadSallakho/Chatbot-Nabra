using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OmniAI.Application.Marketing;
using OmniAI.Application.Marketing.Journeys;

namespace OmniAI.Api.Marketing;

internal static class MarketingMerchantEndpoints
{
    private const int MaxBodyBytes = 32768;
    internal sealed record MerchantEventResponse(bool Recorded);
    internal static void MapMerchantEvents(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/api/sources/marketing/{tenantId:guid}/events", ReceiveAsync)
            .WithName("SignedMarketingMerchantEvent").Produces<MerchantEventResponse>()
            .Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound).Produces(StatusCodes.Status413PayloadTooLarge);

    private static async Task<IResult> ReceiveAsync(Guid tenantId, HttpRequest request, IConfiguration configuration,
        ICampaignStudio studio, TimeProvider clock, CancellationToken token)
    {
        var configured = configuration[$"Marketing:EventSources:{tenantId:D}:KeyBase64"];
        if (string.IsNullOrEmpty(configured)) { return Results.NotFound(); }
        var timestamp = request.Headers["X-Nabra-Timestamp"].ToString();
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds)
            || seconds < clock.GetUtcNow().ToUnixTimeSeconds() - 300 || seconds > clock.GetUtcNow().ToUnixTimeSeconds() + 300) { return Results.Unauthorized(); }
        var signature = request.Headers["X-Nabra-Signature"].ToString();
        if (signature.Length != 64) { return Results.Unauthorized(); }
        byte[] key, supplied;
        try { key = Convert.FromBase64String(configured); supplied = Convert.FromHexString(signature); }
        catch (FormatException) { return Results.Unauthorized(); }
        if (key.Length < 32) { return Results.Unauthorized(); }
        if (request.ContentLength > MaxBodyBytes) { return Results.StatusCode(413); }
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int length;
        while ((length = await request.Body.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + length > MaxBodyBytes) { return Results.StatusCode(413); }
            buffer.Write(chunk, 0, length);
        }
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(Encoding.UTF8.GetBytes($"v1\n{tenantId:D}\n{timestamp}\n"));
        var payload = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        hmac.AppendData(payload.Span);
        if (!CryptographicOperations.FixedTimeEquals(hmac.GetHashAndReset(), supplied)) { return Results.Unauthorized(); }
        JourneyEvent? input;
        try { input = JsonSerializer.Deserialize<JourneyEvent>(payload.Span, JsonSerializerOptions.Web); }
        catch (JsonException) { return Results.BadRequest(); }
        if (input is null) { return Results.BadRequest(); }
        try { return Results.Ok(new MerchantEventResponse(await studio.RecordMerchantEventAsync(tenantId, input, token))); }
        catch (StudioResourceNotFoundException) { return Results.NotFound(); }
    }
}
