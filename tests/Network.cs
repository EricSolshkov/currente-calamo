using CurrenteCalamo;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

internal static partial class Program
{
    private sealed class Endpoint : ILinkClient
    {
        public TaskCompletionSource<Func<Packet, bool>> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Packet> Got = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<ClipboardTransfer>? ConfigureClipboard;
        public Action<Packet>? PacketReceived;
        public ClipboardTransfer? Clipboard;
        public bool Closed;
        public void Status(string detail) { }
        public Task OpenAsync(Hello peer, Func<Packet, bool> send, Action abort, ClipboardTransfer? clipboard)
        {
            Clipboard = clipboard;
            if (clipboard != null) ConfigureClipboard?.Invoke(clipboard);
            Ready.SetResult(send);
            return Task.CompletedTask;
        }
        public Task ReceiveAsync(Packet packet)
        {
            PacketReceived?.Invoke(packet);
            Got.TrySetResult(packet);
            return Task.CompletedTask;
        }
        public Task CloseAsync() { Closed = true; return Task.CompletedTask; }
    }

    private static async Task TestNetwork()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var cert = Pairing.CreateServerCertificate();
        string code = Pairing.Generate();
        foreach (bool correct in new[] { false, true })
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var source = new TcpClient();
            await source.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            using var receiver = await listener.AcceptTcpClientAsync(ct);
            using var a = new SslStream(source.GetStream());
            using var b = new SslStream(receiver.GetStream());
            var asClient = Pairing.AuthenticateAsync(a, null, correct ? code : Pairing.Generate(), ct);
            var asServer = Pairing.AuthenticateAsync(b, cert, code, ct);
            try { await Task.WhenAll(asClient, asServer); }
            catch (AuthenticationException) when (!correct)
            {
                Check(asClient.IsFaulted && asServer.IsFaulted, "incorrect pairing code refused by both sides");
                continue;
            }
            Check(correct && a.IsEncrypted && b.IsEncrypted, "paired encrypted loopback connection");
            var helloA = new Hello("DESKTOP-A", Device.Source, true, new() { Exit = Edge.Right });
            var helloB = new Hello("DESKTOP-B", Device.Receiver, true, null);
            var handshake = await Task.WhenAll(Hello.ExchangeAsync(a, helloA, ct), Hello.ExchangeAsync(b, helloB, ct));
            Check(handshake[0] == helloB && handshake[1] == helloA, "hello, rule negotiation and clipboard opt-in");
            using var live = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var left = new Endpoint();
            var right = new Endpoint();
            var leftLoop = Link.PumpAsync(a, helloB, left, live.Token);
            var rightLoop = Link.PumpAsync(b, helloA, right, live.Token);
            var sendA = await left.Ready.Task.WaitAsync(ct);
            var sendB = await right.Ready.Task.WaitAsync(ct);
            var request = new Packet(Op.Request, (int)Trigger.Move, 0, -1);
            var text = new Packet(Op.Text, Text: "你好！\n" + new string('x', 90000));
            sendB(request);
            sendA(text);
            Check(await left.Got.Task.WaitAsync(ct) == request && await right.Got.Task.WaitAsync(ct) == text,
                "duplex request and multi-record clipboard transfer");
            await Task.Delay(850, ct);
            Check(!leftLoop.IsCompleted && !rightLoop.IsCompleted, "heartbeats keep idle connection alive");
            live.Cancel();
            await Task.WhenAll(leftLoop, rightLoop).WaitAsync(ct);
            Check(left.Closed && right.Closed && !sendA(text), "connection shutdown and queue close");
        }
        var bad = new byte[21];
        bad[0] = (byte)Op.Text;
        bad[20] = 1;
        try
        {
            await Packet.ReadAsync(new MemoryStream(bad), ct);
            throw new Exception("unbounded packet");
        }
        catch (InvalidDataException) { Check(true, "reject oversized packet before allocation"); }

        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        using var local = new TcpClient();
        await local.ConnectAsync((IPEndPoint)silent.LocalEndpoint, ct);
        using var unresponsive = await silent.AcceptTcpClientAsync(ct);
        var endpoint = new Endpoint();
        var start = Environment.TickCount64;
        await Link.PumpAsync(local.GetStream(), new Hello("B", Device.Receiver, false, null),
            endpoint, ct).WaitAsync(TimeSpan.FromSeconds(6));
        Check(endpoint.Closed && Environment.TickCount64 - start >= 2600,
            "missed heartbeat closes half-open connection and releases input");
        await TestLockReconnect();
        await TestClipboardLink();
    }

    private static async Task TestLockReconnect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var manual = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var cert = Pairing.CreateServerCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var key = Pairing.Generate();
        var lifetime = new SharingLifetime();
        var a = new[] { new Endpoint(), new Endpoint() };
        var b = new[] { new Endpoint(), new Endpoint() };
        var firstFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        var sharing = lifetime.RunAsync(async cycle =>
        {
            int index = count++;
            using var caller = new TcpClient();
            await caller.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cycle);
            using var receiver = await listener.AcceptTcpClientAsync(cycle);
            using var left = new SslStream(caller.GetStream());
            using var right = new SslStream(receiver.GetStream());
            await Task.WhenAll(Pairing.AuthenticateAsync(left, null, key, cycle),
                Pairing.AuthenticateAsync(right, cert, key, cycle));
            var hello = await Task.WhenAll(
                Hello.ExchangeAsync(left, new Hello("A", Device.Source, false, new()), cycle),
                Hello.ExchangeAsync(right, new Hello("B", Device.Receiver, false, null), cycle));
            // Only the receiver gets the lock event. The caller detects the closed socket.
            var other = Link.PumpAsync(left, hello[0], a[index], timeout.Token);
            try { await Link.PumpAsync(right, hello[1], b[index], cycle); }
            finally
            {
                receiver.Dispose();
                try { await other; } catch (IOException) { }
                if (index == 0) firstFinished.SetResult();
            }
        }, manual.Token);
        var oldSend = await b[0].Ready.Task.WaitAsync(timeout.Token);
        lifetime.Lock();
        await firstFinished.Task.WaitAsync(timeout.Token);
        Check(a[0].Closed && b[0].Closed && !oldSend(new(Op.Heartbeat)) && count == 1,
            "one-sided lock releases both TLS endpoints and closes old send queue");
        lifetime.Unlock();
        var renewed = await b[1].Ready.Task.WaitAsync(timeout.Token);
        var request = new Packet(Op.Request, (int)Trigger.Move, 0, -1);
        Check(renewed(request) && await a[1].Got.Task.WaitAsync(timeout.Token) == request && count == 2,
            "unlock authenticates a fresh TLS connection and delivers mouse claim");
        manual.Cancel();
        try { await sharing; } catch (OperationCanceledException) when (manual.IsCancellationRequested) { }
        Check(a[1].Closed && b[1].Closed, "manual stop closes reconnected TLS endpoints");
    }
}
