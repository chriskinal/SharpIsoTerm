// SPDX-License-Identifier: MIT
// Copyright (c) 2026 The SharpIsoTerm contributors
//
// Self-test of auxiliary control (AUX-N) as a host uses it: two implements with the same pool, so
// the same object ids, and a joystick that uses those ids too, on one terminal (testpools/auxiliary.py).
// The test carries every frame, so it can turn an implement's answer into a refusal, swallow it,
// or cut a unit off.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SharpIsoTerm;
using SharpIsoTerm.Interop;

public static class AuxiliaryTest
{
    enum Answer { AsGiven, Refuse, Swallow }

    static byte[] Pool(string name)
    {
        using Stream s = typeof(AuxiliaryTest).Assembly.GetManifestResourceStream(name)!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    public static bool Run(Action<string> log) => Task.Run(() => RunAsync(log)).GetAwaiter().GetResult();

    static async Task<bool> RunAsync(Action<string> log)
    {
        log("--- auxiliary control: two implements and a joystick with the same object ids");
        int failures = 0;
        void Check(string what, bool pass)
        {
            if (!pass) failures++;
            log($"  {(pass ? "ok  " : "FAIL")} {what}");
        }
        static async Task<bool> Until(Func<bool> done, int ms = 5000)
        {
            var clock = Stopwatch.StartNew();
            while (!done() && clock.ElapsedMilliseconds < ms) await Task.Delay(5);
            return done();
        }

        // Off, and on a terminal that is not the first.
        foreach (var (on, instance, expected) in new[] { (false, (byte)0, AuxiliaryResult.Off), (true, (byte)1, AuxiliaryResult.NotPrimary) })
        {
            bool sent = false;
            using var other = new VirtualTerminalStack(new VirtualTerminalOptions { Send = (_, _, _, _) => { }, AuxiliaryControl = on, FunctionInstance = instance });
            other.Terminals[0].Message += json => sent |= json.StartsWith("{\"type\":\"aux");
            other.Start();
            var result = await other.Terminals[0].AssignAuxiliaryAsync(new(1, 31000), new(2, 31000));
            await Task.Delay(50);
            Check($"{(on ? "function instance 1" : "auxiliary control off")}: {result}, {(sent ? "an" : "no")} aux message", result == expected && sent == on);
        }

        IReadOnlyList<AuxiliaryFunction> functions = Array.Empty<AuxiliaryFunction>();
        IReadOnlyList<AuxiliaryInput> inputs = Array.Empty<AuxiliaryInput>();
        IReadOnlyList<WorkingSetInfo> sets = Array.Empty<WorkingSetInfo>();
        var events = new ConcurrentQueue<(AuxiliaryEvent Event, AuxiliaryFunction? Shown)>();
        var cut = new ConcurrentDictionary<int, bool>(); // source addresses nothing is carried from
        var screens = new ConcurrentQueue<string>();
        string lastAux = "";
        var answer = Answer.AsGiven;
        bool threw = false;
        var stack = new VirtualTerminalStack(new VirtualTerminalOptions
        {
            AuxiliaryControl = true,
            Send = (channel, id, data, extended) =>
            {
                if (channel == 1 && cut.ContainsKey((int)(id & 0xFF))) return;
                Span<byte> frame = stackalloc byte[data.Length];
                data.CopyTo(frame);
                // An implement's answer to an assignment (ISO 11783-6 J.7.6): byte 4, bit 1 is the refusal.
                if (channel == 1 && ((id >> 16) & 0xFF) == 0xE7 && data.Length == 8 && data[0] == 0x24)
                {
                    if (answer == Answer.Swallow) return;
                    if (answer == Answer.Refuse) frame[3] |= 1;
                }
                unsafe { fixed (byte* p = frame) IsoShim.isoshim_receive(1 - channel, id, p, frame.Length, extended ? 1 : 0); }
            },
        });
        var vt = stack.Terminals[0];
        vt.WorkingSetsChanged += (_, list) => sets = list;
        vt.AuxiliaryChanged += (f, i) => { functions = f; inputs = i; };
        vt.AuxiliaryAssignment += e => events.Enqueue((e, functions.FirstOrDefault(f => f.Id == e.Function)));
        vt.Message += json =>
        {
            if (json.StartsWith("{\"type\":\"screen\"")) screens.Enqueue(json);
            if (json.StartsWith("{\"type\":\"aux\"")) lastAux = json;
        };
        stack.HandlerFailed += e => { threw = true; log($"  handler threw: {e.Message}"); };
        stack.Start();
        try
        {
            byte[] implement = Pool("aux_functions.iop"), joystick = Pool("aux_inputs.iop");
            await stack.InvokeAsync(() =>
            {
                unsafe
                {
                    fixed (byte* p = implement)
                    {
                        IsoShim.isoshim_test_aux_implement(0, p, implement.Length, null, 0);
                        IsoShim.isoshim_test_aux_implement(0, p, implement.Length, null, 0);
                    }
                    fixed (byte* p = joystick)
                    fixed (ushort* ids = new ushort[] { 31000, 31001, 31002 })
                        return IsoShim.isoshim_test_aux_implement(0, p, joystick.Length, ids, 3);
                }
            });
            bool up = await Until(() => functions.Count == 12 && inputs.Count == 3 && functions.All(f => f.Ready) && inputs.All(i => i.Ready), 20000);
            Check($"{functions.Count} functions, {inputs.Count} inputs, all ready", up);
            if (!up) { log($"  {lastAux}"); return false; }
            ulong[] names = functions.Select(f => f.Id.Name).Distinct().OrderBy(n => n & 0x1FFFFF).ToArray();
            ulong stick = inputs[0].Id.Name;
            AuxiliaryId a0 = new(names[0], 31000), b0 = new(names[1], 31000), button = new(stick, 31000), buttonB = new(stick, 31002);
            AuxiliaryFunction F(AuxiliaryId id) => functions.First(f => f.Id == id);
            int Address(ulong name) => sets.First(s => s.Name == name).Address;
            Check("the same object id in all three units", names.Length == 2 && !names.Contains(stick) && inputs.Any(i => i.Id == button));
            Check("labels and kinds", F(a0).Label == "Boom fold" && F(a0).Kind == AuxiliaryKind.MomentarySwitch
                && inputs.First(i => i.Id.ObjectId == 31001) is { Label: "Stick X", Kind: AuxiliaryKind.Analogue });
            Check("the designators, as draw lists", lastAux.Contains("\"s\":\"Boom f\"") && lastAux.Contains("\"s\":\"Button\"") && lastAux.Contains("\"t\":\"rect\""));
            Check("nothing assigned", functions.All(f => f.State == AuxiliaryState.Unassigned && f.Input == null));

            async Task<bool> Outcome(AuxiliaryOutcome outcome, AuxiliaryId function, AuxiliaryId? input, int ms = 5000)
            {
                bool Is((AuxiliaryEvent Event, AuxiliaryFunction? Shown) e) => e.Event.Outcome == outcome && e.Event.Function == function && e.Event.Input == input;
                bool heard = await Until(() => events.Any(Is), ms);
                if (!heard) log($"  heard: {string.Join("; ", events.Select(e => e.Event))}");
                // The list shows it before the event says it.
                bool shown = heard && events.First(Is).Shown is var f && (outcome == AuxiliaryOutcome.Lost ? f == null : f?.Input == (outcome == AuxiliaryOutcome.Assigned ? input : null));
                events.Clear();
                return shown;
            }

            // Two working sets with overlapping ids.
            Check("why not: kinds, critical, restricted, no such input or function",
                await vt.CheckAuxiliaryAsync(a0, new(stick, 31001)) == AuxiliaryResult.KindMismatch
                && await vt.CheckAuxiliaryAsync(new(names[0], 31003), button) == AuxiliaryResult.Critical
                && await vt.CheckAuxiliaryAsync(new(names[0], 31003), buttonB) == AuxiliaryResult.Ok
                && await vt.CheckAuxiliaryAsync(new(names[0], 31005), button) == AuxiliaryResult.Restricted
                && await vt.CheckAuxiliaryAsync(a0, new(names[1], 31000)) == AuxiliaryResult.NoInput
                && await vt.CheckAuxiliaryAsync(button, button) == AuxiliaryResult.NoFunction);
            Check("the first implement's 31000 to the joystick's 31000: Ok, then assigned",
                await vt.AssignAuxiliaryAsync(a0, button) == AuxiliaryResult.Ok && await Outcome(AuxiliaryOutcome.Assigned, a0, button));
            Check("the second implement's 31000: still unassigned", F(b0).State == AuxiliaryState.Unassigned && functions.Count(f => f.Input != null) == 1);
            Check("the first implement's mask shows the input and its unit", await Until(() => screens.LastOrDefault()?.Contains("\"s\":\"Button\"") == true
                && screens.Last().Contains("\"s\":\"Stick\"")));
            Check("both on one input", await vt.AssignAuxiliaryAsync(b0, button) == AuxiliaryResult.Ok && await Outcome(AuxiliaryOutcome.Assigned, b0, button) && F(a0).Input == button);
            Check("a function that shares no input: in use", await vt.AssignAuxiliaryAsync(new(names[0], 31004), button) == AuxiliaryResult.InUse);
            Check("the second's removed, the first's kept",
                await vt.UnassignAuxiliaryAsync(b0) == AuxiliaryResult.Ok && await Outcome(AuxiliaryOutcome.Unassigned, b0, null)
                && F(b0).State == AuxiliaryState.Unassigned && F(a0).Input == button);

            // Refusals. The implement's own answer is changed on its way.
            answer = Answer.Refuse;
            await vt.AssignAuxiliaryAsync(b0, buttonB);
            Check("refused: failed, no input shown, the other function as it was",
                await Outcome(AuxiliaryOutcome.Rejected, b0, buttonB) && F(b0) is { State: AuxiliaryState.Failed, Input: null } && F(b0).Wanted == buttonB && F(a0).Input == button);
            answer = Answer.AsGiven;
            await vt.AssignAuxiliaryAsync(b0, buttonB);
            Check("asked again: assigned", await Outcome(AuxiliaryOutcome.Assigned, b0, buttonB) && F(b0) is { State: AuxiliaryState.Assigned, Wanted: null });

            // No answer: the old input is shown until the change has failed.
            answer = Answer.Swallow;
            await vt.AssignAuxiliaryAsync(b0, button);
            Check("moved, no answer yet: assigning, the confirmed input still shown",
                await Until(() => F(b0).State == AuxiliaryState.Assigning) && F(b0).Input == buttonB && F(b0).Wanted == button);
            Check("no answer to three tries: not available, no input", await Outcome(AuxiliaryOutcome.NotAvailable, b0, button, 10000) && F(b0) is { State: AuxiliaryState.Failed, Input: null });

            // The implement goes while an assignment is on its way.
            await vt.AssignAuxiliaryAsync(b0, buttonB);
            await Until(() => F(b0).State == AuxiliaryState.Assigning);
            cut[Address(names[1])] = true;
            Check("the implement gone during an assignment: lost, its functions gone, the first's kept",
                await Outcome(AuxiliaryOutcome.Lost, b0, null, 8000) && functions.Count == 6 && F(a0).Input == button);

            // The joystick goes: 300 ms without its maintenance message.
            answer = Answer.AsGiven;
            cut[Address(stick)] = true;
            Check("the joystick gone: removed, no input shown", await Outcome(AuxiliaryOutcome.Removed, a0, button) && inputs.All(i => !i.Ready));
            Check("the joystick's inputs go with it", await Until(() => inputs.Count == 0, 8000));
            Check("no handler threw", !threw);
        }
        finally { stack.Stop(); }
        log(failures == 0 ? "PASS: auxiliary control" : $"FAIL: auxiliary control, {failures} checks failed");
        return failures == 0;
    }
}
