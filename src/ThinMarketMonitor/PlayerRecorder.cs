using System.Diagnostics;
using System.IO;
using System.Threading.Channels;

namespace ThinMarketMonitor;

internal delegate Task PlayerFeedRunner(PlayerMarket source, Action<PlayerEvent> emit, CancellationToken ct);
internal sealed record PlayerMarketStatus(string? Book, string? Trades, string? Orders);

internal sealed class PlayerRecorder
{
    public const int MaxMarkets = 8;
    private const int MaxQueuedItems = 4096;
    private const int MaxQueuedWeight = 384_000;
    private const int ChunkEvents = 4096;
    private const int ChunkWeight = 90_000;
    private const long ChunkTime = 20_000_000;
    private const long FileLimit = 2L * 1024 * 1024 * 1024;
    private readonly CancellationTokenSource feedsStop = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Channel<PlayerEvent> queue = Channel.CreateBounded<PlayerEvent>(new BoundedChannelOptions(MaxQueuedItems)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
    });
    private readonly object ingress = new();
    private Task? stopping;
    private long stoppedAt, written, savedBytes;
    private int queuedWeight;
    private string? endReason;
    private PlayerMarketStatus[] status;

    public PlayerRecorder(PlayerLibrary library, string asset, PlayerMarket[] markets, PlayerFeedRunner runFeed)
    {
        if (markets.Length is 0 or > MaxMarkets || markets.DistinctBy(m => m.Market.Key).Count() != markets.Length)
            throw new ArgumentException("Выберите от одного до восьми разных рынков", nameof(markets));

        Info = new(Guid.NewGuid(), asset, DateTimeOffset.UtcNow, markets.ToArray());
        status = markets.Select(m => new PlayerMarketStatus("Ожидание снимка", "Подключение ленты",
            m.OrderSnapshots ? "Ожидание снимка заявок" : null)).ToArray();
        Completion = Task.Run(() => Run(library, runFeed));
    }

    public PlayerRecordingInfo Info { get; }
    public Task<PlayerLibraryEntry> Completion { get; }
    public long Elapsed => clock.Elapsed.Ticks / 10;
    public long Events => Interlocked.Read(ref written);
    public long Bytes => Interlocked.Read(ref savedBytes);
    public IReadOnlyList<PlayerMarketStatus> Status => Volatile.Read(ref status);
    public void Stop() => End(null);

    private void End(string? reason)
    {
        lock (ingress)
        {
            if (stopping != null) return;
            endReason = reason;
            stoppedAt = Elapsed;
            clock.Stop();
            stopping = feedsStop.CancelAsync();
            queue.Writer.Complete();
        }
    }

    private static int Weight(PlayerEvent entry) => 1 + (entry.Bids?.Length ?? 0) + (entry.Asks?.Length ?? 0)
        + 2 * (entry.Prints?.Length ?? 0) + 2 * (entry.Orders?.Length ?? 0);

    private void Receive(int market, PlayerEvent entry)
    {
        lock (ingress)
        {
            if (stopping != null) return;
            int weight = Weight(entry);
            if (Interlocked.Add(ref queuedWeight, weight) <= MaxQueuedWeight &&
                queue.Writer.TryWrite(entry with { Market = market, At = Elapsed })) return;

            Interlocked.Add(ref queuedWeight, -weight);
            End("Запись остановлена: диск не успевал сохранять рыночные данные");
        }
    }

    private async Task<PlayerLibraryEntry> Run(PlayerLibrary library, PlayerFeedRunner runFeed)
    {
        using var limit = new Timer(_ => End("Достигнута длительность записи 24 часа"), null,
            TimeSpan.FromHours(24), Timeout.InfiniteTimeSpan);
        var sources = Info.Markets.Select((market, i) => Task.Run(async () =>
        {
            try { await runFeed(market, entry => Receive(i, entry), feedsStop.Token); }
            catch (OperationCanceledException) when (feedsStop.IsCancellationRequested) { }
            catch (Exception ex) { End("Поток остановлен: " + ex.Message); }
        })).ToArray();
        try { return await Write(library); }
        finally
        {
            End(null);
            await stopping!;
            await Task.WhenAll(sources);
            feedsStop.Dispose();
        }
    }

    private async Task<PlayerLibraryEntry> Write(PlayerLibrary library)
    {
        string path = library.NewPath(Info.Id);
        string draft = path + ".partial";
        var state = new PlayerState(Info.Markets);
        var chunks = new List<PlayerChunkIndex>();
        var gaps = new Gaps(Info.Markets);
        var checkpoint = state.Frame();
        var events = new List<PlayerEvent>(ChunkEvents);
        int blockWeight = 0;
        PlayerIndex index;
        long length;

        using (var stream = new FileStream(draft, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
        using (var writer = new BinaryWriter(stream))
        {
            PlayerArchive.WriteHeader(writer, Info);
            void SaveBlock()
            {
                if (events.Count == 0) return;
                chunks.Add(new(events[0].At, stream.Position));
                PlayerArchive.WriteChunk(writer, new(checkpoint, events.ToArray()));
                writer.Flush();
                Interlocked.Exchange(ref savedBytes, stream.Position);
                events.Clear();
                blockWeight = 0;
                checkpoint = state.Frame();
                if (stream.Position >= FileLimit) End("Достигнут размер записи 2 ГБ");
            }

            while (await queue.Reader.WaitToReadAsync())
            {
                while (queue.Reader.TryRead(out var entry))
                {
                    int weight = Weight(entry);
                    Interlocked.Add(ref queuedWeight, -weight);
                    if (events.Count > 0 && (events.Count == ChunkEvents || blockWeight + weight > ChunkWeight ||
                        entry.At - events[0].At >= ChunkTime)) SaveBlock();
                    state.Apply(entry);
                    if (gaps.Apply(entry)) Volatile.Write(ref status, gaps.Status());
                    events.Add(entry);
                    blockWeight += weight;
                    Interlocked.Increment(ref written);
                }
            }
            SaveBlock();
            index = new(stoppedAt, Events, chunks.ToArray(), gaps.Finish(stoppedAt), endReason);
            PlayerArchive.WriteIndex(writer, index);
            writer.Flush();
            stream.Flush(flushToDisk: true);
            length = stream.Length;
        }

        File.Move(draft, path);
        return new(path, Info, index, length);
    }

    private sealed class Gaps
    {
        private readonly PlayerGap?[,] open;
        private readonly List<PlayerGap> finished = [];

        public Gaps(PlayerMarket[] markets)
        {
            open = new PlayerGap?[markets.Length, 3];
            for (int i = 0; i < markets.Length; i++)
            {
                open[i, 0] = new(i, PlayerFeed.Book, 0, 0, "Ожидание снимка");
                open[i, 1] = new(i, PlayerFeed.Trades, 0, 0, "Подключение ленты");
                if (markets[i].OrderSnapshots)
                    open[i, 2] = new(i, PlayerFeed.Orders, 0, 0, "Ожидание снимка заявок");
            }
        }

        public PlayerMarketStatus[] Status() => Enumerable.Range(0, open.GetLength(0)).Select(i =>
            new PlayerMarketStatus(open[i, 0]?.Reason, open[i, 1]?.Reason, open[i, 2]?.Reason)).ToArray();

        public bool Apply(PlayerEvent entry)
        {
            (PlayerFeed feed, bool ready) = entry.Kind switch
            {
                PlayerEventKind.BookSnapshot => (PlayerFeed.Book, true),
                PlayerEventKind.BookGap => (PlayerFeed.Book, false),
                PlayerEventKind.TradeReady => (PlayerFeed.Trades, true),
                PlayerEventKind.TradeGap => (PlayerFeed.Trades, false),
                PlayerEventKind.OrderSnapshot => (PlayerFeed.Orders, true),
                PlayerEventKind.OrderGap => (PlayerFeed.Orders, false),
                _ => default
            };
            if (entry.Kind is PlayerEventKind.BookDelta or PlayerEventKind.Prints) return false;
            int slot = (int)feed;
            var previous = open[entry.Market, slot];
            if (ready)
            {
                if (previous == null) return false;
                finished.Add(previous with { To = entry.At });
                open[entry.Market, slot] = null;
                return true;
            }
            string reason = entry.Note ?? "Соединение прервано";
            if (previous?.Reason == reason) return false;
            open[entry.Market, slot] = new(entry.Market, feed, previous?.From ?? entry.At, 0, reason);
            return true;
        }

        public PlayerGap[] Finish(long at) => finished.Concat(open.Cast<PlayerGap?>().OfType<PlayerGap>()
                .Select(gap => gap with { To = at }))
            .OrderBy(gap => gap.From).ThenBy(gap => gap.Market).ThenBy(gap => gap.Feed).ToArray();
    }
}
