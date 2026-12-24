// SHA-256 and saber guids. Only the standard library here, so it can be checked against the C# implementation on a computer
#include "TA/SaberSharing.hpp"

#include <cstring>

namespace TA::SaberSharing {
    namespace {
        constexpr uint32_t K[64] = {
            0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
            0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
            0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
            0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
            0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
            0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
            0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
            0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
        };

        uint32_t rotr(uint32_t x, int n) { return (x >> n) | (x << (32 - n)); }

        void compress(uint32_t state[8], uint8_t const block[64]) {
            uint32_t w[64];
            for (int i = 0; i < 16; i++) {
                w[i] = (uint32_t(block[i * 4]) << 24) | (uint32_t(block[i * 4 + 1]) << 16) | (uint32_t(block[i * 4 + 2]) << 8) | uint32_t(block[i * 4 + 3]);
            }
            for (int i = 16; i < 64; i++) {
                uint32_t s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
                uint32_t s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }

            uint32_t a = state[0], b = state[1], c = state[2], d = state[3], e = state[4], f = state[5], g = state[6], h = state[7];
            for (int i = 0; i < 64; i++) {
                uint32_t s1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
                uint32_t choice = (e & f) ^ (~e & g);
                uint32_t temp1 = h + s1 + choice + K[i] + w[i];
                uint32_t s0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
                uint32_t majority = (a & b) ^ (a & c) ^ (b & c);
                uint32_t temp2 = s0 + majority;
                h = g;
                g = f;
                f = e;
                e = d + temp1;
                d = c;
                c = b;
                b = a;
                a = temp1 + temp2;
            }
            state[0] += a; state[1] += b; state[2] += c; state[3] += d;
            state[4] += e; state[5] += f; state[6] += g; state[7] += h;
        }
    }

    std::array<uint8_t, 32> sha256(uint8_t const* data, size_t size) {
        uint32_t state[8] = {0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19};

        size_t offset = 0;
        for (; offset + 64 <= size; offset += 64) compress(state, data + offset);

        // The last block: what's left, a 1 bit, zeros, and the length in bits as a big endian 64 bit number
        uint8_t tail[128] = {};
        size_t remaining = size - offset;
        if (remaining) std::memcpy(tail, data + offset, remaining);
        tail[remaining] = 0x80;
        size_t tailSize = remaining + 1 + 8 <= 64 ? 64 : 128;
        uint64_t bits = uint64_t(size) * 8;
        for (int i = 0; i < 8; i++) tail[tailSize - 1 - i] = uint8_t(bits >> (i * 8));
        compress(state, tail);
        if (tailSize == 128) compress(state, tail + 64);

        std::array<uint8_t, 32> hash{};
        for (int i = 0; i < 8; i++) {
            hash[i * 4] = uint8_t(state[i] >> 24);
            hash[i * 4 + 1] = uint8_t(state[i] >> 16);
            hash[i * 4 + 2] = uint8_t(state[i] >> 8);
            hash[i * 4 + 3] = uint8_t(state[i]);
        }
        return hash;
    }

    // The first 16 bytes of the hash marked as a version 8 (custom) UUID, lowercase with dashes
    std::string guidFromSha256(std::array<uint8_t, 32> const& hash) {
        uint8_t bytes[16];
        std::memcpy(bytes, hash.data(), 16);
        bytes[6] = uint8_t((bytes[6] & 0x0F) | 0x80);
        bytes[8] = uint8_t((bytes[8] & 0x3F) | 0x80);

        constexpr char digits[] = "0123456789abcdef";
        std::string guid;
        guid.reserve(36);
        for (int i = 0; i < 16; i++) {
            if (i == 4 || i == 6 || i == 8 || i == 10) guid.push_back('-');
            guid.push_back(digits[bytes[i] >> 4]);
            guid.push_back(digits[bytes[i] & 0x0F]);
        }
        return guid;
    }
}
