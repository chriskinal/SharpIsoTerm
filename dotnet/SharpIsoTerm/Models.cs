// SPDX-License-Identifier: MIT
// Copyright (c) 2026 The SharpIsoTerm contributors
//
// What a host configures, and the terminal's messages as types. The screen and edit messages stay
// JSON (VirtualTerminal.Message): the page paints them, the host only relays them.
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace SharpIsoTerm;

/// <summary>Sends one CAN frame to the bus (the gateway). Called on the stack's thread; queue
/// it and return.</summary>
public delegate void FrameSender(int channel, uint id, ReadOnlySpan<byte> data, bool extended);

/// <summary>The terminals' setup. A zero (or null) takes the default shown.</summary>
public sealed class VirtualTerminalOptions
{
    /// <summary>Sends the terminals' frames. Required.</summary>
    public FrameSender? Send { get; init; }
    /// <summary>Stored pools; none: kept in memory until the process ends. (A terminal that
    /// answers "not stored" costs the implement its connection: upstream's VT client, which most
    /// implements use, waits out the reply and resets.)</summary>
    public IPoolStore? Store { get; init; }
    /// <summary>How many terminals, 1 to 4 (1): as several displays in one cab, each with its own
    /// NAME and address. Settings below are each terminal's.</summary>
    public int Count { get; init; }
    /// <summary>The NAME: identity number (3), manufacturer code (1407), function instance (0, the
    /// first terminal's; the next has one more, and so on).</summary>
    public uint Identity { get; init; }
    public ushort Manufacturer { get; init; }
    public byte FunctionInstance { get; init; }
    /// <summary>The address the first terminal claims first (0x26; the next one more, and so on).</summary>
    public byte PreferredAddress { get; init; }
    /// <summary>The data mask in pixels (480 x 480).</summary>
    public ushort MaskWidth { get; init; }
    public ushort MaskHeight { get; init; }
    /// <summary>A soft key in pixels (80 x 80); physical keys (12), keys a mask may hold (64), navigation keys (0).</summary>
    public byte KeyWidth { get; init; }
    public byte KeyHeight { get; init; }
    public byte PhysicalKeys { get; init; }
    public byte VirtualKeys { get; init; }
    public byte NavigationKeys { get; init; }
    /// <summary>VT version, 3 to 6 (5).</summary>
    public byte Version { get; init; }
    /// <summary>Supported font bitfields (0xFF, 0xFF).</summary>
    public byte SmallFonts { get; init; }
    public byte LargeFonts { get; init; }
    /// <summary>Frames per clear-to-send and per DPO, received and sent (255). One for the bus.</summary>
    public byte PacketsPerCts { get; init; }
    /// <summary>Auxiliary control, AUX-N (false): a joystick's inputs assigned to implements'
    /// functions. On, the terminal also applies the assignments each implement prefers, so turn it on
    /// only in a host that shows them (<see cref="VirtualTerminal.AuxiliaryChanged"/>) and lets the
    /// operator undo them. Only the terminal with function instance 0 makes assignments.</summary>
    public bool AuxiliaryControl { get; init; }
    /// <summary>The operator's language, as ISO 639-1: two lower case letters ("en"). With the
    /// formats and units below, the terminals report it to every implement in the Language Command
    /// when they have claimed their address and when asked. Implements choose their texts and units
    /// by it, and some show nothing until they have it. Give the app's own.</summary>
    public string? Language { get; init; }
    /// <summary>The country, as ISO 3166-1 alpha-2: two capitals, such as "GB" (none).</summary>
    public string? Country { get; init; }
    /// <summary>The units implements show their values in (metric).</summary>
    public UnitSystem Units { get; init; }
    /// <summary>A decimal comma, 1,5, instead of a point (false).</summary>
    public bool DecimalComma { get; init; }
    /// <summary>A 12 hour clock, with am and pm, instead of 24 hours (false).</summary>
    public bool TwelveHourClock { get; init; }
    /// <summary>The order of a date's parts (day, month, year).</summary>
    public DateFormat DateFormat { get; init; }
    /// <summary>How often the stack runs, at most this many milliseconds apart (5). Frames that
    /// arrive wake it at once.</summary>
    public int StepMilliseconds { get; init; }
    /// <summary>The stack's log (level 0 debug .. 4 critical, text), from this level up. Called
    /// from the stack's thread and from a pool's parsing thread.</summary>
    public Action<int, string>? Log { get; init; }
    public int LogLevel { get; init; } = 2;
}

