#pragma once
#include <filesystem>
#include <map>
#include <optional>
// MSVC v145 对 OpenCV 4.12.0 头文件中省略 template 消歧符的写法发出 C4864。
// 仅在包含第三方头文件期间屏蔽此告警，自研代码仍使用 /W4。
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
// 内部几何统一为像素边界坐标，X 为列、Y 为行。各任务先用有序顶点表示，写出时再分格式转换。
using Poly = std::vector<cv::Point2f>;
// 每个对象包含类别 ID 和有序轮廓，Det 与 Obb 均使用四个顶点。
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
std::optional<std::string> readBoundedText(const fs::path &p, size_t maxBytes, const char *oversized);
void writeText(const fs::path &p, const std::string &s);
fs::path uniqueTemporaryPath(const fs::path &destination);
Args args(int argc, wchar_t **argv);
std::wstring get(const Args &a, const std::wstring &k, const std::wstring &def = L"");
double number(const Args &a, const std::wstring &k, double def, double lo, double hi);
int integer(const Args &a, const std::wstring &k, int def, int lo, int hi);
bool flag(const Args &a, const std::wstring &k, bool def = false);
Task task(const Args &a);
// 先读压缩字节再解码以支持 Unicode 路径。cv::Mat 管理解码后的像素缓冲区。
cv::Mat readImage(const fs::path &p, std::string *sourceSha256 = nullptr);
std::string imageSha256(const fs::path &p);
// 快速转换时优先读图像头中的尺寸，读取失败时回退到完整解码。
cv::Size readImageSize(const fs::path &p);
void configureOpenCv();
void writeImage(const fs::path &p, const cv::Mat &image);
// 从归一化 YOLO 文本还原像素几何，校验类别、字段数、有限坐标及轮廓。
Labels readLabels(const fs::path &p, cv::Size sz, Task t, bool degrees, bool missing = false);
// 按输出尺寸归一化，固定以点号作为小数分隔符。
std::string labelText(const Labels &labels, cv::Size sz, Task t, bool angleFormat, bool degrees);
Poly corners(float x1, float y1, float x2, float y2);
Poly rectPoints(const cv::RotatedRect &r);
// 对象与裁切框求交后移到局部原点，按交集像素面积过滤。
Labels clipped(const Labels &labels, Task t, cv::Rect2f rect, double minArea, bool partial = true);
// 将图像和标签作为配对提交，普通写入失败时回收本次配对产物。
void savePair(const fs::path &image, const fs::path &label, const cv::Mat &img, const std::string &text,
              const std::string &origin = {});
void copyImagePair(const fs::path &source, const fs::path &image, const fs::path &label, const std::string &text,
                   const std::string &origin = {});
bool isJpeg(const fs::path &p);
std::vector<fs::path> images(const fs::path &dir);
void line(const std::string &msg);
void checkCancel(const Args &a);
// 仅 Debug 版本读取环境变量并提供有界的调试器附加窗口。
void waitForNativeDebugger(const Args &a);
} // namespace ds

