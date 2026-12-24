#include "TA/WebSocket.hpp"

#include "libcurl/shared/curl.h"

#include <wslay/wslay.h>

#include <poll.h>

#include <algorithm>
#include <cctype>
#include <cstring>
#include <map>
#include <thread>

// From OpenSSL, which qpm's libcurl.a is built with and carries inside it. Its headers don't come with it,
// so the two functions used here are declared by hand. Both are long-standing public OpenSSL API
extern "C" {
    unsigned char* SHA1(unsigned char const* data, size_t length, unsigned char* digest);
    int RAND_bytes(unsigned char* buffer, int length);
}

namespace TA {
    namespace {
        // RFC 6455 section 1.3
        constexpr char kAcceptGuid[] = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        constexpr size_t kMaxHandshakeResponse = 16 * 1024;
        // How much one pass of receive() reads before it lets a waiting send() at the connection
        constexpr size_t kRecvBudget = 256 * 1024;
        // A write that makes no progress for this long gives up and drops the connection
        constexpr auto kSendStallLimit = std::chrono::seconds(30);
        constexpr auto kCloseStallLimit = std::chrono::milliseconds(500);
        constexpr auto kPollInterval = std::chrono::milliseconds(50);

        CURL* asCurl(void* curl) {
            return static_cast<CURL*>(curl);
        }

        std::string base64(uint8_t const* data, size_t size) {
            static constexpr char alphabet[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
            std::string out;
            out.reserve((size + 2) / 3 * 4);
            for (size_t i = 0; i < size; i += 3) {
                uint32_t chunk = uint32_t(data[i]) << 16;
                if (i + 1 < size) chunk |= uint32_t(data[i + 1]) << 8;
                if (i + 2 < size) chunk |= uint32_t(data[i + 2]);
                out.push_back(alphabet[(chunk >> 18) & 0x3f]);
                out.push_back(alphabet[(chunk >> 12) & 0x3f]);
                out.push_back(i + 1 < size ? alphabet[(chunk >> 6) & 0x3f] : '=');
                out.push_back(i + 2 < size ? alphabet[chunk & 0x3f] : '=');
            }
            return out;
        }

        std::string lowercase(std::string value) {
            std::transform(value.begin(), value.end(), value.begin(), [](unsigned char ch) { return char(std::tolower(ch)); });
            return value;
        }

        std::string trim(std::string const& value) {
            auto start = value.find_first_not_of(" \t");
            if (start == std::string::npos) return {};
            auto end = value.find_last_not_of(" \t");
            return value.substr(start, end - start + 1);
        }

        // Whether a comma separated header value such as "keep-alive, Upgrade" has token in it, ignoring case
        bool hasToken(std::string const& value, std::string const& token) {
            size_t start = 0;
            while (start <= value.size()) {
                auto end = value.find(',', start);
                if (end == std::string::npos) end = value.size();
                if (lowercase(trim(value.substr(start, end - start))) == token) return true;
                start = end + 1;
            }
            return false;
        }

        int abortWhenStopped(void* clientp, curl_off_t, curl_off_t, curl_off_t, curl_off_t) {
            return static_cast<std::atomic<bool> const*>(clientp)->load() ? 1 : 0;
        }

        std::string bracketIfIpv6(std::string const& host) {
            return host.find(':') != std::string::npos ? "[" + host + "]" : host;
        }
    }

    struct WebSocketCallbacks {
        // Called by wslay_event_recv, which runs under wslayMutex_
        static ssize_t recv(wslay_event_context_ptr ctx, uint8_t* buf, size_t len, int, void* userData) {
            auto& self = *static_cast<WebSocket*>(userData);
            if (self.handshakeLeftoverOffset_ < self.handshakeLeftover_.size()) {
                auto count = std::min(len, self.handshakeLeftover_.size() - self.handshakeLeftoverOffset_);
                std::memcpy(buf, self.handshakeLeftover_.data() + self.handshakeLeftoverOffset_, count);
                self.handshakeLeftoverOffset_ += count;
                return ssize_t(count);
            }
            if (self.recvBudget_ == 0) {
                // Not really out of data, receive() goes round again without waiting on the socket
                wslay_event_set_error(ctx, WSLAY_ERR_WOULDBLOCK);
                return -1;
            }

            size_t received = 0;
            CURLcode result;
            {
                std::scoped_lock lock(self.curlMutex_);
                if (!self.curl_) {
                    wslay_event_set_error(ctx, WSLAY_ERR_CALLBACK_FAILURE);
                    return -1;
                }
                result = curl_easy_recv(asCurl(self.curl_), buf, std::min(len, self.recvBudget_), &received);
            }
            if (result == CURLE_AGAIN) {
                self.recvWouldBlock_ = true;
                wslay_event_set_error(ctx, WSLAY_ERR_WOULDBLOCK);
                return -1;
            }
            if (result != CURLE_OK) {
                self.setError(std::string("Connection lost: ") + curl_easy_strerror(result));
                wslay_event_set_error(ctx, WSLAY_ERR_CALLBACK_FAILURE);
                return -1;
            }
            if (received == 0) {
                self.setError("The server closed the connection");
                wslay_event_set_error(ctx, WSLAY_ERR_CALLBACK_FAILURE);
                return -1;
            }
            self.recvBudget_ -= received;
            self.lastReceived_ = std::chrono::steady_clock::now();
            return ssize_t(received);
        }

