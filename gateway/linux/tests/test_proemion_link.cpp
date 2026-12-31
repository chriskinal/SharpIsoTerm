// SPDX-License-Identifier: MIT
// Copyright (c) 2026 The SharpIsoTerm contributors

#include "proemion_link.h"

#include <string>
#include <vector>

#include "check.h"

using namespace aow::proemion;
using aow::link::Bus;
using aow::link::Channel;
using aow::link::Frame;
using aow::link::Gateway;

namespace {

struct FakeBus : Bus {
    std::vector<Frame> sent;
    std::vector<uint8_t> drained;
    int full = 0;       // answer Full this many times
    bool lose = false;  // answer Lost
    Write write(const Frame& f) override {
        if (full > 0) { --full; return Write::Full; }
        if (lose) return Write::Lost;
        sent.push_back(f);
        return Write::Sent;
    }
    void drain(uint8_t channel) override { drained.push_back(channel); }
};

struct Pdu { uint8_t command; std::string data; };

std::string bytes(std::initializer_list<int> b) {
    std::string s;
    for (int v : b) s += static_cast<char>(v);
    return s;
}

// Splits a client's output into PDUs, checking each one's SOF, checksum and EOF, and empties it.
// An extended-format PDU stays as it is: command 0xD0, the channel and the command in its data.
std::vector<Pdu> take(Server& s, Server::ClientId id) {
    std::vector<Pdu> out;
    std::string* o = s.output(id);
    if (!o) return out;
    size_t at = 0;
    while (o->size() - at >= 5) {
        const size_t n = static_cast<uint8_t>((*o)[at + 1]), total = n + 4;
        CHECK((*o)[at] == 0x43 && n >= 1 && o->size() - at >= total);
        if (o->size() - at < total || n < 1) break;
        uint8_t x = 0;
        for (size_t i = 0; i < total - 2; ++i) x ^= static_cast<uint8_t>((*o)[at + i]);
        CHECK(static_cast<uint8_t>((*o)[at + total - 2]) == x && (*o)[at + total - 1] == 0x0D);
        out.push_back({static_cast<uint8_t>((*o)[at + 2]), o->substr(at + 3, n - 1)});
        at += total;
    }
    CHECK(at == o->size());
    o->clear();
    return out;
}

void send(Server& s, Server::ClientId id, const std::string& b, uint64_t now) {
    s.received(id, reinterpret_cast<const uint8_t*>(b.data()), b.size(), now);
}

std::string pdu(uint8_t command, const std::string& data = "", int channel = -1) {
    std::string s;
    putPdu(s, command, data, channel);
    return s;
}

bool closing(Server& s, Server::ClientId id) {
    for (auto& [cid, last] : s.takeClosing())
        if (cid == id) return true;
    return false;
}

std::vector<Channel> twoChannels() {
    Channel a, b;
    a.name = "hatcan2";
    a.bitrate = 250000;
    a.state = aow::link::ErrorActive;
    b.name = "can1";
    b.bitrate = 500000;
    b.state = aow::link::ErrorActive;
    return {a, b};
}

}  // namespace

