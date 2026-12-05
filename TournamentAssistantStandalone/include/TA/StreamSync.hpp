#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace TA::StreamSync {
    void begin();
    // pauses like streamsync, shows a countdown, and resumes at 0
    void beginCountdown(int32_t countdownMs);
    void finish();
    void clear();
    void clearImmediate();
    void showColor(std::string color);
    void setImage(std::vector<uint8_t> bytes);
    void showImage(bool show);
}