        // Called by wslay_event_send. Never blocks: the bytes are collected and flush() writes them to TLS
        // after wslayMutex_ is released, so a slow write never holds up receiving
        static ssize_t send(wslay_event_context_ptr, uint8_t const* data, size_t len, int, void* userData) {
            auto& self = *static_cast<WebSocket*>(userData);
            std::scoped_lock lock(self.outboxMutex_);
            self.outbox_.insert(self.outbox_.end(), data, data + len);
            return ssize_t(len);
        }

        static int genmask(wslay_event_context_ptr, uint8_t* buf, size_t len, void*) {
            return RAND_bytes(buf, int(len)) == 1 ? 0 : -1;
        }

        static void onMessage(wslay_event_context_ptr, wslay_event_on_msg_recv_arg const* arg, void* userData) {
            auto& self = *static_cast<WebSocket*>(userData);
            // Pings are answered by wslay itself and a close is picked up by receive(). Text messages aren't part of our protocol
            if (arg->opcode != WSLAY_BINARY_FRAME) return;
            self.inbox_.emplace_back(arg->msg, arg->msg + arg->msg_length);
        }
    };

    WebSocket::~WebSocket() {
        close();
    }

    void WebSocket::setError(std::string error) {
        std::scoped_lock lock(errorMutex_);
        error_ = std::move(error);
    }

    std::string WebSocket::lastError() const {
        std::scoped_lock lock(errorMutex_);
        return error_;
    }

    void WebSocket::waitForSocket(bool forWrite, std::chrono::milliseconds timeout) const {
        if (socket_ < 0) {
            std::this_thread::sleep_for(timeout);
            return;
        }
        pollfd entry{};
        entry.fd = socket_;
        entry.events = forWrite ? POLLOUT : POLLIN;
        ::poll(&entry, 1, int(timeout.count()));
    }

