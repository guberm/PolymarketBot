using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Polymarket.Net.Clients;
using Polymarket.Net.Enums;
using Polymarket.Net.Objects.Models;

namespace PolymarketBot.Services;

/// <summary>
/// Live CLOB order books from the Polymarket websocket, so a scan does not have to reject a
/// market just because the REST snapshot is older than the quote-age limit.
/// Off unless <c>book_stream_enabled</c> is set; the REST path stays the fallback.
/// </summary>
public sealed class BookStream : IAsyncDisposable
{
    private readonly record struct Snapshot(List<BookLevel> Bids, List<BookLevel> Asks, long TimestampMs);

    private readonly ILogger<BookStream> _log;
    private readonly PolymarketSocketClient _socket = new();
    private readonly ConcurrentDictionary<string, Snapshot> _books = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _subscribed = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<long> _now;

    public BookStream(ILogger<BookStream> log, Func<long>? now = null)
    {
        _log = log;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>Subscribe to the tokens not yet on the stream. Safe to call every scan.</summary>
    public async Task EnsureSubscribedAsync(IEnumerable<string> tokenIds, CancellationToken ct = default)
    {
        var fresh = tokenIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && _subscribed.TryAdd(id, 0))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (fresh.Length == 0) return;

        // The subscription lives beyond this scan, so it never receives the scanner's token.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await _socket.PredictionApi.SubscribeToTokenUpdatesAsync(
                fresh,
                onBookUpdate: update => ApplyBook(
                    update.Data.TokenId,
                    Map(update.Data.Bids),
                    Map(update.Data.Asks),
                    _now()),
                onPriceChangeUpdate: update =>
                {
                    foreach (var change in update.Data.PriceChanges)
                        ApplyChange(change.TokenId, change.Side == OrderSide.Buy, (double)change.Price, (double)change.Quantity);
                }).ConfigureAwait(false);
            if (!result.Success)
            {
                Forget(fresh);
                _log.LogWarning("Book stream subscribe failed: {Error}", result.Error);
            }
        }
        catch (Exception ex)
        {
            Forget(fresh);
            _log.LogWarning("Book stream subscribe failed: {Error}", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Fresh snapshot for the token, or false when the stream has nothing young enough.</summary>
    public bool TryGetFresh(string tokenId, double maxAgeSeconds,
        out List<BookLevel> bids, out List<BookLevel> asks, out double ageSeconds)
    {
        bids = [];
        asks = [];
        ageSeconds = double.MaxValue;
        if (!_books.TryGetValue(tokenId, out var snapshot)) return false;
        ageSeconds = Math.Max(0, _now() - snapshot.TimestampMs) / 1000.0;
        if (ageSeconds > maxAgeSeconds) return false;
        bids = [.. snapshot.Bids];
        asks = [.. snapshot.Asks];
        return true;
    }

    public void ApplyBook(string tokenId, List<BookLevel> bids, List<BookLevel> asks, long timestampMs)
        => _books[tokenId] = new Snapshot(bids, asks, timestampMs);

    /// <summary>Applies one price_change delta; size 0 removes the level.</summary>
    public void ApplyChange(string tokenId, bool isBid, double price, double size)
    {
        if (!_books.TryGetValue(tokenId, out var snapshot)) return;
        var levels = new List<BookLevel>(isBid ? snapshot.Bids : snapshot.Asks);
        var index = levels.FindIndex(level => Math.Abs(level.Price - price) < 1e-9);
        if (size <= 0)
        {
            if (index >= 0) levels.RemoveAt(index);
        }
        else if (index >= 0)
        {
            levels[index] = new BookLevel(price, size);
        }
        else
        {
            levels.Add(new BookLevel(price, size));
        }

        _books[tokenId] = isBid
            ? snapshot with { Bids = levels, TimestampMs = _now() }
            : snapshot with { Asks = levels, TimestampMs = _now() };
    }

    private static List<BookLevel> Map(PolymarketBookEntry[] entries)
        => [.. entries.Where(entry => entry.Price > 0 && entry.Quantity > 0)
                      .Select(entry => new BookLevel((double)entry.Price, (double)entry.Quantity))];

    private void Forget(string[] tokenIds)
    {
        foreach (var tokenId in tokenIds) _subscribed.TryRemove(tokenId, out _);
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
