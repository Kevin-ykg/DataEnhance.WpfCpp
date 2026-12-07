#include "core.hpp"
#include <algorithm>
#include <cmath>
#include <cwctype>
#include <fstream>
#include <functional>
#include <iomanip>
#include <iostream>
#include <opencv2/core/utils/logger.hpp>
#include <set>
#include <sstream>
#include <system_error>
#include <wincodec.h>
#include <windows.h>
#include <wrl/client.h>
#pragma comment(lib, "windowscodecs.lib")
#pragma comment(lib, "ole32.lib")
namespace ds
{
std::string utf8(const std::wstring &s)
{
    if (s.empty())
        return {};
    int n = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, s.data(), (int)s.size(), nullptr, 0, nullptr, nullptr);
    if (!n)
        throw std::runtime_error("Invalid Unicode");
    std::string r(n, ' ');
    WideCharToMultiByte(CP_UTF8, 0, s.data(), (int)s.size(), r.data(), n, nullptr, nullptr);
    return r;
}
std::wstring wide(const std::string &s)
{
    if (s.empty())
        return {};
    int n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s.data(), (int)s.size(), nullptr, 0);
    if (!n)
        throw std::runtime_error("Invalid UTF-8");
    std::wstring r(n, L' ');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), r.data(), n);
    return r;
}
void line(const std::string &msg)
{
    std::cout << msg << std::endl;
}
std::string readText(const fs::path &p)
{
    std::ifstream f(p, std::ios::binary);
    if (!f)
        throw std::runtime_error("Cannot read: " + utf8(p.wstring()));
    return {std::istreambuf_iterator<char>(f), {}};
}
void writeText(const fs::path &p, const std::string &s)
{
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    if (!f || !(f.write(s.data(), s.size())))
        throw std::runtime_error("Cannot write: " + utf8(p.wstring()));
    f.close();
    if (!f)
        throw std::runtime_error("Write failed");
}
Args args(int argc, wchar_t **argv)
{
    Args a;
    for (int i = 1; i < argc; i += 2)
    {
        if (i + 1 >= argc)
            throw std::runtime_error("Expected key value pairs");
        if (!a.emplace(argv[i], argv[i + 1]).second)
            throw std::runtime_error("Duplicate parameter: " + utf8(argv[i]));
    }
    return a;
}
std::wstring get(const Args &a, const std::wstring &k, const std::wstring &def)
{
    auto i = a.find(k);
    return i == a.end() ? def : i->second;
}
double number(const Args &a, const std::wstring &k, double def, double lo, double hi)
{
    auto s = get(a, k);
    if (s.empty())
    {
        if (!std::isfinite(def) || def < lo || def > hi)
            throw std::runtime_error("Invalid default/range for parameter: " + utf8(k));
        return def;
    }
    size_t n = 0;
    double v = std::stod(s, &n);
    if (n != s.size() || !std::isfinite(v) || v < lo || v > hi)
        throw std::runtime_error("Invalid parameter: " + utf8(k));
    return v;
}
int integer(const Args &a, const std::wstring &k, int def, int lo, int hi)
{
    double v = number(a, k, def, lo, hi);
    if (std::floor(v) != v)
        throw std::runtime_error("Integer required: " + utf8(k));
    return (int)v;
}
void checkCancel(const Args &a)
{
    auto p = get(a, L"cancel");
    if (!p.empty() && fs::exists(p))
        throw std::runtime_error("CANCELLED");
}
void waitForNativeDebugger(const Args &a)
{
#ifdef _DEBUG
    wchar_t enabled[8]{};
    if (!GetEnvironmentVariableW(L"DATAENHANCE_WAIT_FOR_NATIVE_DEBUGGER", enabled, 8) || std::wstring(enabled) != L"1")
        return;

    // The worker process may finish before a developer can attach. Debug builds
    // offer an opt-in, bounded wait; the WPF log exposes the PID.
    line("DEBUG waiting for native debugger; PID " + std::to_string(GetCurrentProcessId()));
    const ULONGLONG deadline = GetTickCount64() + 120000;
    while (!IsDebuggerPresent() && GetTickCount64() < deadline)
    {
        checkCancel(a);
        Sleep(100);
    }
    if (IsDebuggerPresent())
        DebugBreak();
    else
        line("WARN debugger attach wait timed out; continuing");
#else
    (void)a;
#endif
}

