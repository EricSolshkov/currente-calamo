using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;

namespace CurrenteCalamo;

internal interface ILinkClient
{
    void Status(string detail);
    Task OpenAsync(Hello peer, Func<Packet, bool> send, Action abort);
    Task ReceiveAsync(Packet packet);
    Task CloseAsync();
}

internal sealed class Link(Hello me, IPAddress address, string code, ILinkClient client)
{
    public async Task RunAsync(CancellationToken stop)
    {
        bool listening = me.Device == Device.Receiver;
        if (!Lan.Private(address)) throw new ArgumentException("请选择局域网 IPv4 地址");
        using var cert = listening ? Pairing.CreateServerCertificate() : null;
        using var listener = listening ? new TcpListener(address, Lan.Port) : null;
        if (listener != null)
        {
            // Wi-Fi can take longer to return than the desktop after wake-up.
            // Keep waiting for the selected IP rather than binding other adapters.
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    listener.ExclusiveAddressUse = true;
                    listener.Start(4);
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressNotAvailable
                    or SocketError.NetworkDown or SocketError.NetworkUnreachable)
                {
                    listener.Stop();
                    client.Status($"等待本机地址 {address} 恢复，地址已变更时请停止并重新选择。");
                    await Task.Delay(2000, stop);
                }
            }
        }
        string detail = listening ? "正在等待键盘端连接" : "正在连接接收端";
        while (!stop.IsCancellationRequested)
        {
            client.Status(detail);
            try
            {
                using var socket = listener != null
                    ? await listener.AcceptTcpClientAsync(stop)
                    : new TcpClient(AddressFamily.InterNetwork);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(6));
                if (!listening) await socket.ConnectAsync(address, Lan.Port, timeout.Token);
                var peer = ((IPEndPoint)socket.Client.RemoteEndPoint!).Address;
                if (!Lan.Private(peer) || (listening && peer.Equals(address))) continue;
                socket.NoDelay = true;
                using var tls = new SslStream(socket.GetStream());
                await Pairing.AuthenticateAsync(tls, cert, code, timeout.Token);
                var other = await Hello.ExchangeAsync(tls, me, timeout.Token);
                timeout.CancelAfter(Timeout.Infinite);
                await PumpAsync(tls, other, client, stop);
                detail = "连接中断，已恢复本机控制，等待重连";
            }
            catch (Exception) when (stop.IsCancellationRequested) { break; }
            catch (AuthenticationException)
            {
                detail = "验证失败，请检查配对码和两端版本";
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                or InvalidDataException or System.Text.Json.JsonException)
            {
                detail = listening ? "未连接，等待键盘端重新连接" : "暂时无法连接，正在重试，请检查地址和防火墙";
            }
            client.Status(detail);
            await Task.Delay(listening ? 350 : 2000, stop);
        }
    }

    // A full queue is treated as a broken connection. Never silently lose a key-up.
    internal static async Task PumpAsync(Stream stream, Hello other, ILinkClient client, CancellationToken stop)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ct = session.Token;
        var queue = Channel.CreateBounded<Packet>(new BoundedChannelOptions(512) { SingleReader = true });
        void Abort()
        {
            if (queue.Writer.TryComplete()) _ = session.CancelAsync();
        }
        bool Send(Packet packet)
        {
            if (!ct.IsCancellationRequested && queue.Writer.TryWrite(packet)) return true;
            Abort();
            return false;
        }

        long lastInbound = Environment.TickCount64;
        async Task Heartbeats()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(600));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (Environment.TickCount64 - Interlocked.Read(ref lastInbound) > 2600 || !Send(new(Op.Heartbeat)))
                    return;
            }
        }
        async Task Read()
        {
            while (!ct.IsCancellationRequested)
            {
                var packet = await Packet.ReadAsync(stream, ct);
                Interlocked.Exchange(ref lastInbound, Environment.TickCount64);
                if (packet.Kind != Op.Heartbeat) await client.ReceiveAsync(packet);
            }
        }
        async Task Write()
        {
            while (await queue.Reader.WaitToReadAsync(ct))
            {
                if (!queue.Reader.TryRead(out var p)) continue;
                // Combine only contiguous movement. Never reorder a click or a focus change.
                for (int i = 0; i < 31 && p.Kind == Op.Move && queue.Reader.TryPeek(out var next)
                     && next.Kind == Op.Move && next.D == p.D; i++)
                {
                    if (!queue.Reader.TryRead(out next)) break;
                    p = p with { A = p.A + next.A, B = p.B + next.B };
                }
                await p.WriteAsync(stream, ct);
            }
        }

        try
        {
            await client.OpenAsync(other, Send, Abort);
            Task[] tasks = [Write(), Read(), Heartbeats()];
            await Task.WhenAny(tasks);
            Abort();
            try { await Task.WhenAll(tasks); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        finally
        {
            Abort();
            await client.CloseAsync();
        }
    }
}