    bool WebSocket::open(Options const& options, std::atomic<bool> const& stop, std::string& error) {
        close();
        broken_ = false;
        setError({});

        auto* curl = curl_easy_init();
        if (!curl) {
            error = "Couldn't start a connection";
            return false;
        }

        auto url = "https://" + bracketIfIpv6(options.host) + ":" + std::to_string(options.port) + "/";
        curl_easy_setopt(curl, CURLOPT_URL, url.c_str());
        curl_easy_setopt(curl, CURLOPT_CONNECT_ONLY, 1L);
        curl_easy_setopt(curl, CURLOPT_NOSIGNAL, 1L);
        curl_easy_setopt(curl, CURLOPT_CONNECTTIMEOUT, options.connectTimeoutSeconds);
        curl_easy_setopt(curl, CURLOPT_TCP_NODELAY, 1L);
        curl_easy_setopt(curl, CURLOPT_NOPROGRESS, 0L);
        curl_easy_setopt(curl, CURLOPT_XFERINFOFUNCTION, abortWhenStopped);
        curl_easy_setopt(curl, CURLOPT_XFERINFODATA, const_cast<std::atomic<bool>*>(&stop));
        // The server's certificate has to chain to a trusted root and be for the host we asked for
        curl_easy_setopt(curl, CURLOPT_SSL_VERIFYPEER, 1L);
        curl_easy_setopt(curl, CURLOPT_SSL_VERIFYHOST, 2L);
        if (!options.caBundle.empty()) {
            curl_blob caBlob{const_cast<char*>(options.caBundle.data()), options.caBundle.size(), CURL_BLOB_COPY};
            if (curl_easy_setopt(curl, CURLOPT_CAINFO_BLOB, &caBlob) != CURLE_OK) {
                curl_easy_cleanup(curl);
                error = "Couldn't load the root certificates";
                return false;
            }
            curl_easy_setopt(curl, CURLOPT_CAINFO, nullptr);
            curl_easy_setopt(curl, CURLOPT_CAPATH, nullptr);
        }
        curl_slist* connectTo = nullptr;
        if (!options.connectTo.empty()) {
            connectTo = curl_slist_append(nullptr, options.connectTo.c_str());
            curl_easy_setopt(curl, CURLOPT_CONNECT_TO, connectTo);
        }

        auto result = curl_easy_perform(curl);
        curl_easy_setopt(curl, CURLOPT_NOPROGRESS, 1L);
        curl_easy_setopt(curl, CURLOPT_CONNECT_TO, nullptr);
        curl_slist_free_all(connectTo);
        if (result != CURLE_OK) {
            error = stop ? "Cancelled" : curl_easy_strerror(result);
            curl_easy_cleanup(curl);
            return false;
        }

        curl_socket_t activeSocket = CURL_SOCKET_BAD;
        curl_easy_getinfo(curl, CURLINFO_ACTIVESOCKET, &activeSocket);
        {
            std::scoped_lock lock(curlMutex_);
            curl_ = curl;
            socket_ = activeSocket == CURL_SOCKET_BAD ? -1 : int(activeSocket);
        }

        if (!handshake(options, stop, error)) {
            close();
            return false;
        }

        wslay_event_callbacks callbacks{
            WebSocketCallbacks::recv,
            WebSocketCallbacks::send,
            WebSocketCallbacks::genmask,
            nullptr,
            nullptr,
            nullptr,
            WebSocketCallbacks::onMessage,
        };
        {
            std::scoped_lock lock(wslayMutex_);
            if (wslay_event_context_client_init(&ctx_, &callbacks, this) != 0) {
                ctx_ = nullptr;
                error = "Out of memory";
            } else {
                wslay_event_config_set_max_recv_msg_length(ctx_, options.maxMessageSize);
                silenceLimit_ = std::chrono::seconds(std::max(0L, options.silenceLimitSeconds));
                lastReceived_ = std::chrono::steady_clock::now();
            }
        }
        if (!ctx_) {
            close();
            return false;
        }
        return true;
    }

