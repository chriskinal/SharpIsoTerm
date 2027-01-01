// SPDX-License-Identifier: MIT
// Copyright (c) 2026 The SharpIsoTerm contributors
//
// One ISOBUS virtual terminal of a VirtualTerminalStack (docs/API.md): what one display in the cab
// shows, and the operator's input on it.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using static SharpIsoTerm.Interop.IsoShim;

namespace SharpIsoTerm;

/// <summary>
/// One terminal: its screens and editors as JSON through <see cref="Message"/> (for the page to
/// paint, unchanged), the rest as typed events, and the operator's input as calls. Made by
/// <see cref="VirtualTerminalStack"/>; its implements are the ones that chose it.
/// </summary>
/// <remarks>
/// Every event comes on the stack's thread, in order (see <see cref="VirtualTerminalStack"/>).
/// The calls can come from any thread (from a handler too); each returns when the stack has done it.
/// </remarks>
public sealed unsafe class VirtualTerminal
{
    internal VirtualTerminal(VirtualTerminalStack stack, int index)
    {
        Stack = stack;
        Index = index;
    }

    public VirtualTerminalStack Stack { get; }
    /// <summary>Its position in <see cref="VirtualTerminalStack.Terminals"/>, from 0; its function
    /// instance is <see cref="VirtualTerminalOptions.FunctionInstance"/> plus this.</summary>
    public int Index { get; }

    // ---- events (on the stack's thread) ----

    /// <summary>Every message, as JSON: <c>screen</c> and <c>edit</c> for the page, and
    /// <c>workingSets</c>, <c>alarms</c>, <c>audio</c>, <c>volume</c>, <c>identify</c>, <c>aux</c>, <c>auxEvent</c> (also below
    /// as types).</summary>
    public event Action<string>? Message;
    /// <summary>A picture the screens refer to, sent before the first screen that uses it. Ids are
    /// unique across the stack's terminals.</summary>
    public event Action<VtImage>? Image;
    /// <summary>The implements connected and the one shown (null: none).</summary>
    public event Action<ulong?, IReadOnlyList<WorkingSetInfo>>? WorkingSetsChanged;
    /// <summary>Every implement showing an alarm mask, shown or not.</summary>
    public event Action<IReadOnlyList<AlarmInfo>>? AlarmsChanged;
    public event Action<AudioSignal>? Audio;
    /// <summary>Set Audio Volume from an implement: its NAME and the percentage.</summary>
    public event Action<ulong, int>? Volume;
    /// <summary>An implement asked every terminal to show its number (Identify VT): show this
    /// one's for about 3 s, so the operator can pick a terminal in the implement's settings.</summary>
    public event Action? Identify;
    /// <summary>The auxiliary functions and inputs of every implement, and what each function is
    /// assigned to, whenever any of it changes (with <see cref="VirtualTerminalOptions.AuxiliaryControl"/>).</summary>
    public event Action<IReadOnlyList<AuxiliaryFunction>, IReadOnlyList<AuxiliaryInput>>? AuxiliaryChanged;
    /// <summary>An assignment was confirmed, refused, not answered or taken away. After the
    /// <see cref="AuxiliaryChanged"/> that shows it.</summary>
    public event Action<AuxiliaryEvent>? AuxiliaryAssignment;
    /// <summary>The terminal has its address on the bus.</summary>
    public event Action<int>? AddressClaimed;
    /// <summary>An implement's pool is up: its address, the number of objects.</summary>
    public event Action<int, int>? PoolLoaded;
    /// <summary>An implement's pool was refused: its address, the object at fault.</summary>
    public event Action<int, int>? PoolRejected;
    /// <summary>An implement went away (no maintenance messages): its address, the reason code.</summary>
    public event Action<int, int>? ImplementLost;

    /// <summary>The terminal's address, or -1 before it has claimed one.</summary>
    public int Address { get; internal set; } = -1;
    public bool IsRunning => Stack.IsRunning;

    internal bool HasImageListener => Image != null;
    internal bool HasWorkingSetsListener => WorkingSetsChanged != null;
    internal bool HasAlarmsListener => AlarmsChanged != null;
    internal bool HasAudioListener => Audio != null;
    internal bool HasVolumeListener => Volume != null;
    internal bool HasAuxiliaryListener => AuxiliaryChanged != null;
    internal bool HasAuxiliaryAssignmentListener => AuxiliaryAssignment != null;
    internal void RaiseMessage(string json) => Message?.Invoke(json);
    internal void RaiseImage(VtImage image) => Image?.Invoke(image);
    internal void RaiseWorkingSetsChanged(ulong? active, IReadOnlyList<WorkingSetInfo> list) => WorkingSetsChanged?.Invoke(active, list);
    internal void RaiseAlarmsChanged(IReadOnlyList<AlarmInfo> list) => AlarmsChanged?.Invoke(list);
    internal void RaiseAudio(AudioSignal signal) => Audio?.Invoke(signal);
    internal void RaiseVolume(ulong name, int percent) => Volume?.Invoke(name, percent);
    internal void RaiseAuxiliaryChanged(IReadOnlyList<AuxiliaryFunction> functions, IReadOnlyList<AuxiliaryInput> inputs) => AuxiliaryChanged?.Invoke(functions, inputs);
    internal void RaiseAuxiliaryAssignment(AuxiliaryEvent e) => AuxiliaryAssignment?.Invoke(e);
    internal void RaiseIdentify() => Identify?.Invoke();
    internal void RaiseAddressClaimed(int address) => AddressClaimed?.Invoke(address);
    internal void RaisePoolLoaded(int address, int objects) => PoolLoaded?.Invoke(address, objects);
    internal void RaisePoolRejected(int address, int objectId) => PoolRejected?.Invoke(address, objectId);
    internal void RaiseImplementLost(int address, int reason) => ImplementLost?.Invoke(address, reason);

