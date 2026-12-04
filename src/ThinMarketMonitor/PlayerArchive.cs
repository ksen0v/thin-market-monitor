using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ThinMarketMonitor;

internal sealed record PlayerChunkIndex(long At, long Offset);
internal sealed record PlayerIndex(long Duration, long Events, PlayerChunkIndex[] Chunks, PlayerGap[] Gaps, string? EndReason);
internal sealed record PlayerChunk(PlayerFrame Before, PlayerEvent[] Events);
internal sealed record PlayerLibraryEntry(string Path, PlayerRecordingInfo Info, PlayerIndex Index, long Bytes);

internal sealed class PlayerLibrary(string directory)
{
    public static PlayerLibrary Local { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThinMarketMonitor", "recordings"));

    public string DirectoryPath => directory;
    public const string Extension = ".tmmrec";

    public (PlayerLibraryEntry[] Entries, int Unreadable) List()
    {
        if (!Directory.Exists(directory)) return ([], 0);
        var result = new List<PlayerLibraryEntry>();
        int unreadable = 0;
        foreach (string file in Directory.EnumerateFiles(directory, "*" + Extension))
        {
            try
            {
                using var archive = new PlayerArchive(file);
                result.Add(archive.Entry);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                unreadable++;
            }
        }
        return (result.OrderByDescending(entry => entry.Info.Started).ToArray(), unreadable);
    }

    public string NewPath(Guid id)
    {
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, id.ToString("N") + Extension);
    }
}

