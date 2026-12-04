#include "BarcodeEnhancer.h"
#include <opencv2/imgproc.hpp>
#include <algorithm>
#include <cmath>
#include <vector>

namespace dlcv_infer { namespace flow { namespace barcode {
namespace {
// Math.Round / np.rint 的偶数舍入，不使用 std::round 的远离零舍入。
int RoundEven(double value) {
    double low = std::floor(value), fraction = value - low;
    return static_cast<int>(fraction < .5 ? low : fraction > .5 ? low + 1 :
        (static_cast<int>(low) % 2 == 0 ? low : low + 1));
}
double Energy(const cv::Mat& clipped, double shear, std::vector<float>& acc) {
    std::fill(acc.begin(), acc.end(), 0.f);
    for (int y = 0; y < clipped.rows; ++y) {
        int shift = RoundEven((y - (clipped.rows - 1)*.5) * (shear / clipped.rows));
        const auto* row = clipped.ptr<uint8_t>(y);
        for (int x = 0; x < clipped.cols; ++x)
            acc[x] += row[std::max(0, std::min(clipped.cols - 1, x + shift))];
    }
    double energy = 0;
    for (size_t x = 1; x < acc.size(); ++x) { double d = acc[x] - acc[x-1]; energy += d*d; }
    return energy;
}
}

cv::Mat Enhance(const cv::Mat& gray, int attempt) {
    cv::Mat work = gray;
    if (attempt >= 5 && gray.cols > 360) {
        cv::resize(gray, work, cv::Size(260, std::max(16, static_cast<int>(std::llround(gray.rows * 260.0 / gray.cols)))), 0, 0, cv::INTER_AREA);
    }
    int w = work.cols, h = work.rows;
    bool isExt = attempt >= 5;
    double topRatio = attempt == 2 || attempt == 4 || attempt == 8 ? .05 : (attempt == 3 ? .18 : (attempt == 5 || attempt == 6 ? .05 : (attempt == 7 ? .45 : .22)));
    double botRatio = attempt == 2 || attempt == 4 || attempt == 8 ? .55 : (attempt == 3 ? .80 : (isExt ? .95 : .78));
    bool softer = attempt == 3;
    int y0 = static_cast<int>(h * topRatio);
    int y1 = std::min(h, std::max(y0 + 1, static_cast<int>(h * botRatio)));
    int bh = y1 - y0, uw = w * 2;
    cv::Mat band = work(cv::Rect(0, y0, w, bh)), clipped;
    cv::min(band, 200, clipped);
    std::vector<float> acc(w);
    double best = 0, score = -1;
    for (int i = 0; i < 9; ++i) {
        double shear = -6 + i * 1.5, energy = Energy(clipped, shear, acc);
        if (energy > score) { score = energy; best = shear; }
    }
    double center = best;
    for (double delta : {-.75, -.375, .375, .75}) {
        double shear = center + delta, energy = Energy(clipped, shear, acc);
        if (energy > score) { score = energy; best = shear; }
    }
    cv::Mat up;
    cv::resize(band, up, cv::Size(uw, bh), 0, 0, cv::INTER_CUBIC);
    std::vector<int> shifts(bh);
    for (int y = 0; y < bh; ++y) shifts[y] = RoundEven((y - (bh - 1)*.5) * (best * 2 / bh));
    double pct = attempt == 1 || attempt >= 6 ? .50 : (softer ? .45 : .35);
    int k = RoundEven(pct * (bh - 1));
    std::vector<uint8_t> column(bh);
    cv::Mat profile(1, uw, CV_32FC1), smooth, blur;
    for (int x = 0; x < uw; ++x) {
        for (int y = 0; y < bh; ++y) column[y] = up.ptr<uint8_t>(y)[std::max(0, std::min(uw - 1, x + shifts[y]))];
        std::nth_element(column.begin(), column.begin() + k, column.end());
        profile.at<float>(0, x) = column[k];
    }
    cv::GaussianBlur(profile, smooth, cv::Size(), softer ? 2.8 : 1.6, 0);
    cv::GaussianBlur(smooth, blur, cv::Size(), softer ? 9.0 : 7.0, 0);
    std::vector<float> sharp(uw);
    for (int x = 0; x < uw; ++x) sharp[x] = smooth.at<float>(0, x) + (softer ? 1.4f : 1.8f) * (smooth.at<float>(0, x) - blur.at<float>(0, x));
    auto sorted = sharp;
    std::sort(sorted.begin(), sorted.end());
    float low = sorted[static_cast<int>(.10 * (uw - 1))];
    float span = std::max(sorted[static_cast<int>(.90 * (uw - 1))] - low, 1.f);
    const float thresholds[] = {.18f, .22f, .26f, .30f, .34f};
    const float softThresholds[] = {.22f, .28f, .34f, .40f, .46f};
    const float extThresholds[] = {.18f, .26f, .34f, .42f, .50f, .58f};
    int nBands = isExt ? 6 : 5;
    int bandH = isExt ? 36 : 44;
    cv::Mat output(nBands * bandH + 48, uw + 160, CV_8UC1, cv::Scalar(255));
    for (int index = 0; index < nBands; ++index) {
        float tr = isExt ? extThresholds[index] : (softer ? softThresholds[index] : thresholds[index]);
        float threshold = low + tr * span;
        for (int y = 24 + index * bandH; y < 24 + (index + 1) * bandH; ++y) {
            auto* row = output.ptr<uint8_t>(y) + 80;
            for (int x = 0; x < uw; ++x) row[x] = sharp[x] >= threshold ? 255 : 0;
        }
    }
    int whiteExpand = attempt == 3 || attempt == 5 ? 2 : (attempt == 4 || attempt >= 6 ? 3 : 1);
    if (whiteExpand > 1)
        cv::dilate(output, output, cv::getStructuringElement(cv::MORPH_RECT, cv::Size(whiteExpand, 1)));
    return output;
}
} } }
