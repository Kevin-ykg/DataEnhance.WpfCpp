#pragma once
#include <filesystem>
#include <map>
// OpenCV 4.12.0 mat.inl.hpp uses a dependent conversion operator without the
// explicit template disambiguator. MSVC v145 warns with C4864, but accepts it.
// Limit suppression to the third-party include; keep /W4 for our own code.
#if defined(_MSC_VER)
#pragma warning(push)
#pragma warning(disable : 4864)
#endif
#include <opencv2/opencv.hpp>
#if defined(_MSC_VER)
#pragma warning(pop)
#endif
#include <string>
#include <vector>
namespace ds
{
namespace fs = std::filesystem;
// Canonical geometry: image boundary coordinates in pixels, X=column, Y=row.
// Each task is represented internally by a polygon; output materializes its required format.
using Poly = std::vector<cv::Point2f>;
// One object: class ID and ordered contour (Det/Obb use four corners).
struct Label
{
    int id;
    Poly points;
};
using Labels = std::vector<Label>;
using Args = std::map<std::wstring, std::wstring>;
enum class Task
{
    Det,
    Seg,
    Obb
};
std::string utf8(const std::wstring &s);
std::wstring wide(const std::string &s);
std::string readText(const fs::path &p);
void writeText(const fs::path &p, const std::string &s);
fs::path uniqueTemporaryPath(const fs::path &destination);
Args args(int argc, wchar_t **argv);
std::wstring get(const Args &a, const std::wstring &k, const std::wstring &def = L"");
double number(const Args &a, const std::wstring &k, double def, double lo, double hi);
int integer(const Args &a, const std::wstring &k, int def, int lo, int hi);
bool flag(const Args &a, const std::wstring &k, bool def = false);
Task task(const Args &a);
// Unicode-safe image encoding/decoding. RAII containers own all buffers.
cv::Mat readImage(const fs::path &p);
// Header-only dimensions for optional fast format conversion; full decode is the fallback.
cv::Size readImageSize(const fs::path &p);
void configureOpenCv();
void writeImage(const fs::path &p, const cv::Mat &image);
// Read normalized YOLO rows and validate class IDs, arity, finite coordinates and geometry.
Labels readLabels(const fs::path &p, cv::Size sz, Task t, bool degrees, bool missing = false);
// Serialize normalized coordinates using the locale-independent protocol.
std::string labelText(const Labels &labels, cv::Size sz, Task t, bool angleFormat, bool degrees);
Poly corners(float x1, float y1, float x2, float y2);
Poly rectPoints(const cv::RotatedRect &r);
// Intersect each object with a rectangle, translate to its local origin and filter by pixel area.
Labels clipped(const Labels &labels, Task t, cv::Rect2f rect, double minArea, bool partial = true);
// Commit image and label as a pair; rollback the current pair on ordinary write errors.
void savePair(const fs::path &image, const fs::path &label, const cv::Mat &img, const std::string &text);
void copyImagePair(const fs::path &source, const fs::path &image, const fs::path &label, const std::string &text);
bool isJpeg(const fs::path &p);
std::vector<fs::path> images(const fs::path &dir);
void line(const std::string &msg);
void checkCancel(const Args &a);
// Debug-only attach window. Release builds ignore the opt-in environment variable.
void waitForNativeDebugger(const Args &a);
} // namespace ds