// Each block has a checkpoint followed by a contiguous run of input events. The footer
// locates the index, so opening the library or jumping late in a recording needs no log scan.
internal sealed class PlayerArchive : IDisposable
{
    private const long Signature = 0x3159414C504D4D54L; // TMMPLAY1
    private const int FooterBytes = sizeof(long) * 2;
    private const int MaxBlockBytes = 32 * 1024 * 1024;
    private const int MaxDecodedBytes = 128 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        IgnoreReadOnlyProperties = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };
    private readonly FileStream stream;
    private readonly BinaryReader reader;
    private readonly long indexAt;

    public PlayerArchive(string path)
    {
        stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.RandomAccess);
        reader = new(stream);
        try
        {
            if (stream.Length < FooterBytes + sizeof(long) || reader.ReadInt64() != Signature)
                throw new InvalidDataException("Неизвестный формат записи");
            var info = ReadJson<PlayerRecordingInfo>(stream.Length - FooterBytes);
            long firstChunkAt = stream.Position;
            stream.Position = stream.Length - FooterBytes;
            indexAt = reader.ReadInt64();
            if (reader.ReadInt64() != Signature || indexAt < firstChunkAt || indexAt >= stream.Length - FooterBytes)
                throw new InvalidDataException("Индекс записи отсутствует");
            stream.Position = indexAt;
            var index = ReadJson<PlayerIndex>(stream.Length - FooterBytes);
            if (stream.Position != stream.Length - FooterBytes || info.Markets is not { Length: > 0 and <= PlayerRecorder.MaxMarkets }
                || info.Markets.Any(market => market?.Market == null || market.Depth < 0) ||
                index.Chunks == null || index.Gaps == null || index.Duration is < 0 or > 90_000_000_000L || index.Events < 0 ||
                index.Gaps.Any(gap => gap == null || gap.Market < 0 || gap.Market >= info.Markets.Length ||
                    !Enum.IsDefined(gap.Feed) || gap.From < 0 || gap.From > gap.To || gap.To > index.Duration) ||
                (index.Chunks.Length == 0 ? indexAt != firstChunkAt : index.Chunks[0]?.Offset != firstChunkAt))
                throw new InvalidDataException("Недействительный индекс записи");
            long previousOffset = firstChunkAt - 1, previousTime = 0;
            foreach (var chunk in index.Chunks)
            {
                if (chunk == null || chunk.Offset <= previousOffset || chunk.Offset >= indexAt || chunk.At < previousTime || chunk.At > index.Duration)
                    throw new InvalidDataException("Недействительная позиция блока записи");
                (previousOffset, previousTime) = (chunk.Offset, chunk.At);
            }
            Entry = new(path, info, index, stream.Length);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    public PlayerLibraryEntry Entry { get; }

    public PlayerChunk ReadChunk(int block)
    {
        var chunks = Entry.Index.Chunks;
        long end = block + 1 == chunks.Length ? indexAt : chunks[block + 1].Offset;
        stream.Position = chunks[block].Offset;
        byte[] bytes = ReadPayload(end);
        if (stream.Position != end) throw new InvalidDataException("Неверная длина блока записи");
        using var compressed = new MemoryStream(bytes, writable: false);
        using var decompressor = new BrotliStream(compressed, CompressionMode.Decompress);
        using var plain = new MemoryStream();
        byte[] buffer = new byte[32768];
        int count;
        while ((count = decompressor.Read(buffer)) != 0)
        {
            if (plain.Length + count > MaxDecodedBytes) throw new InvalidDataException("Блок записи слишком велик");
            plain.Write(buffer, 0, count);
        }
        var chunk = Deserialize<PlayerChunk>(plain.GetBuffer().AsSpan(0, (int)plain.Length));
        if (chunk.Before?.Books?.Length != Entry.Info.Markets.Length ||
            chunk.Before.Books.Any(book => book?.Bids == null || book.Asks == null) ||
            chunk.Before.Tape == null || chunk.Before.Tape.Any(row => row?.Print == null ||
                row.Market < 0 || row.Market >= Entry.Info.Markets.Length) ||
            chunk.Events is not { Length: > 0 } || chunk.Events[0]?.At != chunks[block].At)
            throw new InvalidDataException("Повреждён блок записи");
        long previous = chunks[block].At;
        foreach (var entry in chunk.Events)
        {
            if (entry == null || entry.Market < 0 || entry.Market >= Entry.Info.Markets.Length || entry.At < previous ||
                entry.At > Entry.Index.Duration || !Enum.IsDefined(entry.Kind) ||
                (entry.Kind is PlayerEventKind.BookSnapshot or PlayerEventKind.BookDelta && (entry.Bids == null || entry.Asks == null)) ||
                (entry.Kind == PlayerEventKind.Prints && entry.Prints == null))
                throw new InvalidDataException("Повреждено событие записи");
            previous = entry.At;
        }
        return chunk;
    }

    private byte[] ReadPayload(long end)
    {
        int size = reader.ReadInt32();
        if (size <= 0 || size > MaxBlockBytes || size > end - stream.Position)
            throw new InvalidDataException("Неверная длина блока записи");
        byte[] payload = new byte[size];
        stream.ReadExactly(payload);
        return payload;
    }

    private T ReadJson<T>(long end) => Deserialize<T>(ReadPayload(end));
    private static T Deserialize<T>(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<T>(payload, Json) ?? throw new InvalidDataException("Пустой блок записи");

    public static void WriteHeader(BinaryWriter writer, PlayerRecordingInfo info)
    {
        writer.Write(Signature);
        WritePayload(writer, JsonSerializer.SerializeToUtf8Bytes(info, Json));
    }

    public static void WriteChunk(BinaryWriter writer, PlayerChunk chunk)
    {
        using var compressed = new MemoryStream();
        using (var compressor = new BrotliStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(compressor, chunk, Json);
        WritePayload(writer, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
    }

    public static void WriteIndex(BinaryWriter writer, PlayerIndex index)
    {
        long offset = writer.BaseStream.Position;
        WritePayload(writer, JsonSerializer.SerializeToUtf8Bytes(index, Json));
        writer.Write(offset);
        writer.Write(Signature);
    }

    private static void WritePayload(BinaryWriter writer, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBlockBytes) throw new IOException("Блок записи слишком велик");
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    public void Dispose() => reader.Dispose();
}

internal sealed class PlayerReplay : IDisposable
{
    private readonly PlayerArchive archive;
    private readonly PlayerState state;
    private readonly object access = new();
    private int loaded = -1, next;
    private long position = -1;
    private PlayerChunk? chunk;

    public PlayerReplay(string path)
    {
        archive = new(path);
        state = new(archive.Entry.Info.Markets);
    }

    public PlayerLibraryEntry Entry => archive.Entry;

    public PlayerFrame MoveTo(long target)
    {
        lock (access) return ReadAt(target);
    }

    private PlayerFrame ReadAt(long target)
    {
        target = Math.Clamp(target, 0, Entry.Index.Duration);
        var indices = Entry.Index.Chunks;
        int left = 0, right = indices.Length;
        while (left < right)
        {
            int middle = left + (right - left) / 2;
            if (indices[middle].At <= target) left = middle + 1;
            else right = middle;
        }
        int block = left - 1;
        if (block != loaded || target < position)
        {
            var incoming = block < 0 ? null : archive.ReadChunk(block);
            if (block == loaded + 1 && chunk != null && target >= position)
            {
                while (next < chunk.Events.Length) state.Apply(chunk.Events[next++]);
            }
            else state.Restore(incoming?.Before ?? new PlayerState(Entry.Info.Markets).Frame());
            chunk = incoming;
            (loaded, next) = (block, 0);
        }
        if (chunk != null)
            while (next < chunk.Events.Length && chunk.Events[next].At <= target)
                state.Apply(chunk.Events[next++]);
        position = target;
        return state.Frame();
    }

    public void Dispose()
    {
        lock (access) archive.Dispose();
    }
}