bool flag(const Args &a, const std::wstring &k, bool def)
{
    auto s = get(a, k);
    if (s.empty())
        return def;
    if (s != L"0" && s != L"1")
        throw std::runtime_error("Boolean parameter must be 0 or 1: " + utf8(k));
    return s == L"1";
}
Task task(const Args &a)
{
    auto s = get(a, L"task", L"Det");
    if (s == L"Det")
        return Task::Det;
    if (s == L"Seg")
        return Task::Seg;
    if (s == L"Obb")
        return Task::Obb;
    throw std::runtime_error("Invalid task");
}
// Read compressed bytes with a filesystem path first: cv::imread on Windows may not handle Unicode paths.
void configureOpenCv()
{
    // The application uses bounded outer process parallelism. Avoid optional
    // backend probing and nested pools; retain real OpenCV warnings/errors.
    _putenv_s("OPENCV_PARALLEL_PRIORITY_ONETBB", "0");
    _putenv_s("OPENCV_PARALLEL_PRIORITY_TBB", "0");
    _putenv_s("OPENCV_PARALLEL_PRIORITY_OPENMP", "0");
    cv::utils::logging::setLogLevel(cv::utils::logging::LOG_LEVEL_WARNING);
    cv::setNumThreads(1);
}
cv::Mat readImage(const fs::path &p)
{
    auto size = fs::file_size(p);
    if (size == 0 || size > 1024ull * 1024 * 1024)
        throw std::runtime_error("Invalid/oversized image file");
    std::vector<unsigned char> bytes((size_t)size);
    std::ifstream f(p, std::ios::binary);
    if (!f.read((char *)bytes.data(), bytes.size()))
        throw std::runtime_error("Image read failed");
    auto img = cv::imdecode(bytes, cv::IMREAD_COLOR | cv::IMREAD_IGNORE_ORIENTATION);
    if (img.empty())
        throw std::runtime_error("Invalid image");
    return img;
}

// Windows Imaging Component metadata is far cheaper than decoding RGB pixels.
// COM and the decoder factory are initialized once, then each frame is released.
cv::Size readImageSize(const fs::path &p)
{
    using Microsoft::WRL::ComPtr;
    struct Reader
    {
        bool uninit = false;
        ComPtr<IWICImagingFactory> factory;
        Reader()
        {
            HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            uninit = SUCCEEDED(hr);
            if (uninit || hr == RPC_E_CHANGED_MODE)
                CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory));
        }
        ~Reader()
        {
            factory.Reset();
            if (uninit)
                CoUninitialize();
        }
    };
    thread_local Reader reader;
    auto bytes = fs::file_size(p);
    if (bytes == 0 || bytes > 1024ull * 1024 * 1024)
        throw std::runtime_error("Invalid/oversized image file");
    if (reader.factory)
    {
        ComPtr<IWICBitmapDecoder> decoder;
        ComPtr<IWICBitmapFrameDecode> frame;
        UINT w = 0, h = 0;
        if (SUCCEEDED(reader.factory->CreateDecoderFromFilename(p.c_str(), nullptr, GENERIC_READ,
                                                                WICDecodeMetadataCacheOnDemand, &decoder)) &&
            SUCCEEDED(decoder->GetFrame(0, &frame)) && SUCCEEDED(frame->GetSize(&w, &h)) && w > 0 && h > 0 &&
            w <= INT_MAX && h <= INT_MAX)
            return {static_cast<int>(w), static_cast<int>(h)};
    }
    // Unsupported or invalid headers go through the existing decoder/error path.
    return readImage(p).size();
}