/// <summary>The units an implement is told to use. Imperial and US differ in volume (imperial or
/// US gallons) and mass (long or short tons).</summary>
public enum UnitSystem { Metric = 0, Imperial = 1, US = 2 }

/// <summary>The order of a date's parts, as an implement is told to show them.</summary>
public enum DateFormat { DayMonthYear = 0, DayYearMonth = 1, MonthYearDay = 2, MonthDayYear = 3, YearMonthDay = 4, YearDayMonth = 5 }

/// <summary>A key or button: pressed, still held (about every 200 ms), released, or aborted (the
/// press ended without a release). A press is always followed by a release or an abort.</summary>
public enum KeyState { Released = 0, Pressed = 1, Held = 2, Aborted = 3 }

// What is pressed: an object of the pool, or the terminal's own ACK key (no object).
internal enum KeyKind { SoftKey, Button, AlarmAck }

/// <summary>What entering a value did.</summary>
public enum InputResult
{
    /// <summary>Not an enabled input field on the current screen.</summary>
    NotAnInput = 0,
    /// <summary>Entered, and sent to the implement.</summary>
    Entered = 1,
    /// <summary>Not a valid value for that field: it is unchanged and stays open.</summary>
    Invalid = -1,
}

/// <summary>An implement's pool, as the terminal has it.</summary>
public enum PoolState { Waiting, Transferring, Parsing, Ready, Failed }

/// <summary>One connected implement (working set).</summary>
public sealed record WorkingSetInfo(ulong Name, int Address, PoolState State, int Progress, int? Objects, bool? Selectable);

/// <summary>An implement showing an alarm mask. Priority 0 high, 1 medium, 2 low; acoustic signal
/// 0 highest, 1 medium, 2 lowest, 3 none.</summary>
public sealed record AlarmInfo(ulong Name, int Address, ushort Mask, int Priority, int Signal);

/// <summary>Control Audio Signal from an implement: sound the signal this many times (0: stop
/// the one sounding), at this frequency, on and off for these many milliseconds.</summary>
public sealed record AudioSignal(ulong Name, int Activations, int FrequencyHz, int OnMilliseconds, int OffMilliseconds);

/// <summary>A picture the screens refer to by id, as RGBA (4 bytes a pixel, rows top first).</summary>
public sealed record VtImage(uint Id, int Width, int Height, byte[] Rgba);

/// <summary>An auxiliary function or input: its implement's NAME and its object id there. The id
/// alone is not enough: two implements can use the same one.</summary>
public readonly record struct AuxiliaryId(ulong Name, ushort ObjectId);

/// <summary>What a function or an input is (ISO 11783-6 Table J.5). Only two of the same kind can
/// be assigned to each other.</summary>
public enum AuxiliaryKind
{
    /// <summary>A switch that stays where it is put.</summary>
    LatchingSwitch = 0,
    /// <summary>A dial or lever that stays where it is put.</summary>
    Analogue = 1,
    /// <summary>A push button.</summary>
    MomentarySwitch = 2,
    /// <summary>An axis that returns to its centre.</summary>
    AnalogueToCentre = 3,
    /// <summary>An axis that returns to 0 %.</summary>
    AnalogueToZero = 4,
    /// <summary>Three positions: latching both ways, momentary both ways, latching up only, or down only.</summary>
    ThreeWayLatching = 5, ThreeWayMomentary = 6, ThreeWayLatchingUp = 7, ThreeWayLatchingDown = 8,
    /// <summary>An axis with a latching switch at each end: returning to its centre, or staying put.</summary>
    AnalogueToCentreWithSwitches = 9, AnalogueWithSwitches = 10,
    /// <summary>Two axes at right angles: switches, staying put, or returning to the centre.</summary>
    TwoAxisMomentary = 11, TwoAxisAnalogue = 12, TwoAxisAnalogueToCentre = 13,
    /// <summary>An encoder that turns both ways without end.</summary>
    Encoder = 14,
}

