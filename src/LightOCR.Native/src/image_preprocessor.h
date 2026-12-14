#pragma once
#include <cstdint>
#include <vector>

namespace ImagePreprocessor {
    // The input may be a view into a wider captured image, including row padding.
    std::vector<uint8_t> ResizeBgraToBgr(const uint8_t* bgra, int stride,
        int width, int height, int dst_w, int dst_h);
}
