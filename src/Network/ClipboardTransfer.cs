using System.Buffers.Binary;
using System.Threading.Channels;

namespace CurrenteCalamo;

// One ordered, full-duplex TLS stream just for the clipboard. Both ends derive the same
// format table from the negotiated allowlist. The wire never supplies native format IDs.
internal sealed class ClipboardTransfer(IReadOnlyDictionary<string, int> limits)
{
    // Keep the tag and payload together within a 16 KiB TLS record.
    private const int ChunkSize = 16 * 1024 - 1;
    private enum Frame : byte { Begin, Data, Ack, Cancel, End }
    private readonly string[] _types = limits.Keys.Order(StringComparer.Ordinal).ToArray();
    private readonly Channel<ClipboardItem?> _outgoing = Channel.CreateBounded<ClipboardItem?>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public IReadOnlyDictionary<string, int> Limits => limits;
    public Func<IReadOnlyList<string>, Action<ClipboardItem?>>? BeginReceive { get; set; }
    public Action<ClipboardItem>? Sent { get; set; }
    public Action? Disconnected { get; set; }

    public bool Send(ClipboardItem item)
    {
        if (item.Parts.Count == 0 || item.Parts.Count > limits.Count) return false;
        var seen = new HashSet<string>();
        foreach (var part in item.Parts)
            if (!seen.Add(part.MimeType) || !limits.TryGetValue(part.MimeType, out int max)
                || part.Data.Length == 0 || part.Data.Length > max) return false;
        return _outgoing.Writer.TryWrite(item);
    }

    // Supersede even when the next copy is private, too large or still being encoded.
    public void Supersede() => _outgoing.Writer.TryWrite(null);

    public void Close(bool failed)
    {
        _outgoing.Writer.TryComplete();
        while (_outgoing.Reader.TryRead(out _)) { }
        if (failed) Disconnected?.Invoke();
    }

    public async Task RunAsync(Stream stream, Func<bool> inputPending, CancellationToken stop)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ct = session.Token;
        using var writeLock = new SemaphoreSlim(1, 1);
        using var ack = new SemaphoreSlim(0, 1);
        byte[] acknowledged = [(byte)Frame.Ack];
        int awaitingAck = 0;

        // Only the short frame write is serialized. Both readers can acknowledge data
        // while both senders are waiting for credit.
        async Task WriteAsync(ReadOnlyMemory<byte> bytes)
        {
            await writeLock.WaitAsync(ct);
            try { await stream.WriteAsync(bytes, ct); }
            finally { writeLock.Release(); }
        }

        async Task SendAsync()
        {
            var buffer = new byte[ChunkSize + 1];
            var header = new byte[1 + 4 * _types.Length];
            header[0] = (byte)Frame.Begin;
            while (await _outgoing.Reader.WaitToReadAsync(ct))
            {
                if (!_outgoing.Reader.TryRead(out var item) || item == null) continue;
                var parts = new ReadOnlyMemory<byte>[_types.Length];
                foreach (var part in item.Parts) parts[Array.IndexOf(_types, part.MimeType)] = part.Data;
                for (int i = 0; i < parts.Length; i++)
                    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1 + 4 * i), parts[i].Length);
                await WriteAsync(header);
                bool cancelled = false;
                foreach (var part in parts)
                {
                    for (int offset = 0; offset < part.Length; offset += ChunkSize)
                    {
                        while (inputPending() && !_outgoing.Reader.TryPeek(out _)) await Task.Delay(1, ct);
                        if (_outgoing.Reader.TryPeek(out _)) { cancelled = true; break; }
                        int n = Math.Min(ChunkSize, part.Length - offset);
                        buffer[0] = (byte)Frame.Data;
                        part.Slice(offset, n).CopyTo(buffer.AsMemory(1));
                        // Bound the backlog on slow links to one chunk, even with large OS send buffers.
                        Interlocked.Exchange(ref awaitingAck, 1);
                        await WriteAsync(buffer.AsMemory(0, n + 1));
                        if (!await ack.WaitAsync(TimeSpan.FromSeconds(15), ct)) throw new TimeoutException();
                    }
                    if (cancelled) break;
                }
                cancelled |= _outgoing.Reader.TryPeek(out _);
                buffer[0] = (byte)(cancelled ? Frame.Cancel : Frame.End);
                await WriteAsync(buffer.AsMemory(0, 1));
                if (!cancelled) Sent?.Invoke(item);
            }
        }

        async Task ReceiveAsync()
        {
            var tag = new byte[1];
            var header = new byte[4 * _types.Length];
            var parts = new List<ClipboardPart>();
            var remaining = new Queue<Memory<byte>>();
            Action<ClipboardItem?>? complete = null;
            while (true)
            {
                await stream.ReadExactlyAsync(tag, ct);
                var frame = (Frame)tag[0];
                switch (frame)
                {
                    case Frame.Ack when Interlocked.Exchange(ref awaitingAck, 0) == 1:
                        ack.Release();
                        break;
                    case Frame.Begin when complete == null:
                        await stream.ReadExactlyAsync(header, ct);
                        for (int i = 0; i < _types.Length; i++)
                        {
                            int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(i * 4));
                            if (size < 0 || size > limits[_types[i]]) throw new InvalidDataException();
                            if (size == 0) continue;
                            byte[] data = GC.AllocateUninitializedArray<byte>(size);
                            parts.Add(new(_types[i], data));
                            for (int pos = 0; pos < size; pos += ChunkSize)
                                remaining.Enqueue(data.AsMemory(pos, Math.Min(ChunkSize, size - pos)));
                        }
                        if (parts.Count == 0 || BeginReceive == null) throw new InvalidDataException();
                        complete = BeginReceive(parts.Select(p => p.MimeType).ToArray());
                        break;
                    case Frame.Data when remaining.TryDequeue(out var chunk):
                        await stream.ReadExactlyAsync(chunk, ct);
                        await WriteAsync(acknowledged);
                        break;
                    case Frame.End when complete != null && remaining.Count == 0:
                    case Frame.Cancel when complete != null:
                        ct.ThrowIfCancellationRequested();
                        complete(frame == Frame.End ? new(parts.ToArray()) : null);
                        complete = null;
                        parts.Clear();
                        remaining.Clear();
                        break;
                    default: throw new InvalidDataException("剪贴板数据格式不正确");
                }
            }
        }

        var receive = ReceiveAsync();
        var send = SendAsync();
        await Task.WhenAny(receive, send);
        await session.CancelAsync();
        await Task.WhenAll(receive, send);
    }
}
