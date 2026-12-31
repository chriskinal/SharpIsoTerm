// SPDX-License-Identifier: MIT
// Copyright (c) 2026 The SharpIsoTerm contributors
//
// A CAN gateway that speaks Proemion's Byte Command Protocol over TCP (docs.proemion.com, "Byte
// Command Manual"): Proemion's CANlink Wi-Fi devices, and any gateway built to the same protocol
// (what AgIsoStack++'s ProemionCANLinkInterface and AOG-TaskController connect to). It connects,
// sets the bus to the bitrate, carries every frame both ways, and connects again on its own when
// the device goes quiet or the connection drops. docs/TRANSPORT.md section 4.
using System;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace SharpIsoTerm;

/// <summary>What a Byte Command Protocol device reports in its error status (its first byte).</summary>
[Flags]
public enum ProemionErrors : byte
{
    None = 0,
    /// <summary>Frames from the bus were lost in the device.</summary>
    ReceiveOverflow = 1,
    /// <summary>A frame could not be sent to the bus in time.</summary>
    TransmitTimeout = 2,
    ErrorCounterOverflow = 4,
    BusOff = 8,
    HostSyntax = 16,
    HostFormat = 32,
    /// <summary>The device could not send to this host fast enough: frames from the bus were lost.</summary>
    HostTransmitOverflow = 64,
}

/// <summary>
/// A link to the bus through a gateway that speaks Proemion's Byte Command Protocol over TCP.
/// Frames from the bus come through <see cref="FrameReceived"/> on the link's own thread, as do
/// the other events; <see cref="Send"/> may be called from any thread. For a
/// <see cref="VirtualTerminalStack"/>,
/// <see cref="VirtualTerminalLink.Attach(VirtualTerminalStack, ProemionLink)"/> wires the two.
/// </summary>
/// <remarks>
/// The protocol has no heartbeat, so the link makes one: a device not heard from for half a second
/// is asked for its bitrate, and one that then stays quiet for a second more is taken as gone. The
/// device keeps a bitrate it is given (its manual: stored permanently), so it is set only when it
/// differs.
/// </remarks>
public sealed class ProemionLink : IDisposable
{
    public const int DefaultPort = 30000;
    // ConnectMs: a connection attempt made during a cut waits no longer than this once it is over.
    // SetupMs: for each answer while the bitrate is settled (the first round trip over Wi-Fi can be slow).
    // QuietMs, then ProbeMs: a dead link is closed after 1.5 s, and what was not yet sent is dropped.
    const int ConnectMs = 1000, RetryMs = 250, SetupMs = 1500, QuietMs = 500, ProbeMs = 1000;
    const byte Sof = 0x43, Eof = 0x0D;
    // Frames: 0x00 to 0x03, bit 0 a trailing 32-bit timestamp, bit 1 a 29-bit id.
    const byte Frame11 = 0x00, Frame29 = 0x02, FrameLast = 0x03;
    const byte DeviceId = 0x40, ErrorStatus = 0x42, ErrorStatusTimed = 0x43, GetBitrate = 0x56, SetBitrate = 0x57;
    // 0xD0 to 0xDF: the channel, then a command as above.
    const byte Extended = 0xD0, ExtendedLast = 0xDF;

    readonly string host;
    readonly int port, bitrate;
    readonly byte bitrateKey;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly object outLock = new();
    readonly AutoResetEvent outReady = new(false);
    byte[] pending = new byte[4096];
    int pendingLength;
    Thread? thread, writer;
    volatile Socket? socket;
    volatile bool stopping, up;
    long dropped;
    string lastFailure = "";

