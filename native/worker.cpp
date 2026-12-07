#include "core.hpp"
#include <algorithm>
#include <chrono>
#include <cmath>
#include <fstream>
#include <iostream>
#include <random>
#include <set>
#include <sstream>
using namespace ds;
// Cover both image boundaries; the last tile is right/bottom aligned even when stride does not divide exactly.
static std::vector<int> positions(int size, int tile, int step)
{
    std::vector<int> r;
    int end = std::max(0, size - tile);
    for (int64_t i = 0; i < end; i += step)
        r.push_back(static_cast<int>(i));
    r.push_back(end);
    return r;
}
static std::wstring suffix(fs::path p)
{
    auto s = p.extension().wstring();
    std::transform(s.begin(), s.end(), s.begin(), ::towlower);
    return s;
}
static void output(const Args &a, fs::path src, std::wstring stem, const cv::Mat &img, const Labels &l, Task t,
                   bool angle, bool deg)
{
    auto ip = fs::path(get(a, L"outImages")) / (stem + suffix(src));
    auto lp = fs::path(get(a, L"outLabels")) / (stem + L".txt");
    savePair(ip, lp, img, labelText(l, img.size(), t, angle, deg));
}
// Decode and parse once per source. Use a non-owning ROI unless a smaller image must be padded.
static int tile(const Args &a, fs::path src, const cv::Mat &img, const Labels &labels, Task t, bool deg, int &produced)
{
    int w = integer(a, L"width", 640, 1, 8192), h = integer(a, L"height", 640, 1, 8192),
        sx = get(a, L"overlapX").empty() ? integer(a, L"strideX", std::min(600, w), 1, w)
                                         : w - integer(a, L"overlapX", 0, 0, w - 1),
        sy = get(a, L"overlapY").empty() ? integer(a, L"strideY", std::min(600, h), 1, h)
                                         : h - integer(a, L"overlapY", 0, 0, h - 1);
    double min = number(a, L"minArea", 100, 0, 1e9);
    bool keep = flag(a, L"keepEmpty", true), angle = flag(a, L"angleOutput"), partial = flag(a, L"keepPartial", true);
    auto axisCount = [](int size, int tile, int step) -> int64_t {
        int64_t end = std::max(0, size - tile);
        return (end + step - 1) / step + 1;
    };
    if (axisCount(img.cols, w, sx) * axisCount(img.rows, h, sy) > 1000000)
        throw std::runtime_error("Too many tiles: increase stride");
    auto xs = positions(img.cols, w, sx), ys = positions(img.rows, h, sy);
    int &count = produced;
    count = 0;
    try
    {
        for (int y : ys)
            for (int x : xs)
            {
                checkCancel(a);
                int cw = std::min(w, img.cols - x), ch = std::min(h, img.rows - y);
                auto l = clipped(labels, t, {float(x), float(y), float(cw), float(ch)}, min, partial);
                if (l.empty() && !keep)
                    continue;
                cv::Mat roi = img(cv::Rect(x, y, cw, ch)), padded;
                if (cw != w || ch != h)
                {
                    cv::copyMakeBorder(roi, padded, 0, h - ch, 0, w - cw, cv::BORDER_CONSTANT);
                    roi = padded;
                }
                auto s = src.stem().wstring() + L"_x" + std::to_wstring(x) + L"_y" + std::to_wstring(y) +
                         (l.empty() ? L"_empty" : L"");
                output(a, src, s, roi, l, t, angle, deg);
                count++;
            }
    }
    catch (...)
    {
        if (get(a, L"manifest").empty())
            line("PARTIAL " + std::to_string(count));
        throw;
    }
    return count;
}
// Apply the identical affine/projective transform to the pixels and every object vertex.
static void warp(cv::Mat &image, Labels &labels, const cv::Mat &m, bool perspective, cv::Mat &dst)
{
    if (perspective)
        cv::warpPerspective(image, dst, m, image.size(), cv::INTER_LINEAR, cv::BORDER_CONSTANT);
    else
        cv::warpAffine(image, dst, m, image.size(), cv::INTER_LINEAR, cv::BORDER_CONSTANT);
    for (auto &l : labels)
    {
        Poly p;
        if (perspective)
            cv::perspectiveTransform(l.points, p, m);
        else
            cv::transform(l.points, p, m);
        l.points = std::move(p);
    }
    std::swap(image, dst);
    labels = clipped(labels, Task::Seg, {0, 0, float(image.cols), float(image.rows)}, 0);
}
// Generate one sample at a time, bounding memory independently of the requested augmentation count.
static int augment(const Args &a, fs::path src, const cv::Mat &original, const Labels &labels, Task t, bool deg,
                   int &produced)
{
    const int n = integer(a, L"count", 5, 1, 100), w = original.cols, h = original.rows;
    double min = number(a, L"minArea", 10, 0, 1e9);
    const std::vector<std::wstring> ops = {L"rotate",     L"perspective", L"shift", L"flip",
                                           L"brightness", L"contrast",    L"noise", L"cutout"};
    const double defaults[] = {.3, .3, .3, .3, .5, .3, .3, .1};
    std::vector<int> enabled;
    std::vector<double> rates(8);
    for (int k = 0; k < 8; k++)
    {
        rates[k] = number(a, ops[k] + L"Rate", defaults[k], 0, 1);
        if (flag(a, ops[k], k == 0 || k == 1 || k == 3 || k == 4) && rates[k] > 0)
            enabled.push_back(k);
    }
    if (enabled.empty())
        throw std::runtime_error("Enable at least one transformation with nonzero probability");
    double maxRot = number(a, L"maxAngle", 20, 0, 360), off = number(a, L"offset", .1, 0, .5),
           shift = number(a, L"shiftRatio", .15, 0, .5), bmin = number(a, L"brightnessMin", .8, .1, 3),
           bmax = number(a, L"brightnessMax", 1.2, bmin, 3), cmin = number(a, L"contrastMin", .7, .1, 3),
           cmax = number(a, L"contrastMax", 1.3, cmin, 3), sigma = number(a, L"sigma", 10, 0, 100),
           iou = number(a, L"iou", .2, 0, 1);
    int hole = integer(a, L"holeSize", 20, 1, 500), holes = integer(a, L"holes", 1, 1, 20);
    auto seed = integer(a, L"seed", 42, 0, 2147483647);
    std::mt19937 rng((unsigned)seed ^ (unsigned long)std::hash<std::wstring>{}(src.filename().wstring()));
    auto u = [&](double x, double y) { return std::uniform_real_distribution<double>(x, y)(rng); };
    int &count = produced;
    count = 0;
    const bool keepEmpty = flag(a, L"keepEmpty", true), angleOutput = flag(a, L"angleOutput");
    const std::wstring stem = src.stem().wstring();
    cv::Mat image, scratch, noise, noiseSum;
    Labels l;
    std::vector<int> selected;
    selected.reserve(ops.size());
    try
    {
        for (int i = 1; i <= n; i++)
        {
            checkCancel(a);
            // Reuse image/warp/noise storage without changing RNG draws, transform order or interpolation.
            original.copyTo(image);
            l = labels;
            selected.clear();
            for (int k : enabled)
                if (u(0, 1) < rates[k])
                    selected.push_back(k);
            if (selected.empty())
                selected.push_back(enabled[std::uniform_int_distribution<size_t>(0, enabled.size() - 1)(rng)]);
            for (int k : selected)
            {
                switch (k)
                {
                case 0: {
                    auto m = cv::getRotationMatrix2D({w / 2.f, h / 2.f}, u(-maxRot, maxRot), 1);
                    warp(image, l, m, false, scratch);
                    break;
                }
                case 1: {
                    auto from = corners(0, 0, float(w), float(h)), to = from;
                    for (auto &p : to)
                    {
                        p.x += float(u(-off, off) * w);
                        p.y += float(u(-off, off) * h);
                    }
                    if (cv::isContourConvex(to) && std::abs(cv::contourArea(to)) > 1.0)
                        warp(image, l, cv::getPerspectiveTransform(from, to), true, scratch);
                    break;
                }
                case 2: {
                    cv::Mat m = (cv::Mat_<double>(2, 3) << 1, 0, u(-shift, shift) * w, 0, 1, u(-shift, shift) * h);
                    warp(image, l, m, false, scratch);
                    break;
                }
                case 3: {
                    int code = std::uniform_int_distribution<int>(-1, 1)(rng);
                    cv::flip(image, image, code);
                    for (auto &q : l)
                        for (auto &p : q.points)
                        {
                            if (code != 0)
                                p.x = w - p.x;
                            if (code <= 0)
                                p.y = h - p.y;
                        }
                    break;
                }
                case 4:
                    image.convertTo(image, -1, u(bmin, bmax), 0);
                    break;
                case 5: {
                    double f = u(cmin, cmax);
                    image.convertTo(image, -1, f, 128 * (1 - f));
                    break;
                }
                case 6: {
                    noise.create(image.size(), CV_16SC3);
                    cv::RNG crng(rng());
                    crng.fill(noise, cv::RNG::NORMAL, 0, sigma);
                    cv::add(image, noise, noiseSum, cv::noArray(), CV_16S);
                    noiseSum.convertTo(image, CV_8U);
                    break;
                }
                case 7: {
                    int hw = std::min(hole, w), hh = std::min(hole, h);
                    int placed = 0;
                    for (int tries = 0; tries < holes * 64 && placed < holes; tries++)
                    {
                        cv::Rect r(std::uniform_int_distribution<int>(0, w - hw)(rng),
                                   std::uniform_int_distribution<int>(0, h - hh)(rng), hw, hh);
                        bool ok = true;
                        for (auto &o : l)
                        {
                            auto b = cv::boundingRect(o.points);
                            double inter = (b & r).area(), uni = (double)b.area() + r.area() - inter;
                            if (inter > 0 &&
                                (inter / std::max(1., uni) > iou || inter / std::max(1., (double)b.area()) > iou))
                            {
                                ok = false;
                                break;
                            }
                        }
                        if (ok)
                        {
                            image(r).setTo(cv::Scalar::all(0));
                            placed++;
                        }
                    }
                    if (placed < holes)
                        line("WARN cutout placement limited");
                    break;
                }
                }
            }
            l = clipped(l, t, {0, 0, float(w), float(h)}, min);
            if (l.empty() && !keepEmpty)
                continue;
            auto s = stem + L"_aug" + std::to_wstring(i) + (l.empty() ? L"_empty" : L"");
            output(a, src, s, image, l, t, angleOutput, deg);
            count++;
        }
    }
    catch (...)
    {
        if (get(a, L"manifest").empty())
            line("PARTIAL " + std::to_string(count));
        throw;
    }
    return count;
}
// Scale only the displayed preview before drawing; the input image and labels are never modified.
static int preview(const Args &a, const cv::Mat &image, const Labels &labels)
{
    double scale = std::min(1., 1600. / std::max(image.cols, image.rows));
    cv::Mat img;
    if (scale < 1)
        cv::resize(image, img, {}, scale, scale, cv::INTER_AREA);
    else
        img = image.clone();
    for (auto &l : labels)
    {
        std::vector<cv::Point> pts;
        for (auto p : l.points)
            pts.emplace_back(cvRound(p.x * scale), cvRound(p.y * scale));
        auto color = cv::Scalar(70.0 + double(l.id * 31LL % 185), 220.0 - double(l.id * 43LL % 150),
                                80.0 + double(l.id * 73LL % 175));
        cv::polylines(img, pts, true, color, 2, cv::LINE_AA);
        auto p = pts[0];
        p.x = std::clamp(p.x, 0, img.cols - 1);
        p.y = std::clamp(p.y, 16, std::max(16, img.rows - 1));
        cv::putText(img, std::to_string(l.id), p, cv::FONT_HERSHEY_SIMPLEX, .65, color, 2, cv::LINE_AA);
    }
    writeImage(get(a, L"preview"), img);
    line("OBJECTS " + std::to_string(labels.size()));
    std::set<int> ids;
    for (const auto &label : labels)
        ids.insert(label.id);
    for (int id : ids)
        line("CLASS_ID " + std::to_string(id));
    return 1;
}

