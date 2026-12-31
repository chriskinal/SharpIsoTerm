# Plan

## Goal

AgIsoStack++ usable from .NET on every platform .NET runs on, starting with what AgOpenWeb needs
(a virtual terminal inside the app, its frames carried over the network from a CAN gateway), and
offered to the Open-Agriculture project once it is a library rather than a spike.

## Decisions so far

- **Wrap the C++ stack; do not port it.** AgOpenWeb wants a terminal in C#, and no C# ISOBUS stack
  exists. A port (MIT allows it) or a rewrite would stop receiving upstream's fixes: the VT
  server changed about 20 times in the month before 2026-10-22. A wrapper keeps them, at the cost
  of a native build per platform and native crashes (below).
- **A C interface and P/Invoke**, not C++/CLI (a mixed-mode .NET DLL needs Microsoft's compiler and
  runs only on Windows; AgOpenWeb ships for Linux, macOS, Android and iOS too) and not a
  generated binding. Callbacks are C function pointers to static C# methods marked
  `[UnmanagedCallersOnly]` (required under iOS AOT; it works there).
- **The caller is the bus.** Frames in through `isoshim_receive`, out through a callback. The
  wrapper never opens hardware; the host owns SocketCAN, a USB adapter or a network gateway
  (docs/TRANSPORT.md).
- **One thread.** The shim supplies the stack's hardware hooks and runs everything on the
  stepping thread. No stack threads, no hardware layer queues. Adopted 2026-10-24 after the
  stop crash (docs/RESULTS.md); v1 used the stack's hardware layer and its thread.
- **The screen leaves as a draw list built natively** (2026-10-24): AgOpenWeb's only UI is its
  web page, so C# never draws; the C++ side flattens the pool into primitives, C# relays them and
  the page paints them (docs/API.md). The object tree does not cross the boundary.
- **255 frames per clear-to-send and per DPO** on our side; the stack's default of 16 halves an
  in-process upload and pays a link round trip per 16 frames.
- **Upstream HEAD.** The pin in `native/CMakeLists.txt` follows upstream; upstream fixes not yet
  merged ride as patches until they are (none needed by the shim today).
- **Several terminals in one stack** (2026-10-25): a cab can have two or more VTs, each an
  implement's chosen display (a sprayer on one, its boom levelling on another, both worked at
  once). The standard way is several terminals on the bus, each with its own NAME (function
  instance) and address, and each implement choosing one; so the stack runs one to four, each
  with its own screen, events and calls (`VirtualTerminalStack.Terminals`). Not several screens of
  one terminal: one terminal has one active implement, and implements may ignore input while not
  active. One stack per process still (the network manager is one); the terminals share the
  stepping thread, the bus, and the pool store.
