using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading.Channels;
using CurrenteCalamo;

internal static partial class Program
{
    private static async Task TestClipboardLink()
    {
        await TestClipboardFrames();
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timer.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var cert = Pairing.CreateServerCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var source = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        await source.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var receiver = await listener.AcceptTcpClientAsync(ct);
        receiver.NoDelay = true;
        using var a = new SslStream(source.GetStream());
        using var b = new SslStream(receiver.GetStream());
        string code = Pairing.Generate();
        await Task.WhenAll(Pairing.AuthenticateAsync(a, null, code, ct), Pairing.AuthenticateAsync(b, cert, code, ct));

        var settings = new Settings { Clipboard = true, ClipboardImages = true };
        var helloA = new Hello("A", Device.Source, true, new()) { ClipboardFormats = ClipboardFormats.Offer(settings) };
        var helloB = new Hello("B", Device.Receiver, true, null)
            { ClipboardFormats = ClipboardFormats.Offer(settings with { ImageLimitMiB = 64 }) };
        var keys = Channel.CreateUnbounded<Packet>();
        var items = Channel.CreateUnbounded<ClipboardItem>();
        var reverse = new TaskCompletionSource<ClipboardItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        bool reject = false;
        var left = new Endpoint { ConfigureClipboard = c => c.BeginReceive = _ => item => reverse.TrySetResult(item!) };
        var right = new Endpoint
        {
            PacketReceived = p => keys.Writer.TryWrite(p),
            ConfigureClipboard = c =>
            {
                c.Disconnected = () => disconnected.TrySetResult();
                c.BeginReceive = _ =>
                {
                    if (Volatile.Read(ref reject)) throw new InvalidDataException();
                    stalled.TrySetResult();
                    resume.Wait(ct);
                    return item => { if (item != null) items.Writer.TryWrite(item); };
                };
            }
        };
        using var timeoutA = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var timeoutB = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var controlA = Link.ConnectedAsync(a, helloA, (IPEndPoint)source.Client.RemoteEndPoint!,
            null, null, left, timeoutA, stop.Token);
        var controlB = Link.ConnectedAsync(b, helloB, (IPEndPoint)receiver.Client.RemoteEndPoint!,
            listener, cert, right, timeoutB, stop.Token);
        var send = await left.Ready.Task.WaitAsync(ct);
        await right.Ready.Task.WaitAsync(ct);
        var channel = left.Clipboard!;
        int limit = 32 * 1024 * 1024;
        var text = new ClipboardPart(ClipboardFormats.Text, "latest"u8.ToArray());
        byte[] bytes = GC.AllocateUninitializedArray<byte>(limit + 1);
        new Random(42).NextBytes(bytes);
        var image = new ClipboardPart(ClipboardFormats.Png, bytes.AsMemory(0, limit));
        Check(channel.Limits[ClipboardFormats.Png] == limit
            && !channel.Send(new([image with { Data = bytes }]))
            && !channel.Send(new([image with { MimeType = "application/unknown" }]))
            && !channel.Send(new([text, text])), "reject excess, unknown and repeated clipboard representations");

        async Task<double> Input()
        {
            long start = Stopwatch.GetTimestamp();
            Packet[] events = [new(Op.Key, 65, 30), new(Op.Move, 2, -3), new(Op.Key, 65, 30, 2)];
            foreach (var p in events) if (!send(p)) throw new Exception("input queue closed");
            foreach (var p in events)
                if (await keys.Reader.ReadAsync(ct) != p) throw new Exception("lost or reordered input");
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        Check(channel.Send(new([image])), "queue a full-size item on the separate connection");
        await stalled.Task.WaitAsync(ct);
        await Input().WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(3000, ct); // longer than the input heartbeat timeout
        await Input().WaitAsync(TimeSpan.FromSeconds(2));
        Check(!controlA.IsCompleted && !controlB.IsCompleted && !items.Reader.TryPeek(out _),
            "key-down, move, key-up and heartbeats survive a stalled clipboard reader");
        channel.Supersede();
        channel.Send(new([text]));
        resume.Set();
        var latest = await items.Reader.ReadAsync(ct);
        Check(latest.Parts.Count == 1 && latest.Parts[0].Data.Span.SequenceEqual(text.Data.Span),
            "superseded partial image never reaches the clipboard");

        long started = Stopwatch.GetTimestamp();
        var samples = new List<double>();
        var finished = items.Reader.ReadAsync(ct).AsTask();
        channel.Send(new([image, text]));
        right.Clipboard!.Send(new([text]));
        while (!finished.IsCompleted)
        {
            samples.Add(await Input());
            await Task.WhenAny(finished, Task.Delay(3, ct));
        }
        var item = await finished;
        Check(item.Parts.Count == 2 && item.Parts.Single(p => p.MimeType == image.MimeType).Data.Span.SequenceEqual(image.Data.Span)
            && item.Parts.Single(p => p.MimeType == text.MimeType).Data.Span.SequenceEqual(text.Data.Span)
            && (await reverse.Task.WaitAsync(ct)).Parts.Single().Data.Span.SequenceEqual(text.Data.Span),
            "32 MiB binary transfer, multi-format copy and simultaneous reverse transfer");
        samples.Sort();
        Console.WriteLine($"Loopback 32 MiB in {Stopwatch.GetElapsedTime(started).TotalSeconds:F2}s, " +
            $"{samples.Count} input triplets, p95 {samples[(int)(samples.Count * .95)]:F2} ms, max {samples[^1]:F2} ms");

        Volatile.Write(ref reject, true);
        channel.Send(new([text]));
        await disconnected.Task.WaitAsync(ct);
        await Input().WaitAsync(TimeSpan.FromSeconds(2));
        Check(!controlA.IsCompleted && !controlB.IsCompleted && !right.Clipboard.Send(new([text])),
            "clipboard failure leaves the input connection usable");
        stop.Cancel();
        await Task.WhenAll(controlA, controlB).WaitAsync(ct);
        Check(left.Closed && right.Closed && !channel.Send(new([image])), "both clipboard channels close with the session");
    }

    private static async Task TestClipboardFrames()
    {
        var limits = new Dictionary<string, int> { [ClipboardFormats.Png] = 1024 };
        async Task Reject(byte[] frames, string reason)
        {
            var transfer = new ClipboardTransfer(limits)
            {
                BeginReceive = _ => _ => throw new Exception("incomplete item delivered")
            };
            using var stream = new MemoryStream(frames);
            try { await transfer.RunAsync(stream, () => false, CancellationToken.None); }
            catch (InvalidDataException) { Check(true, reason); return; }
            throw new Exception(reason);
        }
        await Reject([0, 1, 4, 0, 0], "reject image above negotiated limit before allocation");
        await Reject([0, 0, 0, 0, 0], "reject empty clipboard item");
        await Reject([0, 1, 0, 0, 0, 4], "reject early end of clipboard item");
        await Reject([2], "reject unexpected clipboard acknowledgement");
    }
}