    bool WebSocket::handshake(Options const& options, std::atomic<bool> const& stop, std::string& error) {
        uint8_t keyBytes[16];
        if (RAND_bytes(keyBytes, sizeof(keyBytes)) != 1) {
            error = "Couldn't make a WebSocket key";
            return false;
        }
        auto key = base64(keyBytes, sizeof(keyBytes));

        auto host = bracketIfIpv6(options.host);
        if (options.port != 443) host += ":" + std::to_string(options.port);
        auto request = "GET " + options.path + " HTTP/1.1\r\n"
                       "Host: " + host + "\r\n"
                       "Upgrade: websocket\r\n"
                       "Connection: Upgrade\r\n"
                       "Sec-WebSocket-Key: " + key + "\r\n"
                       "Sec-WebSocket-Version: 13\r\n";
        if (!options.userAgent.empty()) request += "User-Agent: " + options.userAgent + "\r\n";
        request += "\r\n";

        auto timeout = std::chrono::seconds(std::max(1L, options.connectTimeoutSeconds));
        if (!writeAll(reinterpret_cast<uint8_t const*>(request.data()), request.size(), &stop, timeout)) {
            error = stop ? "Cancelled" : "Couldn't send the WebSocket upgrade request: " + lastError();
            return false;
        }

        auto deadline = std::chrono::steady_clock::now() + timeout;
        std::string response;
        size_t headerEnd = std::string::npos;
        char buffer[4096];
        while (headerEnd == std::string::npos) {
            if (stop) {
                error = "Cancelled";
                return false;
            }
            if (std::chrono::steady_clock::now() > deadline) {
                error = "The server didn't answer the WebSocket upgrade";
                return false;
            }
            size_t received = 0;
            CURLcode result;
            {
                std::scoped_lock lock(curlMutex_);
                result = curl_easy_recv(asCurl(curl_), buffer, sizeof(buffer), &received);
            }
            if (result == CURLE_AGAIN) {
                waitForSocket(false, kPollInterval);
                continue;
            }
            if (result != CURLE_OK) {
                error = std::string("Connection lost during the WebSocket upgrade: ") + curl_easy_strerror(result);
                return false;
            }
            if (received == 0) {
                error = "The server closed the connection during the WebSocket upgrade";
                return false;
            }
            response.append(buffer, received);
            headerEnd = response.find("\r\n\r\n");
            if (headerEnd == std::string::npos && response.size() > kMaxHandshakeResponse) {
                error = "The server's answer to the WebSocket upgrade is too long";
                return false;
            }
        }

        // Anything after the headers is already WebSocket frames
        handshakeLeftover_.assign(response.begin() + headerEnd + 4, response.end());
        handshakeLeftoverOffset_ = 0;

        auto head = response.substr(0, headerEnd);
        auto lineEnd = head.find("\r\n");
        auto statusLine = head.substr(0, lineEnd);
        if (statusLine.rfind("HTTP/1.1 101", 0) != 0) {
            error = "The server refused the WebSocket connection (" + statusLine + ")";
            return false;
        }

        std::map<std::string, std::string> headers;
        while (lineEnd != std::string::npos) {
            auto start = lineEnd + 2;
            lineEnd = head.find("\r\n", start);
            auto line = head.substr(start, lineEnd == std::string::npos ? std::string::npos : lineEnd - start);
            auto colon = line.find(':');
            if (colon == std::string::npos) continue;
            auto& value = headers[lowercase(trim(line.substr(0, colon)))];
            if (!value.empty()) value += ", ";
            value += trim(line.substr(colon + 1));
        }

        uint8_t digest[20];
        auto keyAndGuid = key + kAcceptGuid;
        SHA1(reinterpret_cast<unsigned char const*>(keyAndGuid.data()), keyAndGuid.size(), digest);
        auto expectedAccept = base64(digest, sizeof(digest));

        if (lowercase(headers["upgrade"]) != "websocket" || !hasToken(headers["connection"], "upgrade")) {
            error = "The server answered the WebSocket upgrade without upgrading";
            return false;
        }
        if (headers["sec-websocket-accept"] != expectedAccept) {
            error = "The server's WebSocket accept key is wrong";
            return false;
        }
        // We asked for neither, so the server mustn't pick any
        if (!headers["sec-websocket-extensions"].empty() || !headers["sec-websocket-protocol"].empty()) {
            error = "The server chose a WebSocket extension or subprotocol we didn't ask for";
            return false;
        }
        return true;
    }

    bool WebSocket::writeAll(uint8_t const* data, size_t size, std::atomic<bool> const* stop, std::chrono::milliseconds stallLimit) {
        size_t offset = 0;
        auto lastProgress = std::chrono::steady_clock::now();
        while (offset < size) {
            if (stop && *stop) {
                // Part of a frame may be out, so the stream can't be used any more
                broken_ = true;
                return false;
            }
            size_t sent = 0;
            CURLcode result;
            {
                std::scoped_lock lock(curlMutex_);
                if (!curl_) {
                    broken_ = true;
                    return false;
                }
                // After CURLE_AGAIN this is called again with the same pointer and length, as TLS requires
                result = curl_easy_send(asCurl(curl_), data + offset, size - offset, &sent);
            }
            if (result == CURLE_AGAIN || (result == CURLE_OK && sent == 0)) {
                if (std::chrono::steady_clock::now() - lastProgress > stallLimit) {
                    setError("Sending to the server stalled");
                    broken_ = true;
                    return false;
                }
                waitForSocket(true, kPollInterval);
                continue;
            }
            if (result != CURLE_OK) {
                setError(std::string("Connection lost: ") + curl_easy_strerror(result));
                broken_ = true;
                return false;
            }
            offset += sent;
            lastProgress = std::chrono::steady_clock::now();
        }
        return true;
    }

    bool WebSocket::flush(bool wait, std::atomic<bool> const* stop, std::chrono::milliseconds stallLimit) {
        std::unique_lock flushLock(flushMutex_, std::defer_lock);
        if (wait) flushLock.lock();
        else if (!flushLock.try_lock()) return !broken_;

        // Written from a buffer of its own, so it stays put while new bytes are added to outbox_
        std::vector<uint8_t> pending;
        while (true) {
            {
                std::scoped_lock lock(outboxMutex_);
                if (outbox_.empty()) return !broken_;
                pending.clear();
                pending.swap(outbox_);
            }
            if (!writeAll(pending.data(), pending.size(), stop, stallLimit)) return false;
        }
    }

