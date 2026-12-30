// SPDX-License-Identifier: MIT
// Copyright (c) 2026 The SharpIsoTerm contributors
//
// The gateway end of Proemion's Byte Command Protocol (docs.proemion.com, "Byte Command Manual"),
// as much of it as carries CAN frames: what AgIsoStack++'s ProemionCANLinkInterface,
// AOG-TaskController and SharpIsoTerm's ProemionLink speak to a CANlink device over TCP. It
// serves the same channels as the AOW link gateway (aow_link.h), beside it, to several clients
// at once: a task controller and a terminal, each hearing the bus and each other.
// docs/TRANSPORT.md section 4. MIT.
//
// Transport-free, like aow_link: the program owns the sockets, hands in bytes, frames and the
// time, writes out what each client is owed, and closes the clients this says to close.
#pragma once

#include <cstddef>
#include <cstdint>
#include <functional>
#include <map>
#include <string>
#include <utility>
#include <vector>

#include "aow_link.h"

namespace aow::proemion {

constexpr uint16_t kDefaultPort = 30000;
constexpr size_t kMaxClients = 4;
constexpr uint32_t kTxLimitMs = aow::link::kTxLimitMs;  // a client's frame the bus has not taken in this long is dropped

// The commands served. Anything else is answered with Refused.
enum Command : uint8_t {
    Frame11 = 0x00,          // a CAN data frame, 11-bit id: id (2 bytes, MSB first), data
    Frame29 = 0x02,          // the same, 29-bit id (4 bytes)
    DeviceId = 0x40,         // answered with the gateway's name
    ErrorStatus = 0x42,      // answered, and sent whenever it changes: flags, last error code (always 0)
    Refused = 0x48,          // "device cannot execute command"
    GetBitrate = 0x56,       // answered with the channel's bitrate key
    SetBitrate = 0x57,       // answered the same: the bitrate is the interface's, not changed from here
                             // (an interface with no bitrate, virtual CAN, answers with what was asked)
    ResetController = 0x58,  // clears this client's error status, which is then sent
    Extended = 0xD0,         // 0xD0 to 0xDF: a channel byte, then a command as above
    ExtendedLast = 0xDF,
};

// The error status flags.
enum Error : uint8_t {
    ReceiveOverflow = 0x01,       // frames from the bus were lost before the gateway read them
    TransmitTimeout = 0x02,       // a frame of this client was not taken by the bus in time, and dropped
    ErrorCounterOverflow = 0x04,  // error warning or error passive
    BusOff = 0x08,                // bus-off, or the interface is down
};

// The protocol's key for a bitrate; 0xFF for one it has no key for.
uint8_t bitrateKey(uint32_t bitrate);
// Appends one PDU: SOF, length, command, data, checksum, EOF. With a channel (0 to 127), in the
// extended format: 0xD0, the channel, the command.
void putPdu(std::string& out, uint8_t command, const std::string& data = "", int channel = -1);
// A CAN frame as a PDU: channel 0 plain, any other in the extended format.
void putFramePdu(std::string& out, const aow::link::Frame& f);

class Server {
public:
    using ClientId = int;
    using Log = std::function<void(const std::string&)>;
    using Tap = std::function<void(const aow::link::Frame&)>;

    Server(std::string name, std::vector<aow::link::Channel> channels, aow::link::Bus& bus, Log log = nullptr,
           size_t maxClients = kMaxClients);

    // Called with each frame a client sends, as it is queued for the bus: for the gateway's
    // other clients (the AOW link's), which hear it as they would on the bus.
    void onFrame(Tap tap) { tap_ = std::move(tap); }

    // A TCP client connected / sent bytes / went away. When the server is full, the client
    // heard from longest ago makes room: the protocol has no way to tell a dead one.
    void accepted(ClientId id, const std::string& peer, uint64_t nowMs);
    void received(ClientId id, const uint8_t* data, size_t len, uint64_t nowMs);
    void lost(ClientId id, const std::string& why);
    // A frame read from the bus, or sent by another client of the gateway: to every client.
    void fromBus(const aow::link::Frame& f);
    void setChannel(uint8_t index, const aow::link::Channel& c);
    // Frames waiting for the bus, and each client's error status when it changes. Call at least
    // every 10 ms, and after anything above.
    void tick(uint64_t nowMs);
    void shutdown();

    std::string* output(ClientId id);
    // Clients to close now, as aow::link::Gateway::takeClosing (the last words are always empty).
    std::vector<std::pair<ClientId, std::string>> takeClosing();

    size_t clients() const { return clients_.size(); }
    bool txPending() const;
    uint32_t connections() const { return connections_; }  // clients taken since the start

private:
    struct Client {
        std::string peer;
        uint64_t heard = 0;
        std::string in, out;
        std::vector<uint32_t> overflowBase;
        std::vector<uint8_t> timedOut, reported;  // per channel
        uint64_t toClient = 0, toBus = 0, txDropped = 0;
    };
    struct Pending { aow::link::Frame frame; uint64_t deadline; ClientId from; };

    void drop(ClientId id, const std::string& why);
    void handle(ClientId id, Client& c, uint8_t command, std::string data, uint64_t nowMs);
    uint8_t status(const Client& c, size_t channel) const;
    void sendStatus(Client& c, size_t channel, bool wrapped);
    void flushBus(uint64_t nowMs);
    void say(const std::string& line) const;

    std::string name_;
    std::vector<aow::link::Channel> channels_;
    aow::link::Bus& bus_;
    Log log_;
    Tap tap_;
    size_t maxClients_;
    std::map<ClientId, Client> clients_;
    std::vector<std::pair<ClientId, std::string>> closing_;
    std::vector<std::vector<Pending>> tx_;
    uint32_t connections_ = 0;
};

}  // namespace aow::proemion
