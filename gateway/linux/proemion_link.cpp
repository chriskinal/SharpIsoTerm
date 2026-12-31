// SPDX-License-Identifier: MIT
// Copyright (c) 2026 The SharpIsoTerm contributors

#include "proemion_link.h"

#include <algorithm>
#include <cstring>

namespace aow::proemion {

using aow::link::Bus;
using aow::link::Channel;
using aow::link::Frame;

namespace {

constexpr uint8_t kSof = 0x43, kEof = 0x0D;

uint8_t checksum(const std::string& b, size_t at, size_t n) {
    uint8_t x = 0;
    for (size_t i = 0; i < n; ++i) x ^= static_cast<uint8_t>(b[at + i]);
    return x;
}

}  // namespace

uint8_t bitrateKey(uint32_t bitrate) {
    switch (bitrate) {
    case 10000: return 0x00;
    case 20000: return 0x01;
    case 50000: return 0x02;
    case 100000: return 0xFE;
    case 125000: return 0x03;
    case 250000: return 0x04;
    case 500000: return 0x05;
    case 800000: return 0x06;
    case 1000000: return 0x07;
    default: return 0xFF;
    }
}

void putPdu(std::string& out, uint8_t command, const std::string& data, int channel) {
    const size_t wrap = channel >= 0 ? 2 : 0;
    const size_t n = std::min<size_t>(data.size(), 255 - 1 - wrap);
    const size_t start = out.size();
    out += static_cast<char>(kSof);
    out += static_cast<char>(1 + wrap + n);
    if (wrap) {
        out += static_cast<char>(Extended);
        out += static_cast<char>(channel);
    }
    out += static_cast<char>(command);
    out.append(data, 0, n);
    out += static_cast<char>(checksum(out, start, out.size() - start));
    out += static_cast<char>(kEof);
}

void putFramePdu(std::string& out, const Frame& f) {
    std::string data;
    for (int i = f.extended ? 3 : 1; i >= 0; --i) data += static_cast<char>((f.id >> (8 * i)) & 0xFF);
    data.append(reinterpret_cast<const char*>(f.data), std::min<uint8_t>(f.len, 8));
    putPdu(out, f.extended ? Frame29 : Frame11, data, f.channel ? f.channel : -1);
}

Server::Server(std::string name, std::vector<Channel> channels, Bus& bus, Log log, size_t maxClients)
    : name_(std::move(name)), channels_(std::move(channels)), bus_(bus), log_(std::move(log)),
      maxClients_(std::max<size_t>(maxClients, 1)), tx_(channels_.size()) {}

void Server::say(const std::string& line) const {
    if (log_) log_(line);
}

void Server::accepted(ClientId id, const std::string& peer, uint64_t nowMs) {
    if (clients_.size() >= maxClients_) {
        ClientId oldest = clients_.begin()->first;
        for (const auto& [other, c] : clients_)
            if (c.heard < clients_.at(oldest).heard) oldest = other;
        drop(oldest, "made room for " + peer);
    }
    Client& c = clients_[id];
    c = Client{};
    c.peer = peer;
    c.heard = nowMs;
    for (const Channel& ch : channels_) c.overflowBase.push_back(ch.overflow);
    c.timedOut.assign(channels_.size(), 0);
    c.reported.assign(channels_.size(), 0);
    ++connections_;
    say("proemion client " + peer);
}

std::string* Server::output(ClientId id) {
    auto it = clients_.find(id);
    return it == clients_.end() ? nullptr : &it->second.out;
}

std::vector<std::pair<Server::ClientId, std::string>> Server::takeClosing() {
    std::vector<std::pair<ClientId, std::string>> out;
    out.swap(closing_);
    return out;
}

bool Server::txPending() const {
    for (const auto& q : tx_)
        if (!q.empty()) return true;
    return false;
}

void Server::drop(ClientId id, const std::string& why) {
    auto it = clients_.find(id);
    if (it == clients_.end()) return;
    const Client& c = it->second;
    closing_.emplace_back(id, std::string());
    say("proemion client gone: " + c.peer + ", " + why + ": to client " + std::to_string(c.toClient) + ", to bus " +
        std::to_string(c.toBus) + ", tx dropped " + std::to_string(c.txDropped));
    for (auto& q : tx_)  // nothing meant for this link goes out after it
        q.erase(std::remove_if(q.begin(), q.end(), [id](const Pending& p) { return p.from == id; }), q.end());
    clients_.erase(it);
}

void Server::lost(ClientId id, const std::string& why) { drop(id, why); }

void Server::shutdown() {
    std::vector<ClientId> ids;
    for (const auto& [id, c] : clients_) ids.push_back(id);
    for (ClientId id : ids) drop(id, "shutting down");
}

void Server::received(ClientId id, const uint8_t* bytes, size_t len, uint64_t nowMs) {
    auto it = clients_.find(id);
    if (it == clients_.end()) return;
    Client& c = it->second;
    c.heard = nowMs;
    c.in.append(reinterpret_cast<const char*>(bytes), len);
    // Bytes that are no PDU (no SOF, a wrong checksum or EOF) are skipped one at a time.
    size_t at = 0;
    while (at < c.in.size()) {
        if (static_cast<uint8_t>(c.in[at]) != kSof) { ++at; continue; }
        if (c.in.size() - at < 2) break;
        const size_t n = static_cast<uint8_t>(c.in[at + 1]), total = n + 4;
        if (n == 0) { ++at; continue; }
        if (c.in.size() - at < total) break;
        if (static_cast<uint8_t>(c.in[at + total - 1]) != kEof ||
            checksum(c.in, at, total - 2) != static_cast<uint8_t>(c.in[at + total - 2])) { ++at; continue; }
        const uint8_t command = static_cast<uint8_t>(c.in[at + 2]);
        std::string data = c.in.substr(at + 3, n - 1);
        at += total;
        handle(id, c, command, std::move(data), nowMs);
    }
    c.in.erase(0, at);
}

void Server::handle(ClientId id, Client& c, uint8_t command, std::string data, uint64_t nowMs) {
    int wrap = -1;  // the channel of a command in the extended format: answered the same way
    size_t channel = 0;
    if (command >= Extended && command <= ExtendedLast) {
        if (data.size() < 2) return;
        channel = static_cast<uint8_t>(data[0]);
        command = static_cast<uint8_t>(data[1]);
        data.erase(0, 2);
        if (channel > 127) return;  // a module of a real device: not ours to answer
        wrap = static_cast<int>(channel);
    }
    if (channel >= channels_.size()) {
        putPdu(c.out, Refused, "", wrap);
        return;
    }
    switch (command) {
    case Frame11:
    case Frame29: {
        const size_t idLen = command == Frame29 ? 4 : 2;
        if (data.size() < idLen || data.size() > idLen + 8) {
            putPdu(c.out, Refused, "", wrap);
            return;
        }
        Frame f;
        f.channel = static_cast<uint8_t>(channel);
        f.extended = command == Frame29;
        for (size_t i = 0; i < idLen; ++i) f.id = (f.id << 8) | static_cast<uint8_t>(data[i]);
        f.id &= f.extended ? 0x1FFFFFFFu : 0x7FFu;
        f.len = static_cast<uint8_t>(data.size() - idLen);
        std::memcpy(f.data, data.data() + idLen, f.len);
        tx_[channel].push_back({f, nowMs + kTxLimitMs, id});
        ++c.toBus;
        // The other clients hear it as they would on the bus.
        std::string msg;
        putFramePdu(msg, f);
        for (auto& [other, o] : clients_)
            if (other != id) {
                o.out += msg;
                ++o.toClient;
            }
        if (tap_) tap_(f);
        return;
    }
    case DeviceId:
        putPdu(c.out, DeviceId, name_.substr(0, 200), wrap);
        return;
    case GetBitrate:
    case SetBitrate: {
        // The bitrate is the interface's own. A client that asked for another sees it was not
        // taken; an interface with none (virtual CAN) takes any.
        uint8_t key = bitrateKey(channels_[channel].bitrate);
        if (command == SetBitrate && channels_[channel].bitrate == 0 && !data.empty()) key = static_cast<uint8_t>(data[0]);
        putPdu(c.out, command, std::string(1, static_cast<char>(key)), wrap);
        return;
    }
    case ResetController:
        c.timedOut[channel] = 0;
        c.overflowBase[channel] = channels_[channel].overflow;
        sendStatus(c, channel, wrap >= 0);
        return;
    case ErrorStatus:
        sendStatus(c, channel, wrap >= 0);
        return;
    default:
        putPdu(c.out, Refused, "", wrap);
        return;
    }
}

uint8_t Server::status(const Client& c, size_t channel) const {
    const Channel& ch = channels_[channel];
    uint8_t flags = 0;
    if (ch.overflow != c.overflowBase[channel]) flags |= ReceiveOverflow;
    if (c.timedOut[channel]) flags |= TransmitTimeout;
    if (ch.state == aow::link::ErrorWarning || ch.state == aow::link::ErrorPassive) flags |= ErrorCounterOverflow;
    if (ch.state == aow::link::BusOff || ch.state == aow::link::Down) flags |= BusOff;
    return flags;
}

void Server::sendStatus(Client& c, size_t channel, bool wrapped) {
    const uint8_t flags = status(c, channel);
    c.reported[channel] = flags;
    std::string data(1, static_cast<char>(flags));
    data += '\0';  // the controller's last error code: not known here
    putPdu(c.out, ErrorStatus, data, wrapped || channel ? static_cast<int>(channel) : -1);
}

void Server::fromBus(const Frame& f) {
    if (clients_.empty()) return;
    std::string msg;
    putFramePdu(msg, f);
    for (auto& [id, c] : clients_) {
        c.out += msg;
        ++c.toClient;
    }
}

void Server::setChannel(uint8_t index, const Channel& c) {
    if (index >= channels_.size()) return;
    Channel& ch = channels_[index];
    const std::string name = ch.name;
    ch = c;
    if (ch.name.empty()) ch.name = name;
}

void Server::flushBus(uint64_t nowMs) {
    for (size_t i = 0; i < tx_.size(); ++i) {
        auto& q = tx_[i];
        size_t done = 0;
        for (; done < q.size(); ++done) {
            Bus::Write w = Bus::Write::Lost;
            if (nowMs <= q[done].deadline) {
                w = bus_.write(q[done].frame);
                if (w == Bus::Write::Full) break;  // the controller's queue is full: the rest wait, in order
            }
            if (w == Bus::Write::Lost) {
                auto it = clients_.find(q[done].from);
                if (it != clients_.end()) {
                    ++it->second.txDropped;
                    it->second.timedOut[i] = 1;
                }
            }
        }
        q.erase(q.begin(), q.begin() + static_cast<std::ptrdiff_t>(done));
    }
}

void Server::tick(uint64_t nowMs) {
    flushBus(nowMs);
    for (auto& [id, c] : clients_)
        for (size_t i = 0; i < channels_.size(); ++i)
            if (status(c, i) != c.reported[i]) sendStatus(c, i, false);
}

}  // namespace aow::proemion