    bool WebSocket::send(std::vector<uint8_t> const& message, std::atomic<bool> const& stop) {
        std::scoped_lock sendLock(sendMutex_);
        {
            std::scoped_lock lock(wslayMutex_);
            if (!ctx_ || broken_) return false;
            wslay_event_msg msg{WSLAY_BINARY_FRAME, message.data(), message.size()};
            if (wslay_event_queue_msg(ctx_, &msg) != 0) {
                // The connection is closing
                return false;
            }
            // Non-fragmented messages always go out as a single frame
            if (wslay_event_send(ctx_) != 0) {
                broken_ = true;
                return false;
            }
        }
        return flush(true, &stop, kSendStallLimit);
    }

    WebSocket::ReceiveResult WebSocket::receive(std::vector<uint8_t>& message, std::chrono::milliseconds timeout) {
        auto deadline = std::chrono::steady_clock::now() + timeout;
        while (true) {
            bool received = false;
            bool closed = false;
            bool wouldBlock = false;
            {
                std::scoped_lock lock(wslayMutex_);
                if (!inbox_.empty()) {
                    message = std::move(inbox_.front());
                    inbox_.pop_front();
                    return ReceiveResult::Message;
                }
                if (!ctx_) return ReceiveResult::Closed;

                recvWouldBlock_ = false;
                recvBudget_ = kRecvBudget;
                wslay_event_set_error(ctx_, 0);
                if (wslay_event_recv(ctx_) != 0) broken_ = true;
                // Pongs for the pings just read, or the answer to a close
                if (!broken_ && wslay_event_want_write(ctx_) && wslay_event_send(ctx_) != 0) broken_ = true;
                wouldBlock = recvWouldBlock_;

                if (!inbox_.empty()) {
                    // A close that came in after it is picked up by the next call
                    message = std::move(inbox_.front());
                    inbox_.pop_front();
                    received = true;
                } else {
                    if (!broken_ && wouldBlock && silenceLimit_.count() > 0 && std::chrono::steady_clock::now() - lastReceived_ > silenceLimit_) {
                        setError("Heard nothing from the server for " + std::to_string(silenceLimit_.count()) + " seconds");
                        broken_ = true;
                    }
                    closed = broken_ || !wslay_event_want_read(ctx_);
                    if (closed && lastError().empty()) {
                        if (wslay_event_get_close_received(ctx_)) {
                            setError("The server closed the connection (code " + std::to_string(wslay_event_get_status_code_received(ctx_)) + ")");
                        } else if (wslay_event_get_close_sent(ctx_)) {
                            setError("Closed the connection (code " + std::to_string(wslay_event_get_status_code_sent(ctx_)) + ")");
                        } else {
                            setError("Connection lost");
                        }
                    }
                }
            }

            if (closed) {
                flush(true, nullptr, kCloseStallLimit);
                return ReceiveResult::Closed;
            }
            flush(false, nullptr, kSendStallLimit);
            if (received) return ReceiveResult::Message;

            auto now = std::chrono::steady_clock::now();
            if (now >= deadline) return ReceiveResult::Timeout;
            if (wouldBlock) waitForSocket(false, std::min(std::chrono::duration_cast<std::chrono::milliseconds>(deadline - now), std::chrono::milliseconds(kPollInterval)));
        }
    }

    void WebSocket::close() {
        {
            std::scoped_lock lock(wslayMutex_);
            if (ctx_ && !broken_) {
                wslay_event_queue_close(ctx_, WSLAY_CODE_NORMAL_CLOSURE, nullptr, 0);
                wslay_event_send(ctx_);
            }
        }
        if (!broken_) flush(true, nullptr, kCloseStallLimit);
        {
            std::scoped_lock lock(wslayMutex_);
            if (ctx_) {
                wslay_event_context_free(ctx_);
                ctx_ = nullptr;
            }
            inbox_.clear();
            handshakeLeftover_.clear();
            handshakeLeftoverOffset_ = 0;
        }
        {
            std::scoped_lock lock(outboxMutex_);
            outbox_.clear();
        }
        {
            std::scoped_lock lock(curlMutex_);
            if (curl_) {
                curl_easy_cleanup(asCurl(curl_));
                curl_ = nullptr;
            }
            socket_ = -1;
        }
    }
}
