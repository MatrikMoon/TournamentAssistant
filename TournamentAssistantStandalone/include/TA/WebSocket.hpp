#pragma once

#include <atomic>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <deque>
#include <mutex>
#include <string>
#include <vector>

struct wslay_event_context;

namespace TA {
    // A client WebSocket (RFC 6455) over a TLS connection made by libcurl. curl does the TCP connect and TLS,
    // with the certificate and host name checked, and the frames are done by the vendored wslay (see vendor/README.md).
    // We write only the HTTP upgrade request and check the server's answer to it.
    //
    // Every message we send is one unfragmented binary frame, whatever its size: Fleck 1.2.0, the server's
    // WebSocket library, mishandles a control frame that arrives in the middle of a fragmented message.
    // Pings from the server are answered with pongs while receive() is being called.
    //
    // open() and close() must not run at the same time as send() or receive(). send() and receive() can run
    // on two different threads at once.
    class WebSocket {
    public:
        struct Options {
            std::string host;
            int port = 0;
            std::string path = "/";
            // PEM root certificates the server's certificate is checked against. Empty means curl's built-in default
            std::string caBundle;
            std::string userAgent;
            // Optional CURLOPT_CONNECT_TO entry ("host:port:connect-host:connect-port"). For tests that reach a
            // server under another address while still checking its certificate for `host`
            std::string connectTo;
            long connectTimeoutSeconds = 30;
            // Bigger incoming messages close the connection (1009). Matches PacketWrapper.maxPayloadSize
            size_t maxMessageSize = 16u * 1024u * 1024u;
            // Nothing at all from the server for this long counts as a lost connection. The server sends a keep-alive
            // frame every 15 seconds, and without this a network that silently went away would look connected until
            // TCP gives up, about 15 minutes later. 0 turns it off
            long silenceLimitSeconds = 45;
        };

        enum class ReceiveResult { Message, Timeout, Closed };

        WebSocket() = default;
        ~WebSocket();
        WebSocket(WebSocket const&) = delete;
        WebSocket& operator=(WebSocket const&) = delete;

        // Blocks through DNS, TCP, TLS and the HTTP upgrade. Gives up early when stop is set. On failure
        // error says why, in words that can be shown to the player
        bool open(Options const& options, std::atomic<bool> const& stop, std::string& error);

        // Sends one binary message as a single frame and returns once all of it has been handed to TLS.
        // Calls from different threads are sent one whole message at a time
        bool send(std::vector<uint8_t> const& message, std::atomic<bool> const& stop);

        // Waits up to timeout for the next whole binary message, in arrival order
        ReceiveResult receive(std::vector<uint8_t>& message, std::chrono::milliseconds timeout);

        // Sends a close frame if the connection still works, then drops it
        void close();

        // Why the connection failed or closed, empty if it didn't
        std::string lastError() const;

    private:
        // wslay's callbacks, in WebSocket.cpp
        friend struct WebSocketCallbacks;

        bool handshake(Options const& options, std::atomic<bool> const& stop, std::string& error);
        bool writeAll(uint8_t const* data, size_t size, std::atomic<bool> const* stop, std::chrono::milliseconds stallLimit);
        // Hands the bytes wslay has produced to TLS. With wait false it returns at once if another thread is already doing it
        bool flush(bool wait, std::atomic<bool> const* stop, std::chrono::milliseconds stallLimit);
        void waitForSocket(bool forWrite, std::chrono::milliseconds timeout) const;
        void setError(std::string error);

        // Lock order: sendMutex_, then wslayMutex_, then outboxMutex_ or curlMutex_. flushMutex_, then outboxMutex_ or curlMutex_
        std::mutex sendMutex_;
        std::mutex wslayMutex_;
        std::mutex flushMutex_;
        std::mutex outboxMutex_;
        std::mutex curlMutex_;
        mutable std::mutex errorMutex_;

        void* curl_ = nullptr;
        int socket_ = -1;
        wslay_event_context* ctx_ = nullptr;
        std::atomic<bool> broken_{false};
        std::string error_;

        // Bytes that came in after the upgrade response, read by wslay before anything else
        std::vector<uint8_t> handshakeLeftover_;
        size_t handshakeLeftoverOffset_ = 0;
        // Framed bytes waiting to be written to TLS
        std::vector<uint8_t> outbox_;
        // Whole messages received but not yet handed out by receive()
        std::deque<std::vector<uint8_t>> inbox_;
        bool recvWouldBlock_ = false;
        size_t recvBudget_ = 0;
        std::chrono::seconds silenceLimit_{0};
        std::chrono::steady_clock::time_point lastReceived_;
    };
}