/// <summary>Where a function's assignment is.</summary>
public enum AuxiliaryState
{
    Unassigned,
    /// <summary>To <see cref="AuxiliaryFunction.Input"/>, confirmed by its implement.</summary>
    Assigned,
    /// <summary>The change to <see cref="AuxiliaryFunction.Wanted"/> is on its way.</summary>
    Assigning,
    Removing,
    /// <summary>The last change (to <see cref="AuxiliaryFunction.Wanted"/>) was refused or not
    /// answered. The function has no input now.</summary>
    Failed,
}

/// <summary>One auxiliary function of an implement. Label: its text, if the pool gives it one (its
/// graphic is in the <c>aux</c> message). Critical: needs an input that is. Restricted: takes only the
/// input its implement prefers. Single: shares its input with no other function. Ready: it can be
/// assigned (its implement has sent its preferred assignments). Input: the one its implement
/// confirmed, never one only asked for.</summary>
public sealed record AuxiliaryFunction(AuxiliaryId Id, string? Label, AuxiliaryKind Kind, bool Critical, bool Restricted, bool Single,
    bool Ready, AuxiliaryState State, AuxiliaryId? Input, AuxiliaryId? Wanted);

/// <summary>One auxiliary input: a joystick's button or axis. Critical: can drive a critical
/// function. Single: drives one function at most. Ready: its unit is there and working.</summary>
public sealed record AuxiliaryInput(AuxiliaryId Id, string? Label, AuxiliaryKind Kind, bool Critical, bool Single, bool Ready);

/// <summary>Whether an assignment can be made, and if not, why.</summary>
public enum AuxiliaryResult
{
    /// <summary>It can; from an assign or unassign call, it is on its way.</summary>
    Ok = 0,
    /// <summary>This terminal's function instance is not 0: only that one makes assignments.</summary>
    NotPrimary = 1,
    /// <summary><see cref="VirtualTerminalOptions.AuxiliaryControl"/> is false.</summary>
    Off = 2,
    /// <summary>The function's implement has not sent its preferred assignments yet.</summary>
    NotReady = 3,
    NoFunction = 4,
    /// <summary>No such input, or its unit is not ready.</summary>
    NoInput = 5,
    KindMismatch = 6,
    /// <summary>The function is critical, the input is not made for that.</summary>
    Critical = 7,
    /// <summary>The function takes only the input its implement prefers.</summary>
    Restricted = 8,
    /// <summary>The input drives another function, and one of the three does not share.</summary>
    InUse = 9,
}

/// <summary>What became of a function's assignment.</summary>
public enum AuxiliaryOutcome
{
    /// <summary>The implement confirmed the input.</summary>
    Assigned,
    /// <summary>The implement confirmed the removal.</summary>
    Unassigned,
    /// <summary>The implement refused.</summary>
    Rejected,
    /// <summary>The implement or the input unit did not answer (3 tries, 2 s apart), or the unit refused the input.</summary>
    NotAvailable,
    /// <summary>The terminal took it away: the input unit went, or a preferred assignment that can't be made.</summary>
    Removed,
    /// <summary>The function's implement went, or deleted its pool.</summary>
    Lost,
}

/// <summary>An assignment's outcome. Input: the one confirmed, refused or taken away; null for a removal.</summary>
public sealed record AuxiliaryEvent(AuxiliaryOutcome Outcome, AuxiliaryId Function, AuxiliaryId? Input);

static class Messages
{
    public static ulong Name(JsonElement e) => ulong.Parse(e.GetString()!, System.Globalization.NumberStyles.HexNumber);