    /// <summary>A device at this address (an IP address or a host name).</summary>
    public ProemionLink(string host, int port = DefaultPort, int bitrate = 250000)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.port = port;
        this.bitrate = bitrate;
        bitrateKey = bitrate switch
        {
            10000 => 0x00, 20000 => 0x01, 50000 => 0x02, 100000 => 0xFE, 125000 => 0x03,
            250000 => 0x04, 500000 => 0x05, 800000 => 0x06, 1000000 => 0x07,
            _ => throw new ArgumentException("Byte Command Protocol bitrates: 10, 20, 50, 100, 125, 250, 500, 800 kbit/s or 1 Mbit/s", nameof(bitrate)),
        };
    }

    /// <summary>A frame from the bus (on the link's thread: hand it on and return). The channel is
    /// the device's (0 unless it has more than one bus); the time is this link's receive time in
    /// microseconds (wraps).</summary>
    public event LinkFrameHandler? FrameReceived;
    /// <summary>The link is up and the bus at the bitrate: the device's address, and its ID
    /// string if it gave one.</summary>
    public event Action<string>? Connected;
    /// <summary>The link is down, and why. It is tried again on its own.</summary>
    public event Action<LinkCloseReason, string>? Disconnected;
    /// <summary>A try that ended before the link came up, and why: raised when the reason
    /// changes, not on every retry.</summary>
    public event Action<LinkCloseReason, string>? ConnectFailed;
    /// <summary>The device's error status, on connecting and whenever it changes: the flags, and
    /// the CAN controller's last error code (0 none, 1 stuff, 2 form, 3 not acknowledged, 4 and 5
    /// bit, 6 CRC).</summary>
    public event Action<ProemionErrors, int>? ErrorStatusReceived;
    /// <summary>A handler threw; the link carries on.</summary>
    public event Action<Exception>? HandlerFailed;

    public bool IsConnected => up;
    public int Bitrate => bitrate;
    /// <summary>Frames given to <see cref="Send"/> while the link was down, dropped.</summary>
    public long FramesDropped => Interlocked.Read(ref dropped);

    public void Start()
    {
        if (thread != null) return;
        stopping = false;
        thread = new Thread(Run) { IsBackground = true, Name = "ProemionLink" };
        thread.Start();
    }

    /// <summary>Closes the link and ends its thread.</summary>
    public void Stop()
    {
        var t = thread;
        if (t == null) return;
        stopping = true;
        Abort(socket);
        if (Thread.CurrentThread != t) t.Join();
        thread = null;
    }

    public void Dispose() => Stop();

    /// <summary>Sends a frame to the bus. Dropped while the link is down (a frame is never held
    /// for the next link). Any thread; returns at once.</summary>
    public void Send(int channel, uint id, ReadOnlySpan<byte> data, bool extended)
    {
        if (data.Length > 8) throw new ArgumentException("A CAN frame holds at most 8 bytes.", nameof(data));
        if (channel < 0 || channel > 127) throw new ArgumentOutOfRangeException(nameof(channel));
        lock (outLock)
        {
            if (!up)
            {
                dropped++;
                return;
            }
            // The id, most significant byte first, then the data. A channel after the first goes
            // in the extended format: 0xD0, the channel, then the same.
            int idLength = extended ? 4 : 2, wrap = channel > 0 ? 2 : 0;
            Span<byte> m = Reserve(5 + wrap + idLength + data.Length);
            int at = 2;
            if (wrap > 0)
            {
                m[at++] = Extended;
                m[at++] = (byte)channel;
            }
            m[at++] = extended ? Frame29 : Frame11;
            uint shown = extended ? id & 0x1FFFFFFF : id & 0x7FF;
            for (int i = idLength - 1; i >= 0; i--) m[at++] = (byte)(shown >> (8 * i));
            data.CopyTo(m.Slice(at));
            Seal(m);
        }
        outReady.Set();
    }

    // A PDU: SOF, the length of command and data, the command, the data, the XOR of all those, EOF.
    // Fills in all but the command and data.
    static void Seal(Span<byte> m)
    {
        m[0] = Sof;
        m[1] = (byte)(m.Length - 4);
        m[^2] = Xor(m.Slice(0, m.Length - 2));
        m[^1] = Eof;
    }

    static byte Xor(ReadOnlySpan<byte> b)
    {
        byte x = 0;
        foreach (byte v in b) x ^= v;
        return x;
    }

    static byte[] Pdu(byte command, params byte[] data)
    {
        var m = new byte[5 + data.Length];
        m[2] = command;
        data.CopyTo(m, 3);
        Seal(m);
        return m;
    }

    // Under outLock: room for n more bytes in the outgoing buffer.
    Span<byte> Reserve(int n)
    {
        if (pendingLength + n > pending.Length) Array.Resize(ref pending, Math.Max(pending.Length * 2, pendingLength + n));
        var span = pending.AsSpan(pendingLength, n);
        pendingLength += n;
        return span;
    }

    void Queue(byte[] pdu)
    {
        lock (outLock)
        {
            if (!up) return;
            pdu.CopyTo(Reserve(pdu.Length));
        }
        outReady.Set();
    }

    void Raise(Action handler)
    {
        try { handler(); }
        catch (Exception e)
        {
            try { HandlerFailed?.Invoke(e); } catch { }
        }
    }

    static void Abort(Socket? s)
    {
        if (s == null) return;
        // Linger 0: the kernel drops what is unsent instead of delivering it late.
        try { s.LingerState = new LingerOption(true, 0); } catch { }
        try { s.Close(); } catch { }
    }

    void Run()
    {
        while (!stopping)
        {
            Connection();
            for (var end = clock.ElapsedMilliseconds + RetryMs; !stopping && clock.ElapsedMilliseconds < end;) Thread.Sleep(10);
        }
    }

    // One connection, from connecting to closed.
    void Connection()
    {
        var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        socket = s;
        (LinkCloseReason Reason, string Detail) result;
        try { result = Session(s); }
        catch (OperationCanceledException) { result = (LinkCloseReason.Lost, "connect timed out"); }
        catch (Exception e) { result = (LinkCloseReason.Lost, e.Message); }
        bool wasUp;
        lock (outLock)
        {
            wasUp = up;
            up = false;
            pendingLength = 0;
        }
        Abort(s);
        outReady.Set();
        writer?.Join();
        writer = null;
        socket = null;
        if (stopping) result = (LinkCloseReason.ShuttingDown, "stopped");
        if (wasUp) Raise(() => Disconnected?.Invoke(result.Reason, result.Detail));
        else if (!stopping && result.Detail != lastFailure)
        {
            lastFailure = result.Detail;
            Raise(() => ConnectFailed?.Invoke(result.Reason, result.Detail));
        }
    }

    (LinkCloseReason, string) Session(Socket s)
    {
        using (var cts = new CancellationTokenSource(ConnectMs))
            s.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
        var rx = new Receiver(s, clock);

        // The device's name, then its bitrate: set only if it differs (the device stores it for
        // good). What the bus sends meanwhile is counted and dropped.
        s.Send(Pdu(DeviceId));
        s.Send(Pdu(GetBitrate));
        string device = "";
        bool set = false;
        int frames = 0;
        for (long end = clock.ElapsedMilliseconds + SetupMs; ;)
        {
            if (stopping) return (LinkCloseReason.ShuttingDown, "stopped");
            long left = end - clock.ElapsedMilliseconds;
            if (left <= 0)
            {
                if (!set)
                {
                    // No answer to the question: set it anyway.
                    s.Send(Pdu(SetBitrate, bitrateKey));
                    set = true;
                    end = clock.ElapsedMilliseconds + SetupMs;
                    continue;
                }
                // Frames only arrive at the bus's own bitrate, so a device that sends them is
                // usable without having confirmed it.
                if (frames > 0) break;
                return (LinkCloseReason.Timeout, rx.HeardAnything ? $"the device did not confirm {bitrate} bit/s" : "no answer from the device");
            }
            if (!rx.Next((int)Math.Min(left, 100), out _, out byte command, out var data)) continue;
            if (command <= FrameLast) frames++;
            else if (command == DeviceId) device = Printable(data);
            else if ((command == GetBitrate || command == SetBitrate) && data.Length >= 1)
            {
                if (data[0] == bitrateKey) break;
                if (set) return (LinkCloseReason.ProtocolError, $"the device did not take {bitrate} bit/s (its bitrate key is 0x{data[0]:X2})");
                s.Send(Pdu(SetBitrate, bitrateKey));
                set = true;
                end = clock.ElapsedMilliseconds + SetupMs;
            }
        }

        lastFailure = "";
        lock (outLock)
        {
            pendingLength = 0;
            up = true;
        }
        writer = new Thread(() => Write(s)) { IsBackground = true, Name = "ProemionLink-tx" };
        writer.Start();
        string info = device.Length > 0 ? $"{host}:{port} ({device})" : $"{host}:{port}";
        Raise(() => Connected?.Invoke(info));
        Queue(Pdu(ErrorStatus));
        long probedAt = -1;
        while (!stopping)
        {
            if (rx.Next(100, out int channel, out byte command, out var data))
            {
                if (command <= FrameLast)
                {
                    if (!ParseFrame(command, data, out uint id, out bool extended, out var payload)) continue;
                    var handler = FrameReceived;
                    if (handler == null) continue;
                    try { handler(channel, id, payload, extended, (uint)(clock.Elapsed.Ticks / (TimeSpan.TicksPerMillisecond / 1000))); }
                    catch (Exception e) { Raise(() => HandlerFailed?.Invoke(e)); }
                }
                else if ((command == ErrorStatus || command == ErrorStatusTimed) && data.Length >= 2)
                {
                    var flags = (ProemionErrors)(data[0] & 0x7F);
                    int last = data[1];
                    Raise(() => ErrorStatusReceived?.Invoke(flags, last));
                }
                // Anything else (remote frames, transmit feedback, replies) is not for us.
            }
            // Anything heard shows the device is there; its answer to the question needs no handling.
            long now = clock.ElapsedMilliseconds, quiet = now - rx.HeardAtMs;
            if (quiet < QuietMs) probedAt = -1;
            else if (probedAt < 0)
            {
                probedAt = now;
                Queue(Pdu(GetBitrate));
            }
            else if (now - probedAt >= ProbeMs) return (LinkCloseReason.Timeout, $"nothing heard for {quiet} ms");
        }
        return (LinkCloseReason.ShuttingDown, "stopped");
    }

    static string Printable(ReadOnlySpan<byte> data)
    {
        var text = new StringBuilder();
        foreach (byte b in data) if (b >= 0x20 && b < 0x7F) text.Append((char)b);
        return text.ToString().Trim();
    }

    /// <summary>A CAN data frame from its command (0x00 to 0x03) and data: the id, most
    /// significant byte first, up to 8 bytes, and a 32-bit timestamp after them if the command
    /// says so (dropped: the time given on is this end's).</summary>
    internal static bool ParseFrame(byte command, ReadOnlySpan<byte> data, out uint id, out bool extended, out ReadOnlySpan<byte> payload)
    {
        id = 0;
        payload = default;
        extended = (command & 2) != 0;
        int idLength = extended ? 4 : 2, stamp = (command & 1) != 0 ? 4 : 0;
        int length = data.Length - idLength - stamp;
        if (command > FrameLast || length < 0 || length > 8) return false;
        for (int i = 0; i < idLength; i++) id = id << 8 | data[i];
        id &= extended ? 0x1FFFFFFFu : 0x7FFu;
        payload = data.Slice(idLength, length);
        return true;
    }

    // Sends what is waiting in one write, until the link is down.
    void Write(Socket s)
    {
        var buffer = new byte[4096];
        while (up && !stopping)
        {
            outReady.WaitOne(100);
            int n;
            lock (outLock)
            {
                if (!up) return;
                n = pendingLength;
                if (n == 0) continue;
                if (n > buffer.Length) buffer = new byte[Math.Max(n, buffer.Length * 2)];
                pending.AsSpan(0, n).CopyTo(buffer);
                pendingLength = 0;
            }
            try
            {
                for (int sent = 0; sent < n;) sent += s.Send(buffer, sent, n - sent, SocketFlags.None);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                Abort(s); // the reader sees it and ends the link
                return;
            }
        }
    }

    // Reads whole PDUs off the socket. Bytes that are not one (no SOF, a wrong checksum or EOF)
    // are skipped one at a time until the next that is.
    sealed class Receiver
    {
        readonly Socket s;
        readonly Stopwatch clock;
        readonly byte[] buf = new byte[65536];
        int start, end;

        public Receiver(Socket s, Stopwatch clock)
        {
            this.s = s;
            this.clock = clock;
            HeardAtMs = clock.ElapsedMilliseconds;
        }

        /// <summary>When bytes last came from the device.</summary>
        public long HeardAtMs { get; private set; }
        public bool HeardAnything { get; private set; }

        /// <summary>The next PDU, or false when none was complete after waiting this long for
        /// more. An extended-format PDU is unwrapped: its channel, and the command inside. The
        /// data is valid until the next call.</summary>
        public bool Next(int ms, out int channel, out byte command, out ReadOnlySpan<byte> data)
        {
            channel = 0;
            command = 0;
            data = default;
            while (true)
            {
                while (start < end)
                {
                    if (buf[start] != Sof) { start++; continue; }
                    if (end - start < 2) break;
                    int length = buf[start + 1], total = length + 4;
                    if (length == 0) { start++; continue; }
                    if (end - start < total) break;
                    if (buf[start + total - 1] != Eof || Xor(buf.AsSpan(start, total - 2)) != buf[start + total - 2]) { start++; continue; }
                    command = buf[start + 2];
                    data = buf.AsSpan(start + 3, length - 1);
                    start += total;
                    if (command < Extended || command > ExtendedLast) return true;
                    // Channels from 128 are the device's modules, not buses.
                    if (data.Length < 2 || data[0] > 127) continue;
                    channel = data[0];
                    command = data[1];
                    data = data.Slice(2);
                    return true;
                }
                if (start > 0)
                {
                    Buffer.BlockCopy(buf, start, buf, 0, end - start);
                    end -= start;
                    start = 0;
                }
                if (!s.Poll(ms * 1000, SelectMode.SelectRead)) return false;
                int n = s.Receive(buf, end, buf.Length - end, SocketFlags.None);
                if (n == 0) throw new SocketException((int)SocketError.ConnectionReset);
                end += n;
                HeardAtMs = clock.ElapsedMilliseconds;
                HeardAnything = true;
            }
        }
    }
}