// One image is decoded once; its resources are freed before the next manifest entry.
// Standalone CLI mode and chunk mode share exactly the same algorithms.
static int processFile(const Args &a, int &produced)
{
    checkCancel(a);
    auto op = get(a, L"op");
    auto t = task(a);
    bool deg = flag(a, L"degrees");
    fs::path src = get(a, L"image");
    // Cropped negative samples already named *_empty are never augmented.
    // If retained, preserve the original bytes and filename as one image/label pair.
    if (op == L"augment")
    {
        auto stem = src.stem().wstring();
        std::transform(stem.begin(), stem.end(), stem.begin(), ::towlower);
        if (stem.size() >= 6 && stem.compare(stem.size() - 6, 6, L"_empty") == 0)
        {
            if (!flag(a, L"keepEmpty", true))
                return 0;
            fs::path label = get(a, L"label");
            bool missing = flag(a, L"missingEmpty");
            readLabels(label, readImageSize(src), t, deg, missing);
            auto text = fs::exists(label) ? readText(label) : std::string{};
            checkCancel(a);
            copyImagePair(src, fs::path(get(a, L"outImages")) / src.filename(),
                          fs::path(get(a, L"outLabels")) / (src.stem().wstring() + L".txt"), text);
            produced = 1;
            line("INFO retained original _empty image: " + utf8(src.filename().wstring()));
            return produced;
        }
    }
    auto img = readImage(src);
    auto labels = readLabels(get(a, L"label"), img.size(), t, deg, flag(a, L"missingEmpty"));
    if (op == L"tile")
        return tile(a, src, img, labels, t, deg, produced);
    if (op == L"augment")
        return augment(a, src, img, labels, t, deg, produced);
    if (op == L"preview")
        return preview(a, img, labels);
    throw std::runtime_error("Unknown operation");
}