bool isJpeg(const fs::path &p)
{
    std::ifstream f(p, std::ios::binary);
    unsigned char magic[2]{};
    return bool(f.read(reinterpret_cast<char *>(magic), 2)) && magic[0] == 0xff && magic[1] == 0xd8;
}
void writeImage(const fs::path &p, const cv::Mat &image)
{
    std::vector<uchar> b;
    auto ext = p.extension().string();
    if (!cv::imencode(ext, image, b,
                      ext == ".jpg" || ext == ".jpeg" ? std::vector<int>{cv::IMWRITE_JPEG_QUALITY, 95}
                                                      : std::vector<int>{}))
        throw std::runtime_error("Image encode failed");
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    if (!f.write((char *)b.data(), b.size()))
        throw std::runtime_error("Image write failed");
    f.close();
    if (!f)
        throw std::runtime_error("Image flush failed");
}
Poly corners(float x1, float y1, float x2, float y2)
{
    return {{x1, y1}, {x2, y1}, {x2, y2}, {x1, y2}};
}
Poly rectPoints(const cv::RotatedRect &r)
{
    Poly p(4);
    r.points(p.data());
    return p;
}
static cv::Rect2f bounds(const Poly &p)
{
    float x = p[0].x, y = p[0].y, X = x, Y = y;
    for (auto q : p)
    {
        x = std::min(x, q.x);
        y = std::min(y, q.y);
        X = std::max(X, q.x);
        Y = std::max(Y, q.y);
    }
    return {x, y, X - x, Y - y};
}
static double area(const Poly &p)
{
    return p.size() < 3 ? 0 : std::abs(cv::contourArea(p));
}
Labels readLabels(const fs::path &p, cv::Size sz, Task t, bool degrees, bool missing)
{
    if (!fs::exists(p))
    {
        if (missing)
        {
            line("WARN missing label (treated as empty): " + utf8(p.filename().wstring()));
            return {};
        }
        throw std::runtime_error("Missing label: " + utf8(p.filename().wstring()));
    }
    if (fs::file_size(p) > 64ull * 1024 * 1024)
        throw std::runtime_error("Label too large");
    auto text = readText(p);
    if (text.rfind("\xef\xbb\xbf", 0) == 0)
        text.erase(0, 3);
    std::istringstream in(text);
    in.imbue(std::locale::classic());
    std::string row;
    Labels out;
    int n = 0;
    while (std::getline(in, row))
    {
        ++n;
        std::istringstream s(row);
        s.imbue(std::locale::classic());
        s >> std::ws;
        if (s.eof())
            continue;
        double id;
        std::vector<double> v;
        double z;
        auto fail = [&]() { throw std::runtime_error("Invalid annotation at line " + std::to_string(n)); };
        if (!(s >> id) || !std::isfinite(id) || id < 0 || id > 2147483647 || id != std::floor(id))
            fail();
        while (s >> z)
        {
            if (!std::isfinite(z) || std::abs(z) > 100000)
                fail();
            v.push_back(z);
        }
        if (!s.eof())
            fail();
        Poly pts;
        float w = (float)sz.width, h = (float)sz.height;
        if (t == Task::Det && v.size() == 4)
        {
            if (v[2] <= 0 || v[3] <= 0)
                fail();
            pts = corners(float((v[0] - v[2] / 2) * w), float((v[1] - v[3] / 2) * h), float((v[0] + v[2] / 2) * w),
                          float((v[1] + v[3] / 2) * h));
        }
        else if (t == Task::Obb && v.size() == 5)
        {
            if (v[2] <= 0 || v[3] <= 0)
                fail();
            pts = rectPoints(cv::RotatedRect({float(v[0] * w), float(v[1] * h)}, {float(v[2] * w), float(v[3] * h)},
                                             float(v[4] * (degrees ? 1 : 180 / CV_PI))));
        }
        else if ((t == Task::Obb && v.size() == 8) || (t == Task::Seg && v.size() >= 6 && v.size() % 2 == 0))
        {
            for (size_t i = 0; i < v.size(); i += 2)
                pts.emplace_back(float(v[i] * w), float(v[i + 1] * h));
        }
        else
            fail();
        if (t == Task::Obb)
        {
            Poly hull;
            cv::convexHull(pts, hull);
            if (hull.size() != 4)
                fail();
            pts = std::move(hull);
        }
        if (area(pts) <= 1e-6)
            fail();
        out.push_back({(int)id, std::move(pts)});
    }
    return out;
}
// Sutherland-Hodgman intersection with the four rectangle edges. Snap intersections to boundaries.
static Poly clipPoly(Poly p, cv::Rect2f r)
{
    for (int edge = 0; edge < 4; edge++)
    {
        Poly next;
        if (p.empty())
            break;
        auto val = [&](cv::Point2f q) {
            switch (edge)
            {
            case 0:
                return q.x - r.x;
            case 1:
                return r.x + r.width - q.x;
            case 2:
                return q.y - r.y;
            default:
                return r.y + r.height - q.y;
            }
        };
        auto a = p.back();
        float da = val(a);
        for (auto b : p)
        {
            float db = val(b);
            if ((da >= 0) != (db >= 0))
            {
                float f = da / (da - db);
                auto point = a + (b - a) * f;
                // Snap the clipped coordinate exactly to its boundary so
                // disconnected polygon edge cancellation is stable at large image sizes.
                switch (edge)
                {
                case 0:
                    point.x = r.x;
                    break;
                case 1:
                    point.x = r.x + r.width;
                    break;
                case 2:
                    point.y = r.y;
                    break;
                default:
                    point.y = r.y + r.height;
                    break;
                }
                next.push_back(point);
            }
            if (db >= 0)
                next.push_back(b);
            a = b;
            da = db;
        }
        p = std::move(next);
    }
    return p;
}
// Sutherland-Hodgman represents disconnected intersections as a closed walk
// with opposite edges along the clipping border. Split those edges at all
// border vertices, cancel reverse edges, and extract the remaining cycles.
static std::vector<Poly> splitClippedWalk(const Poly &p, cv::Rect2f r)
{
    if (p.size() < 3)
        return {};
    if (cv::isContourConvex(p))
        return {p};
    constexpr double precision = 10000.;
    using Key = std::pair<long long, long long>;
    auto key = [&](cv::Point2f q) -> Key { return {std::llround(q.x * precision), std::llround(q.y * precision)}; };
    auto k0 = key(r.tl()), k1 = key(r.br());
    std::map<Key, int> index;
    Poly points;
    std::vector<int> walk;
    auto node = [&](cv::Point2f q) {
        Key k = key(q);
        auto [it, inserted] = index.emplace(k, (int)points.size());
        if (inserted)
            points.push_back(q);
        return it->second;
    };
    for (auto q : p)
    {
        int i = node(q);
        if (walk.empty() || walk.back() != i)
            walk.push_back(i);
    }
    if (walk.size() > 1 && walk.front() == walk.back())
        walk.pop_back();
    if (walk.size() < 3)
        return {};
    std::vector<std::pair<long long, int>> borders[4];
    for (size_t i = 0; i < points.size(); i++)
    {
        auto k = key(points[i]);
        if (k.first == k0.first)
            borders[0].push_back({k.second, (int)i});
        if (k.first == k1.first)
            borders[1].push_back({k.second, (int)i});
        if (k.second == k0.second)
            borders[2].push_back({k.first, (int)i});
        if (k.second == k1.second)
            borders[3].push_back({k.first, (int)i});
    }
    for (auto &b : borders)
        std::sort(b.begin(), b.end());
    std::map<std::pair<int, int>, int> edges;
    auto add = [&](int a, int b) {
        if (a == b)
            return;
        auto reverse = edges.find({b, a});
        if (reverse != edges.end() && reverse->second)
        {
            if (--reverse->second == 0)
                edges.erase(reverse);
        }
        else
            edges[{a, b}]++;
    };
    for (size_t i = 0; i < walk.size(); i++)
    {
        int a = walk[i], b = walk[(i + 1) % walk.size()];
        auto A = key(points[a]), B = key(points[b]);
        int side = -1;
        if (A.first == B.first && A.first == k0.first)
            side = 0;
        else if (A.first == B.first && A.first == k1.first)
            side = 1;
        else if (A.second == B.second && A.second == k0.second)
            side = 2;
        else if (A.second == B.second && A.second == k1.second)
            side = 3;
        if (side < 0)
        {
            add(a, b);
            continue;
        }
        auto ca = side < 2 ? A.second : A.first, cb = side < 2 ? B.second : B.first;
        auto &list = borders[side];
        auto from = std::upper_bound(list.begin(), list.end(), std::make_pair(std::min(ca, cb), INT_MAX));
        auto to = std::lower_bound(list.begin(), list.end(), std::make_pair(std::max(ca, cb), INT_MIN));
        std::vector<int> middle;
        for (auto it = from; it != to; ++it)
            middle.push_back(it->second);
        if (ca > cb)
            std::reverse(middle.begin(), middle.end());
        int prev = a;
        for (int v : middle)
        {
            add(prev, v);
            prev = v;
        }
        add(prev, b);
    }
    std::vector<std::vector<int>> outgoing(points.size());
    for (auto &e : edges)
        for (int n = 0; n < e.second; n++)
            outgoing[e.first.first].push_back(e.first.second);
    std::vector<Poly> result;
    std::vector<int> position(points.size(), -1);
    for (size_t i = 0; i < outgoing.size(); i++)
    {
        while (!outgoing[i].empty())
        {
            std::vector<int> path{(int)i};
            position[i] = 0;
            while (!path.empty())
            {
                int current = path.back();
                if (outgoing[current].empty())
                {
                    if (path.size() != 1)
                        throw std::runtime_error("Cannot resolve clipped polygon topology");
                    position[current] = -1;
                    break;
                }
                int next = outgoing[current].back();
                outgoing[current].pop_back();
                if (position[next] >= 0)
                {
                    int begin = position[next];
                    Poly cycle;
                    for (size_t j = (size_t)begin; j < path.size(); j++)
                    {
                        cycle.push_back(points[path[j]]);
                        if (j > (size_t)begin)
                            position[path[j]] = -1;
                    }
                    path.resize((size_t)begin + 1);
                    if (area(cycle) > 1e-5)
                        result.push_back(std::move(cycle));
                }
                else
                {
                    position[next] = (int)path.size();
                    path.push_back(next);
                }
            }
        }
    }
    double sum = 0;
    for (auto &q : result)
        sum += area(q);
    if (std::abs(sum - area(p)) > std::max(1e-3, area(p) * 1e-5))
        throw std::runtime_error("Clipped polygon topology/area mismatch");
    return result;
}
Labels clipped(const Labels &labels, Task t, cv::Rect2f r, double minArea, bool partial)
{
    Labels out;
    for (auto &l : labels)
    {
        auto b = bounds(l.points);
        if ((b & r).area() <= 0)
            continue;
        bool inside = b.x >= r.x && b.y >= r.y && b.br().x <= r.br().x && b.br().y <= r.br().y;
        if (!partial && !inside)
            continue;
        auto p = inside ? l.points : clipPoly(l.points, r);
        if (area(p) < 1e-5)
            continue;
        std::vector<Poly> parts =
            (t == Task::Seg && !inside) ? splitClippedWalk(p, r) : std::vector<Poly>{std::move(p)};
        for (auto &component : parts)
        {
            if (area(component) < std::max(1e-5, minArea))
                continue;
            for (auto &q : component)
            {
                q.x -= r.x;
                q.y -= r.y;
            }
            if (t == Task::Det)
            {
                auto a = bounds(component);
                component = corners(a.x, a.y, a.br().x, a.br().y);
            }
            if (t == Task::Obb)
            {
                auto rr = cv::minAreaRect(component);
                rr.center.x = std::clamp(rr.center.x, 0.f, r.width);
                rr.center.y = std::clamp(rr.center.y, 0.f, r.height);
                component = rectPoints(rr);
                // Preserve orthogonality instead of clamping each corner separately.
                float factor = 1;
                for (auto q : component)
                {
                    auto d = q - rr.center;
                    if (d.x > 0)
                        factor = std::min(factor, (r.width - rr.center.x) / d.x);
                    if (d.x < 0)
                        factor = std::min(factor, -rr.center.x / d.x);
                    if (d.y > 0)
                        factor = std::min(factor, (r.height - rr.center.y) / d.y);
                    if (d.y < 0)
                        factor = std::min(factor, -rr.center.y / d.y);
                }
                rr.size.width *= std::max(0.f, factor);
                rr.size.height *= std::max(0.f, factor);
                component = rectPoints(rr);
            }
            if (area(component) >= std::max(1e-5, minArea))
                out.push_back({l.id, std::move(component)});
        }
    }
    return out;
}
// The image dimensions here are the OUTPUT dimensions, including any tile padding.
std::string labelText(const Labels &labels, cv::Size sz, Task t, bool angleFormat, bool degrees)
{
    std::ostringstream s;
    s.imbue(std::locale::classic());
    s << std::fixed << std::setprecision(8);
    for (auto &l : labels)
    {
        if (l.points.size() < 3)
            continue;
        s << l.id;
        auto write = [&](double x, double y) {
            s << " " << std::clamp(x / sz.width, 0., 1.) << " " << std::clamp(y / sz.height, 0., 1.);
        };
        if (t == Task::Det)
        {
            auto b = bounds(l.points);
            write(b.x + b.width / 2, b.y + b.height / 2);
            write(b.width, b.height);
        }
        else if (t == Task::Obb && angleFormat)
        {
            auto r = cv::minAreaRect(l.points);
            write(r.center.x, r.center.y);
            write(r.size.width, r.size.height);
            s << " " << r.angle * (degrees ? 1. : CV_PI / 180.);
        }
        else
            for (auto q : l.points)
                write(q.x, q.y);
        s << "\n";
    }
    return s.str();
}
fs::path uniqueTemporaryPath(const fs::path &destination)
{
    GUID id{};
    wchar_t token[40]{};
    if (FAILED(CoCreateGuid(&id)) || !StringFromGUID2(id, token, 40))
        throw std::runtime_error("Cannot generate temporary file name");
    return destination.parent_path() /
           (destination.stem().wstring() + L".partial-" + token + destination.extension().wstring());
}
static void commitPair(const fs::path &image, const fs::path &label, const std::string &text,
                       const std::function<void(const fs::path &)> &write)
{
    if (fs::exists(image) || fs::exists(label))
        throw std::runtime_error("Output already exists: " + utf8(image.filename().wstring()));
    auto ti = uniqueTemporaryPath(image), tl = uniqueTemporaryPath(label);
    bool moved = false;
    try
    {
        write(ti);
        writeText(tl, text);
        fs::rename(ti, image);
        moved = true;
        fs::rename(tl, label);
    }
    catch (...)
    {
        std::error_code ec;
        fs::remove(ti, ec);
        fs::remove(tl, ec);
        if (moved)
            fs::remove(image, ec);
        throw;
    }
}

void savePair(const fs::path &image, const fs::path &label, const cv::Mat &img, const std::string &text)
{
    commitPair(image, label, text, [&](const fs::path &tmp) { writeImage(tmp, img); });
}

// Preserve the original JPEG bitstream instead of wasting time and quality on re-encoding.
void copyImagePair(const fs::path &source, const fs::path &image, const fs::path &label, const std::string &text)
{
    commitPair(image, label, text, [&](const fs::path &tmp) {
        if (!fs::copy_file(source, tmp, fs::copy_options::overwrite_existing))
            throw std::runtime_error("Image copy failed");
    });
}
std::vector<fs::path> images(const fs::path &dir)
{
    std::vector<fs::path> out;
    for (auto &e : fs::directory_iterator(dir))
    {
        if (!e.is_regular_file())
            continue;
        auto x = e.path().extension().wstring();
        std::transform(x.begin(), x.end(), x.begin(), ::towlower);
        if (x == L".jpg" || x == L".jpeg" || x == L".png" || x == L".bmp" || x == L".tif" || x == L".tiff")
            out.push_back(e.path());
    }
    std::sort(out.begin(), out.end());
    return out;
}
} // namespace ds
