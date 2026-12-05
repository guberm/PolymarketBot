using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PolymarketBot.Services;

public sealed record GeoblockStatus(bool Blocked, string Country, string Region);

public sealed class ClobOrderRejectedException(HttpStatusCode statusCode, string responseBody)
    : Exception($"CLOB rejected order with HTTP {(int)statusCode} ({statusCode}): {responseBody}")
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>
    /// The exchange's own free balance (USDC) when it rejected the order for
    /// "not enough balance / allowance". The rejection means the bot sized the
    /// order from a balance that was above the exchange's, so this number is the
    /// authoritative correction ("balance: 1896223, order amount: 1911280").
    /// </summary>
    public double? ExchangeBalanceUsd { get; } = ParseBalance(responseBody);

    private static double? ParseBalance(string body)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            body, @"balance:\s*(\d{1,15})\b");
        if (!match.Success) return null;
        return long.TryParse(match.Groups[1].Value, out var micro) ? micro / 1_000_000.0 : null;
    }
}

public sealed class TradingBlockedException(string message, Exception? inner = null)
    : Exception(message, inner);

public static class TradingSafety
{
    public const string GeoblockUrl = "https://polymarket.com/api/geoblock";

    public static async Task<GeoblockStatus> CheckGeoblockAsync(
        HttpClient http, CancellationToken ct = default)
    {
        using var response = await http.GetAsync(GeoblockUrl, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!json.RootElement.TryGetProperty("blocked", out var blocked) ||
            blocked.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Invalid Polymarket geoblock response");
        return new GeoblockStatus(
            blocked.GetBoolean(),
            json.RootElement.TryGetProperty("country", out var country) ? country.GetString() ?? "" : "",
            json.RootElement.TryGetProperty("region", out var region) ? region.GetString() ?? "" : "");
    }

    public static void HandleDefinitiveRejection(
        OrderJournal journal, string intentId, ClobOrderRejectedException rejection)
    {
        journal.Complete(intentId);
        if (rejection.StatusCode == HttpStatusCode.Forbidden)
            throw new TradingBlockedException(
                "Emergency stop after definitive CLOB HTTP 403", rejection);
    }
}
