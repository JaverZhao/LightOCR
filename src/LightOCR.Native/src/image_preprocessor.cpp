#include "image_preprocessor.h"
#include <algorithm>
#include <cmath>

std::vector<uint8_t> ImagePreprocessor::ResizeBgraToBgr(
    const uint8_t* bgra, int stride, int width, int height, int dst_w, int dst_h) {
    std::vector<uint8_t> resized(dst_w * dst_h * 3);
    for (int y = 0; y < dst_h; ++y) {
        const float src_y = (y + 0.5f) * height / dst_h - 0.5f;
        const int y0 = std::clamp(static_cast<int>(std::floor(src_y)), 0, height - 1);
        const int y1 = std::min(y0 + 1, height - 1);
        const float fy = std::clamp(src_y - std::floor(src_y), 0.0f, 1.0f);
        for (int x = 0; x < dst_w; ++x) {
            const float src_x = (x + 0.5f) * width / dst_w - 0.5f;
            const int x0 = std::clamp(static_cast<int>(std::floor(src_x)), 0, width - 1);
            const int x1 = std::min(x0 + 1, width - 1);
            const float fx = std::clamp(src_x - std::floor(src_x), 0.0f, 1.0f);
            int dst_idx = (y * dst_w + x) * 3;
            for (int c = 0; c < 3; ++c) {
                const float top =
                    bgra[static_cast<size_t>(y0) * stride + x0 * 4 + c] * (1.0f - fx) +
                    bgra[static_cast<size_t>(y0) * stride + x1 * 4 + c] * fx;
                const float bottom =
                    bgra[static_cast<size_t>(y1) * stride + x0 * 4 + c] * (1.0f - fx) +
                    bgra[static_cast<size_t>(y1) * stride + x1 * 4 + c] * fx;
                resized[dst_idx + c] = static_cast<uint8_t>(
                    std::clamp(top * (1.0f - fy) + bottom * fy, 0.0f, 255.0f));
            }
        }
    }

    return resized;
}