    // ---- the operator ----

    /// <summary>A soft key (Key object) of the shown implement. True: sent.</summary>
    public Task<bool> SoftKeyAsync(ushort objectId, KeyState state) => InvokeAsync(() => Stack.Key(Index, KeyKind.SoftKey, objectId, state));

    /// <summary>A button on the shown mask. True: sent.</summary>
    public Task<bool> ButtonAsync(ushort objectId, KeyState state) => InvokeAsync(() => Stack.Key(Index, KeyKind.Button, objectId, state));

    /// <summary>The terminal's own ACK key, for the alarm mask on the screen. Show one whenever a
    /// screen's kind is "alarm": many alarm masks have no soft key of their own to close them with.
    /// Press and release it as a soft key; the release goes to the alarm that was pressed, also when
    /// the implement has left it by then. True: sent; false for a press with no alarm mask
    /// shown.</summary>
    public Task<bool> AcknowledgeAlarmAsync(KeyState state) => InvokeAsync(() => Stack.Key(Index, KeyKind.AlarmAck, 0xFFFF, state));

    /// <summary>Shows this implement (one connected to this terminal), by its NAME. True: it is
    /// now the one shown.</summary>
    public Task<bool> ActivateAsync(ulong name) => InvokeAsync(() => isoshim_activate(Index, name) == 1);

    /// <summary>Selects an input field or a button on the screen (open: an editor is up for it;
    /// an edit message follows). True: done.</summary>
    public Task<bool> SelectAsync(ushort objectId, bool open) => InvokeAsync(() => isoshim_select(Index, objectId, open ? 1 : 0) == 1);

    /// <summary>Selects nothing.</summary>
    public Task<bool> DeselectAsync() => InvokeAsync(() => isoshim_select(Index, 0xFFFF, 0) == 1);

    /// <summary>A value for an input number (raw: before offset and scale), boolean (0 or 1) or
    /// list (the index).</summary>
    public Task<InputResult> SetNumberAsync(ushort objectId, uint value) => InvokeAsync(() => (InputResult)isoshim_set_number(Index, objectId, value));

    /// <summary>Text for an input string.</summary>
    public Task<InputResult> SetStringAsync(ushort objectId, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        return InvokeAsync(() =>
        {
            fixed (byte* p = utf8) return (InputResult)isoshim_set_string(Index, objectId, p, utf8.Length);
        });
    }

    /// <summary>Abandons the open field. True: one was open.</summary>
    public Task<bool> EscapeAsync() => InvokeAsync(() => isoshim_escape(Index) == 1);

    /// <summary>Whether this auxiliary function could be assigned to this input now.</summary>
    public Task<AuxiliaryResult> CheckAuxiliaryAsync(AuxiliaryId function, AuxiliaryId input) =>
        InvokeAsync(() => (AuxiliaryResult)isoshim_aux_check(Index, function.Name, function.ObjectId, input.Name, input.ObjectId));

    /// <summary>Assigns an auxiliary function to an input, in place of the one it has. Ok: asked;
    /// <see cref="AuxiliaryAssignment"/> has the outcome. A refused change leaves the function with
    /// no input, as the one it had is removed first.</summary>
    public Task<AuxiliaryResult> AssignAuxiliaryAsync(AuxiliaryId function, AuxiliaryId input) =>
        InvokeAsync(() => (AuxiliaryResult)isoshim_aux_assign(Index, function.Name, function.ObjectId, input.Name, input.ObjectId));

    /// <summary>Removes an auxiliary function's assignment. Ok: asked, as for assigning.</summary>
    public Task<AuxiliaryResult> UnassignAuxiliaryAsync(AuxiliaryId function) =>
        InvokeAsync(() => (AuxiliaryResult)isoshim_aux_unassign(Index, function.Name, function.ObjectId));

    /// <summary>Runs code on the stack's thread (<see cref="VirtualTerminalStack.InvokeAsync"/>).</summary>
    public Task<T> InvokeAsync<T>(Func<T> call) => Stack.InvokeAsync(call);
}
