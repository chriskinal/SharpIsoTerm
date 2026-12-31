// SPDX-License-Identifier: MIT
// Copyright (c) 2026 The SharpIsoTerm contributors
//
// Self-test of the Byte Command Protocol link: ProemionLink attached to VirtualTerminalStack,
// against a simulated device on loopback whose bus is the self-test's implement (channel 1,
// upstream's VT client in the native library). Checks the setup (the device's name, its bitrate
// asked and set only when it differs), the bytes on the wire against the manual's examples,
// frames both ways with and without timestamps and in the extended format, what is not a frame,
// the error status, a device gone silent (dropped after 1.5 s, back at once, a key held when it
// went aborted, the claims sent again), and a stop.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpIsoTerm;
using SharpIsoTerm.Interop;

public static class ProemionLinkTest
{
    static byte[] Pdu(byte command, params byte[] data)
    {
        var m = new byte[5 + data.Length];
        m[0] = 0x43;
        m[1] = (byte)(1 + data.Length);
        m[2] = command;
        data.CopyTo(m, 3);
        byte x = 0;
        for (int i = 0; i < m.Length - 2; i++) x ^= m[i];
        m[^2] = x;
        m[^1] = 0x0D;
        return m;
    }

    /// <summary>A Byte Command Protocol device on loopback, enough of one to test the link: one
    /// connection at a time, the device ID, the bitrate commands, the error status, and frames
    /// to and from the test implement's channel.</summary>
    sealed class FakeDevice : IDisposable
    {
        TcpListener? listener;
        Thread? thread;
        readonly object sendLock = new();
        volatile Socket? current;
        volatile bool stopping;
        public volatile bool Silent;      // the current connection hears nothing more from us
        public volatile bool Refuse;      // new connections are closed at once
        public byte BitrateKey = 0x05;    // 500 kbit/s until the host sets another
        public int Connections, BadPdus;
        public readonly ConcurrentQueue<byte[]> Commands = new();   // every PDU the host sent that is not a frame: command, data
        public readonly ConcurrentQueue<byte[]> Frames = new();     // frames the host sent: id (4, little-endian), data
        public readonly ConcurrentQueue<byte[]> Raw = new();        // those frames as they came, whole PDUs
        public int Port { get; }

        public FakeDevice()
        {
            // A port nothing listens on until Start.
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }

        public void Start()
        {
            listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
            thread = new Thread(Run) { IsBackground = true, Name = "fake-proemion" };
            thread.Start();
        }

        /// <summary>Raw bytes from the device to the host.</summary>
        public void Inject(byte[] bytes)
        {
            var s = current;
            if (s == null || Silent) return;
            lock (sendLock) { try { s.Send(bytes); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { } }
        }

        /// <summary>A frame from the bus (the implement) to the host: 29-bit, no timestamp.</summary>
        public void FromBus(uint id, ReadOnlySpan<byte> data)
        {
            var body = new byte[4 + data.Length];
            for (int i = 0; i < 4; i++) body[i] = (byte)(id >> (8 * (3 - i)));
            data.CopyTo(body.AsSpan(4));
            Inject(Pdu(0x02, body));
        }

        void Run()
        {
            while (!stopping)
            {
                Socket s;
                try { s = listener!.AcceptSocket(); }
                catch (Exception) { return; }
                try
                {
                    if (Refuse) { s.Close(); continue; }
                    s.NoDelay = true;
                    Connections++;
                    Silent = false;
                    current = s;
                    Serve(s);
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException) { }
                current = null;
                try { s.Close(); } catch { }
            }
        }

        void Serve(Socket s)
        {
            var buf = new byte[65536];
            int have = 0;
            while (!stopping)
            {
                while (have >= 2 && have >= buf[1] + 4)
                {
                    int total = buf[1] + 4;
                    var pdu = buf.AsSpan(0, total).ToArray();
                    Buffer.BlockCopy(buf, total, buf, 0, have - total);
                    have -= total;
                    byte x = 0;
                    for (int i = 0; i < total - 2; i++) x ^= pdu[i];
                    if (pdu[0] != 0x43 || pdu[^1] != 0x0D || pdu[^2] != x || total < 5) { BadPdus++; continue; }
                    if (!Silent) Handle(pdu);
                }
                if (!s.Poll(20000, SelectMode.SelectRead)) continue;
                int n = s.Receive(buf, have, buf.Length - have, SocketFlags.None);
                if (n == 0) return;
                have += n;
            }
        }

        void Handle(byte[] pdu)
        {
            byte command = pdu[2];
            var data = pdu.AsSpan(3, pdu.Length - 5).ToArray();
            if (command == 0x00 || command == 0x02)
            {
                int idLength = command == 0x02 ? 4 : 2;
                uint id = 0;
                for (int i = 0; i < idLength; i++) id = id << 8 | data[i];
                var payload = data.AsSpan(idLength).ToArray();
                Raw.Enqueue(pdu);
                Frames.Enqueue(BitConverter.GetBytes(id).Concat(payload).ToArray());
                // Onto the bus: the implement on channel 1.
                if (command == 0x02)
                    unsafe { fixed (byte* p = payload) IsoShim.isoshim_receive(1, id, p, payload.Length, 1); }
                return;
            }
            Commands.Enqueue(new[] { command }.Concat(data).ToArray());
            switch (command)
            {
                case 0x40: Inject(Pdu(0x40, Encoding.ASCII.GetBytes("CANlink fake"))); break;
                case 0x42: Inject(Pdu(0x42, 0, 0)); break;
                case 0x56: Inject(Pdu(0x56, BitrateKey)); break;
                case 0x57: BitrateKey = data[0]; Inject(Pdu(0x57, BitrateKey)); break;
                default: Inject(Pdu(0x48)); break;
            }
        }

        public void Dispose()
        {
            stopping = true;
            try { listener?.Stop(); } catch { }
            try { current?.Close(); } catch { }
            thread?.Join(2000);
        }
    }

