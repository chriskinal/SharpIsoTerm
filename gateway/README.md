# Gateways

A gateway sits on the CAN bus and carries every frame over TCP to a terminal (`AowLink` in the
package), in the AOW link protocol ([docs/TRANSPORT.md](../docs/TRANSPORT.md) section 5). It
knows nothing of ISOBUS. MIT, like the rest of this repo.

Both gateways here also serve the bus in **Proemion's Byte Command Protocol** on TCP port 30000,
as a Proemion CANlink does, for programs that speak that one: AOG-TaskController
(`--can_adapter=proemion --can_channel=ADDRESS`), anything on AgIsoStack++'s
`ProemionCANLinkInterface`, and `ProemionLink` in the package. See
[The Byte Command Protocol port](#the-byte-command-protocol-port) below.

| | What | Status |
|---|---|---|
| [`linux/`](linux) | `aow-linkd`: any number of SocketCAN interfaces, C++, one thread | Runs on the AOW HAT (AgOpenWeb-HAT packages it) and any Linux box with SocketCAN; benched on the CM4 with the tablets and the Mac |
| [`../bench/aowlink_gateway.py`](../bench/aowlink_gateway.py) | The reference gateway, Python | The bench's own; stays in `bench/` with the bench scripts that run it |
| [`esp32/`](esp32) | An ESP32 with a CAN transceiver and its own Wi-Fi access point, PlatformIO | Passes `aowlink_check.py` on the bench Wi-Fi, announced by DNS-SD; frames both ways with the HAT on the bench bus; not yet run with a terminal |

`bench/aowlink_check.py HOST [PORT]` checks any gateway against the protocol.

## aow-linkd (Linux)

```sh
cmake -S gateway/linux -B build-gateway && cmake --build build-gateway
ctest --test-dir build-gateway                     # the protocol's unit tests (any OS)
build-gateway/aow-linkd --can can0 --listen 0.0.0.0
```

Each nightly and tagged release has it built for Linux x64 and arm64 (on Debian 12: glibc 2.36
and later, as Raspberry Pi OS bookworm).

- `--can IF[,IF...]`: the interfaces, numbered as channels in that order (default `can0`). One
  missing at start is looked for every second; one that goes down shows as down in STATUS.
- `--listen ADDR` (default `127.0.0.1`: a terminal on the same machine only; `0.0.0.0` for
  tablets on the network), `--port N` (2323), `--name TEXT` (the name terminals show; default the
  host name and interfaces).
- `--proemion-port N` (30000; 0 turns it off): the Byte Command Protocol port, on the same
  address as `--listen`. If the port can't be had, the gateway says so and runs without it.
- `--config FILE`: `name=`, `network=1` and `proemion=0` lines, read before the other options, for
  a settings page to write (the HAT's ISOBUS page does).
- `--status HOST:PORT`: how it is, one JSON datagram a second and when a client comes or goes
  (the gateway, its name, where it listens, the terminal and its counts, `proemionPort` and
  `proemionClients`, each channel's state). The HAT's ISOBUS page shows it.
- Under systemd it is `Type=notify` with a watchdog: [`linux/aow-linkd.service`](linux/aow-linkd.service)
  is an example unit. [`linux/aow-linkd.avahi.service`](linux/aow-linkd.avahi.service) announces it
  by DNS-SD (`_aowlink._tcp`) for `AowLinkBrowser`.
- One terminal at a time; a second is refused with CLOSE busy and the first one's name. Up to four
  monitors (listen-only clients) see every frame both ways.

Tests: `linux/tests/test_aow_link.cpp` and `linux/tests/test_proemion_link.cpp` (the protocols,
no sockets), and `linux/tests/link_probe.py` on vcan (frames both ways with kernel times, the
drain on connect, STATUS following the interface, a late interface, the status reports, a Byte
Command Protocol client beside the terminal; with `bench/aowlink_check.py` as a second argument,
the conformance check too). CI runs them all.

`aow_link.cpp` (`aow_link.h`) is the protocol's gateway end with no sockets and no Linux in it:
bytes, frames and the time in, what each client is owed out. `proemion_link.cpp` is the same for
the Byte Command Protocol. Another platform's gateway can use them as they are.

## The Byte Command Protocol port

Port 30000 on both gateways, in the protocol of Proemion's CAN gateways (their "Byte Command
Manual"), as much of it as carries CAN frames. It is not a Proemion device and does not say it is.

- **Several clients at once** (aow-linkd four, the ESP32 two): a task controller and a terminal.
  Each hears the bus and what the others send, as on the bus, and so do the AOW link's terminal
  and monitors; a client does not hear its own frames. A new client when all places are taken
  gets the place of the one heard from longest ago: the protocol has no heartbeat, so a client
  whose Wi-Fi went can't be told from a quiet one.
- **Served:** CAN data frames both ways, 11- and 29-bit (`0x00`, `0x02`); the device ID (`0x40`:
  the gateway's name); the bitrate asked and set (`0x56`, `0x57`); the error status (`0x42`),
  also sent by itself when it changes; a controller reset (`0x58`), which clears that client's
  error status. A second interface is reached in the protocol's extended format (`0xD0`, the
  channel). Anything else (remote frames, timestamps, filters, transmit feedback) is answered
  `0x48`, "cannot execute".
- **The bitrate is the interface's**, set where the interface is set up. Asked, the gateway says
  what it is; told to set another, it answers with the one it has, so the client sees it was
  not taken. (A virtual interface has none and agrees to any.)
- **Error status:** bit 0, frames lost before the gateway read them; bit 1, a frame of this
  client the bus did not take within 100 ms, dropped; bit 2, error warning or error passive;
  bit 3, bus-off or the interface down. The controller's last error code is always 0.
- **What the AOW link has and this has not:** a rule for a dead link. A frame a client sent
  just before its Wi-Fi stalled reaches the bus when the stall ends, however late; the clients we
  know drop the connection after 1.5 to 2.5 s of silence, which bounds it. No DNS-SD: the
  operator types the gateway's address.

Came from AgOpenWeb-HAT (2026-10-26), where it was written for the HAT; relicensed MIT by its
author for this repo. What is the HAT's own (its unit, its settings page, the status on its
ISOBUS page) stays there.
