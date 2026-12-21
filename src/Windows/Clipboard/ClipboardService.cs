using System.Text;
using System.Threading.Channels;
using System.Windows.Interop;
using static CurrenteCalamo.NativeClipboard;

namespace CurrenteCalamo;

internal sealed class ClipboardService : IDisposable
{
    private const int ClipboardUpdate = 0x031D;
    private sealed record Work(int Revision, uint Sequence, ClipboardItem? Incoming);
    private readonly Channel<Work> _jobs = Channel.CreateBounded<Work>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly HwndSource _source;
    private readonly nint _hwnd;
    private readonly ClipboardTiming _timing;
    private readonly ClipboardTransfer? _transfer;
    private readonly Func<Packet, bool> _sendLegacy;
    private readonly Action<string> _status;
    private readonly CancellationToken _cycle;
    private readonly IReadOnlyDictionary<string, int> _limits;
    private readonly Dictionary<string, IClipboardCodec> _codecs;
    private volatile bool _closed;
    private volatile bool _disconnected;
    private int _revision;

    public ClipboardService(HwndSource source, Device device, bool onSwitch, ClipboardTransfer? transfer,
        Func<Packet, bool> sendLegacy, Action<string> status, CancellationToken cycle)
    {
        _source = source;
        _hwnd = source.Handle;
        _timing = new(device, onSwitch);
        _transfer = transfer;
        _sendLegacy = sendLegacy;
        _status = status;
        _cycle = cycle;
        _limits = transfer?.Limits ?? ClipboardFormats.Offer(new() { Clipboard = true });
        _codecs = ClipboardFormats.Select(_limits).ToDictionary(c => c.MimeType);
        if (Marker == 0 || !AddClipboardFormatListener(_hwnd))
            throw new InvalidOperationException("无法监听剪贴板");
        source.AddHook(WindowMessage);
        if (transfer != null)
        {
            transfer.BeginReceive = BeginReceive;
            transfer.Sent = item => Status(item.Parts.Any(p => p.MimeType == ClipboardFormats.Png)
                ? "已发出图片" : "已发出文本");
            transfer.Disconnected = () =>
            {
                _disconnected = true;
                Status("剪贴板连接中断，请停止共享后重新连接");
            };
        }
        _ = Task.Run(ProcessAsync);
    }

    public bool Legacy => _transfer == null;
    public bool Disconnected => _disconnected;
    public string Description => _limits.ContainsKey(ClipboardFormats.Png)
        ? _limits.ContainsKey(ClipboardFormats.Text) ? "纯文本和图片" : "图片"
        : "纯文本";

    private void Status(string message) => _source.Dispatcher.InvokeAsync(() =>
    {
        if (!_closed && !_cycle.IsCancellationRequested) _status(message);
    });

    private nint WindowMessage(nint hwnd, int message, nint w, nint l, ref bool handled)
    {
        if (message == ClipboardUpdate && !_closed && !_disconnected && !_cycle.IsCancellationRequested && !Received())
        {
            _transfer?.Supersede();
            int revision = Interlocked.Increment(ref _revision);
            if (_timing.Copied()) _jobs.Writer.TryWrite(new(revision, GetClipboardSequenceNumber(), null));
        }
        return 0;
    }

    public void FocusChanged(Route route)
    {
        if (!_disconnected && _timing.Switched(route))
            _jobs.Writer.TryWrite(new(Interlocked.Increment(ref _revision), GetClipboardSequenceNumber(), null));
    }

    private Action<ClipboardItem?> BeginReceive(IReadOnlyList<string> formats)
    {
        // Capture at the start of the network transfer, not after decoding the last byte.
        int revision = Interlocked.Increment(ref _revision);
        uint sequence = GetClipboardSequenceNumber();
        bool image = formats.Contains(ClipboardFormats.Png);
        if (image) Status("正在接收图片，请稍后粘贴");
        return item =>
        {
            if (revision != Volatile.Read(ref _revision)) return;
            if (item != null) _jobs.Writer.TryWrite(new(revision, sequence, item));
            else if (image) Status("已取消接收上一张图片");
        };
    }