static std::string singleLine(std::string s)
{
    std::replace(s.begin(), s.end(), '\r', ' ');
    std::replace(s.begin(), s.end(), '\n', ' ');
    std::replace(s.begin(), s.end(), '\t', ' ');
    return s;
}

// Manifest row: id<TAB>image<TAB>label<TAB>outImages<TAB>outLabels.
// A bounded chunk amortizes process/DLL startup but preserves per-file exception boundaries.
// FILE_BEGIN is flushed before any writes: the parent can isolate a native crash and resume
// later rows, without re-running an image whose output may already have been committed.
static int processBatch(const Args &base)
{
    auto op = get(base, L"op");
    if (op != L"tile" && op != L"augment")
        throw std::runtime_error("Manifest only supports tile/augment");
    std::ifstream f(fs::path(get(base, L"manifest")), std::ios::binary);
    if (!f)
        throw std::runtime_error("Cannot open batch manifest");
    std::string row;
    while (std::getline(f, row))
    {
        checkCancel(base);
        if (!row.empty() && row.back() == '\r')
            row.pop_back();
        std::vector<std::string> fields;
        std::istringstream ss(row);
        std::string item;
        while (std::getline(ss, item, '\t'))
            fields.push_back(item);
        if (fields.size() != 5 || fields[0].empty() || fields[0].find_first_not_of("0123456789") != std::string::npos)
            throw std::runtime_error("Invalid batch manifest record");
        const std::string id = fields[0];
        Args a = base;
        a[L"image"] = wide(fields[1]);
        a[L"label"] = wide(fields[2]);
        a[L"outImages"] = wide(fields[3]);
        a[L"outLabels"] = wide(fields[4]);
        line("FILE_BEGIN " + id);
        int produced = 0;
        try
        {
            processFile(a, produced);
            line("FILE_RESULT " + id + " OK " + std::to_string(produced));
        }
        catch (const std::exception &e)
        {
            bool cancelled = std::string(e.what()) == "CANCELLED";
            line("FILE_RESULT " + id + (cancelled ? " CANCEL " : " ERROR ") + std::to_string(produced) + " " +
                 singleLine(e.what()));
            if (cancelled)
                return 1;
        }
        catch (...)
        {
            line("FILE_RESULT " + id + " ERROR " + std::to_string(produced) + " Unknown native exception");
        }
    }
    if (!f.eof())
        throw std::runtime_error("Batch manifest read failed");
    line("BATCH_DONE");
    return 0;
}

int wmain(int argc, wchar_t **argv)
{
    try
    {
        auto a = args(argc, argv);
        waitForNativeDebugger(a);
        configureOpenCv();
        if (!get(a, L"manifest").empty())
            return processBatch(a);
        int produced = 0;
        int count = processFile(a, produced);
        line("OK " + std::to_string(count));
        return 0;
    }
    catch (const std::exception &e)
    {
        line(std::string("ERROR ") + e.what());
        return 1;
    }
    catch (...)
    {
        line("ERROR unknown native exception");
        return 2;
    }
}