- **Auxiliary control is off unless the host asks for it** (2026-12-27,
  [issue #11](https://github.com/chriskinal/SharpIsoTerm/issues/11)): upstream's server makes the
  assignments (#1047), also those an implement prefers, so a host that can't show or undo one must
  not have any made. Three things differ from upstream's own list: a function shows the input its
  implement confirmed, not the one asked for; an implement that goes during a change is reported
  (`lost`; upstream forgets it silently); and everything is named by NAME and object id. A failed move
  leaves the function with no input (the old one is removed first, as the standard says); the host
  may assign the old one again, the terminal doesn't by itself.
- **MIT**, so it can go upstream unchanged. The user intends to offer it to Open-Agriculture.

## Known costs

- **A native crash takes the application down.** A bug in the stack's pool parsing would end
  AgOpenWeb itself, not a separate service. Open: accept it, or guard it (check a pool before it
  goes live, or parse in a child process on platforms that allow one).
- **The terminal is on the bus only while the application is.** If the app restarts or the
  tablet sleeps, the implement loses its terminal (and resets its connection after 3 s).
- **A build per platform**: linux-arm64 and x64, win-x64, osx-arm64, Android (NDK), iOS (static,
  linked into the app). The stack built unchanged for all of them on the first try. Windows is
  built with llvm-mingw, not MSVC: a cross-compiler in Docker, and the DLL only exports C
  functions, so the C++ runtime it uses does not matter to the caller. Windows on ARM runs the
  x64 DLL under emulation (as AgOpenWeb's x64 build); a win-arm64 build is one more compiler
  name if it is ever wanted.
- **The host must step often**: a multi-frame transfer moves one step per clear-to-send, so the
  host gives the stack its own thread stepping every few milliseconds.

## Next

1. **The real API** (docs/API.md, in progress on the `api` branch). The spike's surface was a test harness: a fixed terminal NAME, the implement
   under test picked by function code, one soft key. A host needs the VT server's side in full:
   its configuration (memory, soft keys, data mask size, fonts, version), the managed working
   sets and their object trees (to draw them), the events (mask and soft key mask changes,
   repaint, focus, audio, shutdowns), the operator's input (soft keys, buttons, numeric and
   string input), and storing pools (versions) through callbacks. Decided: a draw list built on
   the native side (above). Also names: `isoshim_` becomes the library's prefix, and the C# side a NuGet-shaped package
   with the native libraries per runtime. Done: config, storage, working sets, the draw list,
   soft keys and buttons, input fields (select, numbers, strings, booleans, lists, escape),
   alarms and audio, and the C# package (`SharpIsoTerm`: macOS, iOS, three
   Android ABIs, Linux x64 and arm64, Windows x64; the self-test passes on Linux and Windows,
   and a fresh app using only the package runs on each). The self-test passes on the tablets and
   the bench passes through the class on the Mac and both tablets (RESULTS.md). Next:
   AgOpenWeb's side (its VT card), and the store-version gap in upstream's client below. The terminal is AgOpenWeb's VT card, in its backend
   (it replaces the `aow-vtd` daemon once planned): any implement, ISOBUS or DIY, talks to
   AgOpenWeb directly (decided 2026-10-24).
2. **The client side**, for implements in .NET (the stack's VT client and task controller
   client), on the same one-thread model.
3. **CI** (`.github/workflows/build.yml`, 2026-10-26): every native library on GitHub runners
   (macOS and iOS on macOS; Android, Windows in llvm-mingw and Linux in Debian 12 on Ubuntu, arm64
   on an arm64 runner), the self-test against them on macOS, Linux x64 and arm64 and Windows x64
   (the stop-while-parsing run is the regression for the shutdown crash), and the package with
   all of them, checked for every runtime. The package and the libraries are the run's
   artifacts; a tag `vX.Y.Z` packs X.Y.Z, anything else `-ci.RUN`. Found on the first runs:
   Windows sleeps in 15.6 ms ticks unless a process asks for 1 ms (the self-test now does), so
   `VirtualTerminalStack`'s 5 ms step is about 15.6 ms on Windows: the host's choice, or the
   stack's to ask for 1 ms? Open. And the AowLink run's "the terminal still has the implement"
   failed now and then on the runners: the test's two link cuts, at the wrong moment of the
   implement's once-a-second working set maintenance, swallowed three in a row and the terminal
   dropped it after 3 s, as ISO 11783-6 says; each cut now starts just after one has crossed
   (none failed in 20 runs with every core busy, from 19 of 20). Its fake gateway's thread also
   died on a connection the client had already given up on. Releases: a nightly pre-release
   (05:00 UTC, when main has moved) and vX.Y.Z from a tag, on the Releases page. Next:
   publishing to NuGet from a tag.
4. **Upstream.** The managed working set's unjoined parse thread is reported, with the fix
   (its destructor joins) and the never-called `transferred_object_pool_parse_start`:
   [#802](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/issues/802), 2026-10-24.
   Fixed upstream by #805 (e932041, 2026-10-25), in our pin since 2026-10-25: `Terminal::~Terminal`
   no longer joins; built against 77b8dc9 without it, the stop-while-parsing run aborts (a
   joinable thread destroyed), against e932041 it passes on the Mac and both tablets. The
   never-called parse start hook is still open: `step()` still looks for a parse running.
   In the pin since 2026-10-26 (7b77127): #801's `object_pool_deleted`, which the shim uses to drop
   a deleted pool's pictures and close its open field without a VT ESC (the input self-test fails
   without it), and #809, a Store Version calls `delete_version` before `save_version` (the shim
   already told the host to start afresh). Then offer the wrapper.
5. **Transport** (docs/TRANSPORT.md): our own gateway protocol, not GVRET (decided 2026-10-24).
   Version 1 approved and built the same day: `AowLink` in the package, the reference gateway
   and a conformance checker in `bench/`, the bench on it (RESULTS.md: clean runs on all three
   devices, cuts mid-upload recovered). The HAT's gateway, `aow-linkd`, built in AgOpenWeb-HAT
   2026-10-25 (0.2.24) and benched; its status on the HAT's ISOBUS page in 0.2.25. Moved here
   2026-10-26 as the Linux gateway (`gateway/linux`, MIT by its author), its report to the HAT
   now JSON (`--status`); the HAT builds it from here. No pairing key
   (decided 2026-10-25: the machine network is trusted, TRANSPORT.md Security). Finding gateways
   by DNS-SD: `AowLinkBrowser` (2026-10-25); on iOS it uses `NSNetServiceBrowser`, deprecated
   since iOS 15 but working, because Network.framework's `NWBrowser` gives no address without
   connecting to the gateway: to revisit (the DNS-SD C API is the other way). Next: an ESP32
   gateway. An adapter on the host itself: slcan first (`SlcanLink`, 2026-10-25:
   desktop serial ports and Android USB serial; chosen over gs_usb, PEAK and SocketCAN for the first
   round); iOS can't reach USB adapters. A second gateway protocol in the client: Proemion's
   Byte Command Protocol (`ProemionLink`, 2026-12-30), because AOG-TaskController and others
   are settling on it (TRANSPORT.md section 4), and both gateways serve it on port 30000
   beside the AOW link (2026-12-30). To do: a real CANlink, AOG-TaskController against our
   gateways, the CM4 and the ESP32 on the bench, and the HAT's settings page (`proemion=`).
6. **The terminal in AgOpenWeb** is the app's work and plan, in that repo (not written yet). What
   it needs from here is item 1. Rules agreed for it so far: a press is always followed by a
   release (also across a link cut); one operator at a time; an unsupported object is drawn as a
   labelled box, never dropped; a bad pool is refused; alarms reach the operator with the
   terminal closed; stored pools keyed by the implement's full 64-bit NAME and version label;
   480 x 480 to start (espVT: an implement fills more only if it scales its own pool).

## The drawing boundary: a starting design

Exposing the stack's object classes (about 8,600 lines) field by field through C would be
miserable. The design written for the first terminal plan (AgOpenWeb-HAT `docs/PLAN_VT.md`,
2026-10-13, in that repo's history) flattens on the native side instead, which keeps the C
interface small: frames in and out, a draw list and patches, input back, storage callbacks,
status.

- **Draw list** for the active screen: rectangles, lines, ellipses, polygons, text, images and
  tappable regions, each with the id of the object it came from. Positions already resolved
  (containers, pointers, hidden objects, enabled state), so the host paints in order and nothing
  else. The server's repaint event is per implement, not per object, so changes are found by
  comparing draw lists.
- **Out:** `screen` (on connect, a screen change, another implement active), `patch` (items
  changed, by id), `softkeys`, `image` (pixels once, then referred to by id), `alarm` (raised or
  cleared, priority, sound), `implements` (the list changed).
- **Back:** `press` and `release` by id, `softkey`, `value` (number or text for an input),
  `select` (focus an input), `activate` (which implement is shown), `alarmAck`.
- Unsupported objects become labelled boxes. Fonts: the standard's are fixed-size bitmap cells;
  espVT draws every size with one scaled monospace font. Reference renderers: AgIsoVirtualTerminal
  (GPL-3, desktop, same server class: its rules can be read, not copied into MIT code) and espVT
  (MIT, about 15 object types in about 3,000 lines).

Chosen on 2026-10-24 (docs/API.md has the format as built); the alternative, C structs per object
with the drawing elsewhere, was set aside.

## Upstream gaps in the VT server

Found by espVT (<https://github.com/MatNav1/espVT>, a terminal on an ESP32-S3 with its own copy
of the stack, read 2026-10-22) and still open upstream on 2026-10-19. Each wants its own
upstream pull request with a test; the wrapper's terminal will meet them.

| # | Gap | Phase it bites |
|---|---|---|
| 1 | After the terminal restarts, an implement carries on with maintenance messages without the init bit, and the server never takes it on (espVT: accept it, load its stored pool if there is one version) | stored pools |
| 2 | Status messages start at once after a restart, so an implement never sees the terminal go away (espVT: no status for the first 5 s) | stored pools |
| 3 | Changing the active mask does not run the pool's On Show and On Hide macros (fixed upstream: Change Active Mask and Change Soft Key Mask run On Hide, On Show and the On Change macros, [#932](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/932), merged 2026-11-14, in the pin since) | drawing |
| 4 | `get_object_by_id` uses `operator[]`, so looking up a missing id adds an empty entry (fixed upstream: [#837](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/837), merged 2026-11-01, in the pin since; the wrapper's own lookup is gone) | drawing |
| 5 | Control Audio Signal and Set Audio Volume are acknowledged and dropped, with nothing to override (fixed upstream: the server calls `control_audio_signal` and `set_audio_volume`, the volume limited to 100 %, [#838](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/838), merged 2026-11-03, in the pin since; the wrapper overrides them and its own listener for them is gone) | alarms |
| 6 | Every Change Numeric Value repaints, changed or not (upstream #796; fixed: [#1041](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/1041), in the pin since 2026-12-27) | drawing |
| 7 | A long ETP stream during an upload is drained in one pass, starving other work (espVT: at most 32 per pass) | not seen on the bench |
| 8 | The implement's ESC command (0x92) is not handled: an open field is not closed and no answer is sent (found here, 2026-10-24; fixed upstream: the server answers it and asks the terminal to close the field through `abort_input`, [#821](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/821), with a VT ESC sender in [#820](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/820), both merged 2026-10-29, in the pin since; the wrapper's own listener for it is gone) | input |
| 9 | Sending a second multi-frame message to an implement while the last one is closing fails (one session per pair); the server's own sends do not retry. The wrapper queues the operator's messages (`Terminal::post`) (found here, 2026-10-24) | input |
| 11 | The server takes every implement message addressed to any of the process's own control functions (the network manager's any-function callbacks), not only its own: with two terminals in one process each answers and takes on the other's implements, and neither screen comes up. The wrapper swaps upstream's listener for one that passes only messages to its own terminal or to everyone (`Terminal::listen`; the two-terminal self-test fails without it) (found here, 2026-10-25) | several terminals |
| 12 | Identify VT is handled only from a connected implement (in the connection-dependent messages), and `identify_vt` only logs; an implement asks while the operator is choosing a terminal, before it connects, and gets a NACK. The wrapper answers it for every implement from its own listener and passes `identify` to the host (found here, 2026-10-25; fixed upstream: the server takes it from any implement, answers it and calls `identify_vt`, [#1023](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/1023), in the pin since 2026-12-27; the wrapper overrides that and its own listener is gone) | several terminals |
| 10 | The pool parser checks an alarm mask's acoustic signal but never stores it (`set_signal_priority` is not called), so every alarm mask reports signal 0, the highest (found here, 2026-10-24; fixed upstream with the enum, which numbered lowest 3 and none 4: [#803](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/803), merged 2026-10-24, in the pin since) | alarms |
| 14 | No learn mode for auxiliary control (operate an input to choose it), nor an answer to the Auxiliary Capabilities request (fixed upstream: [#1048](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/1048), in the pin since 2026-12-31, and the request is answered since). Still to do here: a call to turn learn mode on and a message with the input operated | auxiliary control |
| 15 | The VT server has a Language Command interface but never starts it, so every request for PGN 65039 is NACKed and nothing is sent at the address claim; an Amazone sprayer never sent its full pool ([issue #12](https://github.com/chriskinal/SharpIsoTerm/issues/12), 2026-12-29). Left to the application by design: the shim sets it from the config (language, country, units, formats) and starts it, since 2026-12-31 | every implement that waits for the language |
| 13 | The pool parser refuses a whole pool for one object of a type it doesn't read ([issue #10](https://github.com/chriskinal/SharpIsoTerm/issues/10), 2026-12-24). Graphics contexts (36) are read since [#1008](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/1008), in the pin since 2026-12-27; animations (44; [#1109](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/1109)) and external objects (41 to 43; [#1110](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/1110)) since 2026-12-31, drawn as labelled boxes, and a later object may replace one of another type with the same id ([#1113](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/1113)). Still refused: colour palettes (45; [#1105](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/1105) open) and manufacturers' types (240 up; their length isn't known, so they can't simply be skipped). `get_supported_objects` lists only what is read: add each type there when the pin brings it | any pool |

**In the VT client** (the implements' side, which aow-hatd and the example implement use):
when the terminal answers Store Version with an error, the client logs it but stays waiting for
the answer, times out after 3 s and resets the connection, then uploads again: a terminal that
cannot store pools never keeps an upstream implement (found on the bench, 2026-10-24; storing is
optional, so an error should leave it connected). The C# class keeps pools in memory when the host
gives no store; the raw interface with no save callback still answers "not stored". Fixed on the
user's fork, branch `vt-client-store-version-error` (chriskinal/AgIsoStack-plus-plus, 853083b:
the client goes on to Connected after any Store Version error; a test fails without it),
offered upstream as [#804](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/804), merged 2026-10-25 (93a8623). Implements already built keep the old behaviour, so the in-memory default stays.

**In the transport layer, threaded use** (found here 2026-10-25, chasing a double request-to-send
on the bench; still in upstream HEAD 7b77127): `TransportProtocolManager::protocol_transmit_message`
adds the new session under `activeSessionsMutex`, releases it, then runs `update_state_machine` on
it in the caller's thread; the stack's own thread can meanwhile run `update()` over the same
session. Both see `SendRequestToSend` and both send the RTS, back to back. The receiver overwrites
its session and answers twice, the sender aborts on the second CTS (reason 4), the transfer fails.
`ExtendedTransportProtocolManager` does the same and adds the session to `activeSessions` with no
lock at all while `update()` walks it. A stress program (`bench/tp_race.cpp`: two control functions on vcan, the
application thread sending 100-byte TP messages while the hardware thread updates) doubled 19
RTSs in 4,000, each a failed transfer; with the direct call removed (the RTS left to `update()`),
none in 4,000, at about 3.5 ms a message. It bites any implement that sends from its own thread:
`aow-hatd` (its ISOBUS thread) and upstream's examples (the VT client's worker), seen as a
repeated upload of their pools. The wrapper runs the stack on one thread and never starts it.
Reported 2026-10-25 as [#807](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/issues/807),
fixed in [#808](https://github.com/Open-Agriculture/AgIsoStack-plus-plus/pull/808) (fork branch
`transport-transmit-race`): the first frame is checked again and sent under the sessions lock, so
the immediate send stays and one thread sends it; ETP gets TP's lock on its session list. Two
threaded unit tests fail without it (at least one in each of 5 runs) and pass with it; `tp_race`
on vcan: none in 4,000, at the same speed. Merged 2026-10-30 (ee6eba1), in the pin since, so the
bench's example implements (built at the pin) have it once rebuilt. AgOpenWeb-HAT carries it as a
patch from 0.2.27.

Two more espVT found are not ours: the single-producer transmit queue (PR #793; the wrapper does
not use that queue) and the unlocked working-set list (the wrapper runs the server on one
thread). Also reported by us: #802 (above).