int main() {
    // The manual's two examples: 11-bit id 0x789 with 8 bytes, plain and on the second channel.
    {
        Frame f;
        f.id = 0x789;
        f.len = 8;
        for (int i = 0; i < 8; ++i) f.data[i] = static_cast<uint8_t>(0x11 + i);
        std::string s;
        putFramePdu(s, f);
        CHECK(s == bytes({0x43, 0x0B, 0x00, 0x07, 0x89, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0xCE, 0x0D}));
        f.channel = 1;
        s.clear();
        putFramePdu(s, f);
        CHECK(s == bytes({0x43, 0x0D, 0xD0, 0x01, 0x00, 0x07, 0x89, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x0D}));
        CHECK(bitrateKey(250000) == 0x04 && bitrateKey(100000) == 0xFE && bitrateKey(1000000) == 0x07 && bitrateKey(33333) == 0xFF);
    }

    FakeBus bus;
    std::vector<std::string> logs;
    Server s("AOW HAT test", twoChannels(), bus, [&](const std::string& l) { logs.push_back(l); }, 3);
    std::vector<Frame> tapped;
    s.onFrame([&](const Frame& f) { tapped.push_back(f); });
    uint64_t t = 1000;

    // Nothing is said to a new client, and the bus is not drained for it: others may be on it.
    s.accepted(1, "10.0.0.2", t);
    s.tick(t);
    CHECK(take(s, 1).empty() && bus.drained.empty() && s.clients() == 1 && s.connections() == 1);

    // What a client asks on connecting, in two pieces: the device ID, the bitrate.
    const std::string ask = pdu(DeviceId) + pdu(GetBitrate);
    send(s, 1, ask.substr(0, 7), t);
    std::vector<Pdu> m = take(s, 1);
    CHECK(m.size() == 1 && m[0].command == DeviceId && m[0].data == "AOW HAT test");
    send(s, 1, ask.substr(7), t);
    m = take(s, 1);
    CHECK(m.size() == 1 && m[0].command == GetBitrate && m[0].data == bytes({0x04}));
    // Setting it is answered with the interface's own: taken if it is the same, seen not to be otherwise.
    send(s, 1, pdu(SetBitrate, bytes({0x04})) + pdu(SetBitrate, bytes({0x05})), t);
    m = take(s, 1);
    CHECK(m.size() == 2 && m[0].command == SetBitrate && m[0].data == bytes({0x04}) && m[1].data == bytes({0x04}));
    // The second channel by the extended format, answered in it; a channel that is not there, and
    // a command not served, are refused; a module's channel is not answered.
    send(s, 1, pdu(GetBitrate, "", 1) + pdu(GetBitrate, "", 2) + pdu(0x47) + pdu(GetBitrate, "", 128), t);
    m = take(s, 1);
    CHECK(m.size() == 3 && m[0].command == Extended && m[0].data == bytes({0x01, GetBitrate, 0x05}));
    CHECK(m.size() == 3 && m[1].command == Extended && m[1].data == bytes({0x02, Refused}) && m[2].command == Refused && m[2].data.empty());
    // The error status: nothing wrong.
    send(s, 1, pdu(ErrorStatus), t);
    m = take(s, 1);
    CHECK(m.size() == 1 && m[0].command == ErrorStatus && m[0].data == bytes({0x00, 0x00}));

    // From the bus to every client: 29-bit and 11-bit, and the second channel in the extended format.
    s.accepted(2, "10.0.0.3", t);
    Frame f;
    f.extended = true;
    f.id = 0x0CE6FF26;
    f.len = 3;
    f.data[0] = 9;
    s.fromBus(f);
    m = take(s, 1);
    CHECK(m.size() == 1 && m[0].command == Frame29 && m[0].data == bytes({0x0C, 0xE6, 0xFF, 0x26, 9, 0, 0}));
    CHECK(take(s, 2).size() == 1);
    f.extended = false;
    f.id = 0x123;
    f.len = 0;
    f.channel = 1;
    s.fromBus(f);
    m = take(s, 1);
    CHECK(m.size() == 1 && m[0].command == Extended && m[0].data == bytes({0x01, Frame11, 0x01, 0x23}));
    take(s, 2);

    // From a client to the bus, to the other client and to the tap, not back to itself. Junk and
    // a PDU with a wrong checksum before it are skipped.
    std::string wrong = pdu(Frame29, bytes({0x18, 0xEC, 0xFF, 0x26, 1}));
    wrong[wrong.size() - 2] ^= 0x55;
    send(s, 1, bytes({0x00, 0x43, 0x0D, 0xFF}) + wrong + pdu(Frame29, bytes({0xF8, 0xEC, 0xFF, 0x26, 1, 2, 3, 4, 5, 6, 7, 8})), t);
    s.tick(t);
    CHECK(bus.sent.size() == 1 && bus.sent[0].id == 0x18ECFF26 && bus.sent[0].extended && bus.sent[0].len == 8 &&
          bus.sent[0].data[7] == 8 && bus.sent[0].channel == 0);
    CHECK(take(s, 1).empty());
    m = take(s, 2);
    CHECK(m.size() == 1 && m[0].command == Frame29 && m[0].data.size() == 12);
    CHECK(tapped.size() == 1 && tapped[0].id == 0x18ECFF26);
    // An 11-bit frame for the second channel; one too long is refused.
    send(s, 2, pdu(Frame11, bytes({0x07, 0x89, 0xAA}), 1) + pdu(Frame11, bytes({0x07, 0x89, 1, 2, 3, 4, 5, 6, 7, 8, 9})), t);
    s.tick(t);
    CHECK(bus.sent.size() == 2 && bus.sent[1].id == 0x789 && !bus.sent[1].extended && bus.sent[1].channel == 1 && bus.sent[1].len == 1);
    m = take(s, 2);
    CHECK(m.size() == 1 && m[0].command == Refused);
    m = take(s, 1);
    CHECK(m.size() == 1 && m[0].command == Extended && m[0].data == bytes({0x01, Frame11, 0x07, 0x89, 0xAA}));

    // The bus full: frames wait, in order; one past 100 ms is dropped, and its sender alone is
    // told (transmit timeout), until it resets the controller.
    bus.sent.clear();
    bus.full = 1000;
    send(s, 1, pdu(Frame11, bytes({0x01, 0x00})) + pdu(Frame11, bytes({0x01, 0x01})), t);
    s.tick(t);
    CHECK(bus.sent.empty() && s.txPending());
    bus.full = 0;
    s.tick(t + 50);
    CHECK(bus.sent.size() == 2 && bus.sent[0].id == 0x100 && bus.sent[1].id == 0x101 && !s.txPending());
    take(s, 1);
    take(s, 2);
    bus.full = 1000;
    send(s, 1, pdu(Frame11, bytes({0x01, 0x02})), t + 100);
    s.tick(t + 150);
    CHECK(take(s, 1).empty());
    s.tick(t + 201);
    m = take(s, 1);
    CHECK(m.size() == 1 && m[0].command == ErrorStatus && m[0].data == bytes({TransmitTimeout, 0}));
    CHECK(!s.txPending());
    m = take(s, 2);
    CHECK(m.size() == 1 && m[0].command == Frame11);  // it heard the frame, and no error of its own
    bus.full = 0;
    s.tick(t + 300);
    CHECK(take(s, 1).empty());  // said once
    send(s, 1, pdu(ResetController), t + 300);
    m = take(s, 1);
    CHECK(m.size() == 1 && m[0].command == ErrorStatus && m[0].data == bytes({0, 0}));

    // A frame the bus will never take (down) is dropped at once.
    bus.lose = true;
    send(s, 1, pdu(Frame11, bytes({0x01, 0x03})), t + 300);
    s.tick(t + 300);
    m = take(s, 1);
    CHECK(m.size() == 1 && m[0].data == bytes({TransmitTimeout, 0}));
    bus.lose = false;
    send(s, 1, pdu(ResetController), t + 300);
    take(s, 1);
    take(s, 2);

    // The bus's state, to every client when it changes: bus-off, warning, an overflow; the second
    // channel's in the extended format.
    std::vector<Channel> ch = twoChannels();
    ch[0].state = aow::link::BusOff;
    s.setChannel(0, ch[0]);
    s.tick(t + 400);
    m = take(s, 1);
    CHECK(m.size() == 1 && m[0].command == ErrorStatus && m[0].data == bytes({BusOff, 0}));
    CHECK(take(s, 2).size() == 1);
    ch[0].state = aow::link::ErrorWarning;
    ch[0].overflow = 7;
    s.setChannel(0, ch[0]);
    ch[1].state = aow::link::Down;
    s.setChannel(1, ch[1]);
    s.tick(t + 500);
    m = take(s, 1);
    CHECK(m.size() == 2 && m[0].data == bytes({ReceiveOverflow | ErrorCounterOverflow, 0}));
    CHECK(m.size() == 2 && m[1].command == Extended && m[1].data == bytes({0x01, ErrorStatus, BusOff, 0}));
    take(s, 2);
    // A client that comes later is told at once what is wrong now, and not of an overflow before it.
    s.accepted(3, "10.0.0.4", t + 500);
    s.tick(t + 500);
    m = take(s, 3);
    CHECK(m.size() == 2 && m[0].data == bytes({ErrorCounterOverflow, 0}));

    // Full (three here): the client heard from longest ago makes room.
    send(s, 1, pdu(ErrorStatus), t + 600);
    send(s, 3, pdu(ErrorStatus), t + 600);
    s.accepted(4, "10.0.0.5", t + 700);
    CHECK(closing(s, 2) && s.clients() == 3 && s.output(2) == nullptr && s.output(4) != nullptr);

    // An interface with no bitrate (virtual CAN) has no key, and takes whatever is set.
    ch[1].bitrate = 0;
    s.setChannel(1, ch[1]);
    send(s, 4, pdu(GetBitrate, "", 1) + pdu(SetBitrate, bytes({0x04}), 1), t + 700);
    m = take(s, 4);
    CHECK(m.size() >= 2 && m[m.size() - 2].data == bytes({0x01, GetBitrate, 0xFF}) && m.back().data == bytes({0x01, SetBitrate, 0x04}));

    // A client that goes takes what it had waiting for the bus with it.
    bus.sent.clear();
    bus.full = 1000;
    ch[0].state = aow::link::ErrorActive;
    s.setChannel(0, ch[0]);
    send(s, 1, pdu(Frame11, bytes({0x02, 0x00})), t + 700);
    send(s, 3, pdu(Frame11, bytes({0x03, 0x00})), t + 700);
    s.tick(t + 700);
    s.lost(1, "closed by the client");
    bus.full = 0;
    s.tick(t + 710);
    CHECK(closing(s, 1) && bus.sent.size() == 1 && bus.sent[0].id == 0x300);

    // Beside the AOW link gateway on the same bus: each one's clients hear the other's frames.
    {
        Gateway g("AOW HAT test", twoChannels(), bus);
        g.onFrame([&](const Frame& fr) { s.fromBus(fr); });
        s.onFrame([&](const Frame& fr) { g.fromBus(fr); });
        std::string hello("AOWL", 4);
        hello += static_cast<char>(1);
        hello += static_cast<char>(0);
        aow::link::putStr(hello, "terminal");
        std::string msg;
        aow::link::putMessage(msg, aow::link::Hello, hello);
        g.accepted(10, "10.0.0.9", t + 800);
        g.received(10, reinterpret_cast<const uint8_t*>(msg.data()), msg.size(), t + 800);
        g.output(10)->clear();
        take(s, 3);
        take(s, 4);
        bus.sent.clear();

        Frame fr;
        fr.extended = true;
        fr.id = 0x18EEFF26;
        fr.len = 8;
        msg.clear();
        aow::link::putFrame(msg, fr);
        g.received(10, reinterpret_cast<const uint8_t*>(msg.data()), msg.size(), t + 800);
        m = take(s, 3);
        CHECK(m.size() == 1 && m[0].command == Frame29 && m[0].data.substr(0, 4) == bytes({0x18, 0xEE, 0xFF, 0x26}));
        CHECK(take(s, 4).size() == 1);

        send(s, 3, pdu(Frame29, bytes({0x18, 0xEE, 0xFF, 0x80, 1})), t + 800);
        const std::string* o = g.output(10);
        CHECK(o && o->size() == 13 && (*o)[0] == aow::link::FrameMsg && static_cast<uint8_t>((*o)[4]) == 0x80);
        CHECK(take(s, 3).empty() && take(s, 4).size() == 1);
        g.tick(t + 800);
        s.tick(t + 800);
        CHECK(bus.sent.size() == 2);
    }

    s.shutdown();
    CHECK(s.takeClosing().size() == 2 && s.clients() == 0);
    CHECK(!logs.empty());
    return finish("proemion_link");
}