    static byte[] Pool(string name)
    {
        using Stream s = typeof(ProemionLinkTest).Assembly.GetManifestResourceStream(name)!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    public static bool Run(Action<string> log) => Task.Run(() => RunAsync(log)).GetAwaiter().GetResult();

    static async Task<bool> RunAsync(Action<string> log)
    {
        log("--- a Byte Command Protocol gateway, ProemionLink");
        int failures = 0;
        void Check(string what, bool pass)
        {
            if (!pass) failures++;
            log($"  {(pass ? "ok  " : "FAIL")} {what}");
        }
        async Task<bool> Until(Func<bool> done, int ms = 5000)
        {
            var clock = Stopwatch.StartNew();
            while (!done() && clock.ElapsedMilliseconds < ms) await Task.Delay(5);
            return done();
        }
        // The frames the host sent, as (id, data).
        static uint Id(byte[] f) => BitConverter.ToUInt32(f, 0);
        // A soft key activation from the terminal for key 5000 (code 1 pressed, 3 aborted).
        static bool Key(byte[] f, byte code) =>
            f.Length >= 8 && (Id(f) & 0x00FF0000) == 0x00E60000 && f[4] == 0x00 && f[5] == code && f[6] == 0x88 && f[7] == 0x13;
        static bool OwnClaim(byte[] f) => (Id(f) & 0x00FFFFFF) == 0x00EEFF26;
        static bool ClaimRequest(byte[] f) =>
            f.Length >= 7 && (Id(f) & 0x00FFFF00) == 0x00EAFF00 && f[4] == 0x00 && f[5] == 0xEE && f[6] == 0x00;

        bool badRate = false;
        try { _ = new ProemionLink("127.0.0.1", 1, 300000); }
        catch (ArgumentException) { badRate = true; }
        Check("a bitrate the protocol doesn't have: refused", badRate);

        using var device = new FakeDevice();
        using var link = new ProemionLink("127.0.0.1", device.Port);
        int ups = 0, downs = 0;
        string? info = null;
        LinkCloseReason lastReason = LinkCloseReason.ShuttingDown;
        string lastDetail = "";
        var heard = new ConcurrentQueue<(int Channel, uint Id, bool Extended, byte[] Data)>();
        link.FrameReceived += (channel, id, data, extended, _) => heard.Enqueue((channel, id, extended, data.ToArray()));
        var failed = new ConcurrentQueue<string>();
        link.ConnectFailed += (_, why) => failed.Enqueue(why);
        var errors = new ConcurrentQueue<(ProemionErrors Flags, int Last)>();
        link.ErrorStatusReceived += (flags, last) => errors.Enqueue((flags, last));

        ulong? active = null;
        IReadOnlyList<WorkingSetInfo>? sets = null;
        var screens = new ConcurrentQueue<string>();
        var stack = new VirtualTerminalStack(new VirtualTerminalOptions
        {
            PacketsPerCts = 255,
            // Channel 0 is the terminal's, to the device; channel 1 is the implement's, the device's bus.
            Send = (channel, id, data, extended) =>
            {
                if (channel == 0) link.Send(0, id, data, extended);
                else device.FromBus(id, data);
            },
        });
        var vt = stack.Terminals[0];
        vt.WorkingSetsChanged += (a, list) => { active = a; sets = list; };
        vt.Message += json => { if (json.StartsWith("{\"type\":\"screen\"")) screens.Enqueue(json); };
        stack.Attach(link);
        // After Attach, so the stack has queued a link change before the checks act on it.
        link.Connected += i => { info = i; Interlocked.Increment(ref ups); };
        link.Disconnected += (why, detail) => { lastReason = why; lastDetail = detail; Interlocked.Increment(ref downs); };
        stack.Start();
        try
        {
            link.Start();
            // Windows takes about 2 s to refuse a loopback port nothing listens on, so the first
            // try ends at the link's own 1 s limit there: wait for it, then for a few more tries.
            await Until(() => failed.Count > 0, 3000);
            await Task.Delay(700);
            Check($"no device: the link stays down and says why, once (\"{failed.FirstOrDefault()}\")", !link.IsConnected && failed.Count == 1);
            device.Start();
            Check("the device is there: link up", await Until(() => ups == 1 && link.IsConnected, 3000));
            var setup = device.Commands.Take(3).Select(c => Convert.ToHexString(c)).ToArray();
            Check($"setup: {string.Join(", ", setup)} (device ID, bitrate?, set 250 kbit/s as it was 500)",
                setup.SequenceEqual(new[] { "40", "56", "5704" }) && device.BitrateKey == 0x04);
            Check($"the device's name reported: \"{info}\"", info == $"127.0.0.1:{device.Port} (CANlink fake)");
            Check("the error status is asked for and reported", await Until(() => errors.Count == 1, 1000) && errors.First() == (ProemionErrors.None, 0));
            Check("the bus is asked for address claims", await Until(() => device.Frames.Any(ClaimRequest), 2000));

            // The manual's examples, as the link writes them: 11-bit id 0x789 with 8 bytes, and
            // the same on the second channel in the extended format.
            byte[] eight = { 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18 };
            link.Send(0, 0x789, eight, extended: false);
            Check("a standard frame goes out as the manual's example (checksum 0xCE)",
                await Until(() => device.Raw.Any(p => p[2] == 0x00), 1000)
                && Convert.ToHexString(device.Raw.First(p => p[2] == 0x00)) == "430B0007891112131415161718CE0D");
            link.Send(1, 0x789, eight, extended: false);
            Check("and on channel 1 as its extended example (checksum 0x19)",
                await Until(() => device.Commands.Any(c => c[0] == 0xD0), 1000)
                && Convert.ToHexString(Pdu(0xD0, device.Commands.First(c => c[0] == 0xD0).Skip(1).ToArray())) == "430DD0010007891112131415161718190D");
            Check("every PDU from the host has a good checksum", device.BadPdus == 0);

            // From the device: a standard frame with a timestamp, a 29-bit one with a timestamp and
            // no data, one on channel 1 in the extended format; and what is not a frame: junk, a
            // PDU with a wrong checksum, a remote frame, transmit feedback, a module's message.
            int before = heard.Count;
            var wrong = Pdu(0x02, 0x18, 0xE6, 0x26, 0x80, 0xFF);
            wrong[^2] ^= 0x55;
            device.Inject(new byte[] { 0x00, 0x43, 0x0D, 0xFF }
                .Concat(Pdu(0x01, 0x01, 0x23, 0xAA, 0xBB, 0x00, 0x00, 0x30, 0x39))
                .Concat(wrong)
                .Concat(Pdu(0x06, 0x18, 0xE6, 0x26, 0x80, 0x08))
                .Concat(Pdu(0x22, 0x18, 0xE6, 0x26, 0x80, 0x01))
                .Concat(Pdu(0x03, 0x1F, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x30, 0x3A))
                .Concat(Pdu(0xD0, 0x80, 0x02, 0x18, 0xE6, 0x26, 0x80, 0x01))
                .Concat(Pdu(0xD0, 0x01, 0x02, 0x18, 0xE6, 0x26, 0x80, 0x43, 0x0D))
                .ToArray());
            Check("frames with timestamps and one on channel 1 come through; junk, a bad checksum, a remote frame, feedback and a module's message don't",
                await Until(() => heard.Count >= before + 3, 1000)
                && heard.Skip(before).Count() == 3
                && heard.Skip(before).First() is var f1 && f1.Channel == 0 && f1.Id == 0x123 && !f1.Extended && f1.Data.SequenceEqual(new byte[] { 0xAA, 0xBB })
                && heard.Skip(before + 1).First() is var f2 && f2.Id == 0x1FFFFFFF && f2.Extended && f2.Data.Length == 0
                && heard.Skip(before + 2).First() is var f3 && f3.Channel == 1 && f3.Id == 0x18E62680 && f3.Extended && f3.Data.SequenceEqual(new byte[] { 0x43, 0x0D }));
            device.Inject(Pdu(0x42, 0x09, 0x03));
            Check("bus-off and a receive overflow reported, with the controller's last error",
                await Until(() => errors.Count == 2, 1000) && errors.Last() == (ProemionErrors.BusOff | ProemionErrors.ReceiveOverflow, 3));

            byte[] pool = Pool("VT3TestPool.iop");
            await stack.InvokeAsync(() => { unsafe { fixed (byte* p = pool) return IsoShim.isoshim_test_implement(0, p, pool.Length); } });
            bool ready = await Until(() => sets?.Any(s => s.State == PoolState.Ready) == true, 20000);
            Check($"the implement's pool came through the device ({device.Frames.Count} frames to the bus)", ready);
            if (ready)
            {
                await vt.ActivateAsync(sets!.First(s => s.State == PoolState.Ready).Name);
                Check("its screen is shown", await Until(() => screens.Any(x => x.Contains("\"mask\":1000,"))));
                Check("soft key 5000 pressed: sent", await vt.SoftKeyAsync(5000, KeyState.Pressed));
                Check("the press reached the bus", await Until(() => device.Frames.Any(f => Key(f, 1)), 2000));

                // Silent: the link asks the device for its bitrate, gets no answer and drops.
                var cut = Stopwatch.StartNew();
                device.Refuse = true;
                device.Silent = true;
                bool down = await Until(() => downs == 1, 4000);
                Check($"the device gone silent: the link drops after {cut.ElapsedMilliseconds} ms, reason timeout (\"{lastDetail}\")",
                    down && lastReason == LinkCloseReason.Timeout && cut.ElapsedMilliseconds is > 1000 and < 2500);
                Check("the release while down is dropped", await vt.SoftKeyAsync(5000, KeyState.Released) && link.FramesDropped > 0);
                int cutAt = device.Frames.Count;
                device.Refuse = false;
                Check("the link is back on a new connection", await Until(() => ups == 2, 3000) && device.Connections == 2);
                Check("the bitrate is asked again and not set again", device.Commands.Count(c => c[0] == 0x57) == 1);
                Check("the terminal claims its address again, then asks for everyone's",
                    await Until(() => { var l = device.Frames.ToArray().Skip(cutAt).ToList(); int c = l.FindIndex(OwnClaim), r = l.FindIndex(ClaimRequest); return c >= 0 && c < r; }, 2000));
                Check("the held key is aborted", await Until(() => device.Frames.Any(f => Key(f, 3)), 2000));
                Check("the terminal still has the implement", await Until(() => active != null && sets?.Any(s => s.State == PoolState.Ready) == true, 5000));
            }
        }
        finally
        {
            link.Stop();
            stack.Stop();
        }
        Check("stopped: link down", !link.IsConnected && lastReason == LinkCloseReason.ShuttingDown);
        log(failures == 0 ? "PASS: the Byte Command Protocol link" : $"FAIL: the Byte Command Protocol link, {failures} checks failed");
        return failures == 0;
    }
}