    public static (ulong? Active, List<WorkingSetInfo> List) WorkingSets(JsonElement root)
    {
        var active = root.GetProperty("active");
        var list = new List<WorkingSetInfo>();
        foreach (var w in root.GetProperty("list").EnumerateArray())
        {
            var state = w.GetProperty("state").GetString() switch
            {
                "transferring" => PoolState.Transferring,
                "parsing" => PoolState.Parsing,
                "ready" => PoolState.Ready,
                "failed" => PoolState.Failed,
                _ => PoolState.Waiting,
            };
            list.Add(new WorkingSetInfo(Name(w.GetProperty("name")), w.GetProperty("address").GetInt32(), state,
                w.GetProperty("progress").GetInt32(),
                w.TryGetProperty("objects", out var o) ? o.GetInt32() : null,
                w.TryGetProperty("selectable", out var s) ? s.GetBoolean() : null));
        }
        return (active.ValueKind == JsonValueKind.Null ? null : Name(active), list);
    }

    public static List<AlarmInfo> Alarms(JsonElement root)
    {
        var list = new List<AlarmInfo>();
        foreach (var a in root.GetProperty("list").EnumerateArray())
            list.Add(new AlarmInfo(Name(a.GetProperty("ws")), a.GetProperty("address").GetInt32(), (ushort)a.GetProperty("mask").GetInt32(),
                a.GetProperty("priority").GetInt32(), a.GetProperty("signal").GetInt32()));
        return list;
    }

    static AuxiliaryId? AuxId(JsonElement e) =>
        e.ValueKind == JsonValueKind.Null ? null : new AuxiliaryId(Name(e.GetProperty("ws")), (ushort)e.GetProperty("o").GetInt32());

    public static (List<AuxiliaryFunction> Functions, List<AuxiliaryInput> Inputs) Auxiliary(JsonElement root)
    {
        var functions = new List<AuxiliaryFunction>();
        var inputs = new List<AuxiliaryInput>();
        foreach (var f in root.GetProperty("functions").EnumerateArray())
            functions.Add(new AuxiliaryFunction(AuxId(f)!.Value, f.GetProperty("label").GetString(), (AuxiliaryKind)f.GetProperty("kind").GetInt32(),
                f.GetProperty("critical").GetBoolean(), f.GetProperty("restricted").GetBoolean(), f.GetProperty("single").GetBoolean(),
                f.GetProperty("ready").GetBoolean(),
                f.GetProperty("state").GetString() switch
                {
                    "assigned" => AuxiliaryState.Assigned,
                    "assigning" => AuxiliaryState.Assigning,
                    "removing" => AuxiliaryState.Removing,
                    "failed" => AuxiliaryState.Failed,
                    _ => AuxiliaryState.Unassigned,
                },
                AuxId(f.GetProperty("input")), AuxId(f.GetProperty("wanted"))));
        foreach (var i in root.GetProperty("inputs").EnumerateArray())
            inputs.Add(new AuxiliaryInput(AuxId(i)!.Value, i.GetProperty("label").GetString(), (AuxiliaryKind)i.GetProperty("kind").GetInt32(),
                i.GetProperty("critical").GetBoolean(), i.GetProperty("single").GetBoolean(), i.GetProperty("ready").GetBoolean()));
        return (functions, inputs);
    }

    public static AuxiliaryEvent AuxiliaryEvent(JsonElement root) => new(root.GetProperty("event").GetString() switch
    {
        "assigned" => AuxiliaryOutcome.Assigned,
        "unassigned" => AuxiliaryOutcome.Unassigned,
        "rejected" => AuxiliaryOutcome.Rejected,
        "removed" => AuxiliaryOutcome.Removed,
        "lost" => AuxiliaryOutcome.Lost,
        _ => AuxiliaryOutcome.NotAvailable,
    }, AuxId(root.GetProperty("function"))!.Value, AuxId(root.GetProperty("input")));

    public static AudioSignal Audio(JsonElement root) => new(Name(root.GetProperty("ws")), root.GetProperty("activations").GetInt32(),
        root.GetProperty("frequency").GetInt32(), root.GetProperty("on").GetInt32(), root.GetProperty("off").GetInt32());
}