    public void ReceiveLegacy(string text) =>
        BeginReceive([ClipboardFormats.Text])(new([new(ClipboardFormats.Text, Encoding.UTF8.GetBytes(text))]));

    private bool Current(Work job) => !_closed && !_disconnected && !_cycle.IsCancellationRequested
        && job.Revision == Volatile.Read(ref _revision);

    // A single worker bounds memory and keeps clipboard owners, WIC and large copies
    // off the input, window and network dispatchers. Never await with the clipboard open.
    private async Task ProcessAsync()
    {
        while (await _jobs.Reader.WaitToReadAsync())
        {
            if (!_jobs.Reader.TryRead(out var job) || !Current(job)) continue;
            try
            {
                if (job.Incoming == null) await SendAsync(job);
                else await ReceiveAsync(job, job.Incoming);
            }
            catch (ClipboardSizeException)
            {
                if (Current(job)) Status("已跳过超出大小或像素上限的内容");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException
                or InvalidOperationException or NotSupportedException or FormatException or OverflowException
                or System.Runtime.InteropServices.COMException)
            {
                if (Current(job)) Status("已跳过无效或受保护的剪贴板内容");
            }
        }
    }

    private async Task WithClipboardAsync(Work job, Action operation)
    {
        for (int i = 0; i < 6 && Current(job); i++)
        {
            if (OpenClipboard(_hwnd))
            {
                try
                {
                    if (Current(job) && job.Sequence == GetClipboardSequenceNumber()) operation();
                }
                finally { CloseClipboard(); }
                return;
            }
            await Task.Delay(35);
        }
        if (Current(job)) Status("剪贴板正忙，已跳过本次同步");
    }

    private async Task SendAsync(Work job)
    {
        var encoders = new List<Func<ClipboardPart>>();
        uint captured = job.Sequence;
        await WithClipboardAsync(job, () =>
        {
            if (ExcludedCopy()) return;
            foreach (var (type, codec) in _codecs)
                if (codec.Capture(Read, _limits[type]) is { } encode) encoders.Add(encode);
            // Delayed rendering can increment the sequence during GetClipboardData.
            captured = GetClipboardSequenceNumber();
        });
        if (encoders.Count == 0 || !Current(job)) return;
        var parts = encoders.Select(encode => encode()).ToArray();
        if (!Current(job) || captured != GetClipboardSequenceNumber()) return;
        if (_transfer != null)
        {
            if (parts.Any(p => p.MimeType == ClipboardFormats.Png)) Status("正在发送图片");
            if (!_transfer.Send(new(parts))) Status("剪贴板连接不可用");
        }
        else if (_sendLegacy(new(Op.Text, Text: Encoding.UTF8.GetString(parts[0].Data.Span))))
            Status("已发出文本");
    }

    private async Task ReceiveAsync(Work job, ClipboardItem item)
    {
        if (job.Sequence != GetClipboardSequenceNumber()) return;
        using var prepared = new Prepared();
        prepared.Add(new(Marker, new byte[4]));
        foreach (var part in item.Parts)
        {
            if (!Current(job)) return;
            if (!_codecs.TryGetValue(part.MimeType, out var codec) || part.Data.Length > _limits[part.MimeType])
                throw new InvalidDataException();
            foreach (var data in codec.Decode(part.Data)) prepared.Add(data);
        }
        await WithClipboardAsync(job, () =>
        {
            bool written = prepared.Commit();
            Status(!written ? "无法写入剪贴板" :
                item.Parts.Any(p => p.MimeType == ClipboardFormats.Png) ? "已收到图片，可以粘贴" : "已收到文本");
        });
    }

    public void Dispose()
    {
        _closed = true;
        _jobs.Writer.TryComplete();
        RemoveClipboardFormatListener(_hwnd);
        _source.RemoveHook(WindowMessage);
    }
}
