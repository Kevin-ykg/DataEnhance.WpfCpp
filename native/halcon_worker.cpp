#include "core.hpp"
#include <HalconCpp.h>
#include <windows.h>
#include <algorithm>
#include <iostream>
#include <set>
using namespace ds;
using namespace HalconCpp;
static HTuple dict(const HTuple &h, const char *key)
{
    HTuple v;
    GetDictTuple(h, key, &v);
    return v;
}
static std::string hs(const HString &s)
{
    return utf8(s.TextW());
}
static std::wstring ws(const HTuple &h)
{
    return h[0].S().TextW();
}
static void set(const HTuple &h, const char *k, const HTuple &v)
{
    SetDictTuple(h, k, v);
}
static void length(const HTuple &x, Hlong n)
{
    if (x.Length() != n)
        throw std::runtime_error("HALCON coordinate/class count mismatch");
}
static std::string quote(std::string s)
{
    std::string o = "\"";
    for (unsigned char c : s)
    {
        switch (c)
        {
        case '"':
            o += "\\\"";
            break;
        case '\\':
            o += "\\\\";
            break;
        case '\n':
            o += "\\n";
            break;
        case '\r':
            o += "\\r";
            break;
        case '\t':
            o += "\\t";
            break;
        default:
            if (c < 32)
            {
                char b[8];
                sprintf_s(b, "\\u%04x", c);
                o += b;
            }
            else
                o += (char)c;
        }
    }
    return o + "\"";
}
static std::string classes(const HTuple &ids, const HTuple &names)
{
    length(names, ids.Length());
    std::string a = "{\"class_ids\":[", b = "\"class_names\":[";
    for (Hlong i = 0; i < ids.Length(); i++)
    {
        if (i)
        {
            a += ",";
            b += ",";
        }
        a += std::to_string(ids[i].I());
        b += quote(hs(names[i].S()));
    }
    return a + "]," + b + "]}\n";
}
// 将 HALCON 的行列坐标、rectangle2 和掩码转为统一的 X/Y 像素轮廓。
static Labels fromDict(const HTuple &sample, Task t)
{
    Labels out;
    auto ids = dict(sample, "bbox_label_id");
    auto n = ids.Length();
    if (!n)
        return out;
    if (t == Task::Seg)
    {
        HObject masks;
        GetDictObject(&masks, sample, "mask");
        HTuple count;
        CountObj(masks, &count);
        if (count.I() != n)
            throw std::runtime_error("Mask/class count mismatch");
        for (Hlong i = 0; i < n; i++)
        {
            HObject mask, contours;
            SelectObj(masks, &mask, i + 1);
            GenContourRegionXld(mask, &contours, "border");
            HTuple c;
            CountObj(contours, &c);
            std::vector<Poly> polygons;

            for (Hlong j = 1; j <= c.I(); j++)
            {
                HObject one;
                HTuple r, col;
                SelectObj(contours, &one, j);
                GetContourXld(one, &r, &col);
                Poly p;
                for (Hlong k = 0; k < r.Length(); k++)
                    p.emplace_back((float)col[k].D(), (float)r[k].D());
                if (p.size() > 1 && cv::norm(p.front() - p.back()) < 1e-5)
                    p.pop_back();
                if (p.size() >= 3 && std::abs(cv::contourArea(p)) > 1e-5)
                    polygons.push_back(std::move(p));
            }
            if (polygons.empty())
                throw std::runtime_error("Empty/degenerate mask");
            // YOLO 多边形只写外轮廓。各独立连通域分别输出，孔洞不作为独立对象写入。
            std::sort(polygons.begin(), polygons.end(), [](const Poly &a, const Poly &b) {
                return std::abs(cv::contourArea(a)) > std::abs(cv::contourArea(b));
            });
            size_t before = out.size();
            bool hole = false;
            for (size_t j = 0; j < polygons.size(); ++j)
            {
                bool nested = false;
                for (size_t k = 0; k < j; ++k)
                {
                    if (cv::pointPolygonTest(polygons[k], polygons[j].front(), false) > 0)
                    {
                        nested = true;
                        break;
                    }
                }
                if (nested)
                {
                    hole = true;
                    continue;
                }
                out.push_back({(int)ids[i].I(), polygons[j]});
            }
            if (hole)
                line("WARN mask contains holes: YOLO polygon cannot preserve holes");
            if (out.size() - before > 1)
                line("WARN disconnected mask exported as separate polygons sharing class");
        }
    }
    else if (t == Task::Det)
    {
        auto r1 = dict(sample, "bbox_row1"), c1 = dict(sample, "bbox_col1"), r2 = dict(sample, "bbox_row2"),
             c2 = dict(sample, "bbox_col2");
        for (auto *a : {&r1, &c1, &r2, &c2})
            length(*a, n);
        for (Hlong i = 0; i < n; i++)
            out.push_back(
                {(int)ids[i].I(), corners((float)c1[i].D(), (float)r1[i].D(), (float)c2[i].D(), (float)r2[i].D())});
    }
    else
    {
        auto r = dict(sample, "bbox_row"), c = dict(sample, "bbox_col"), l1 = dict(sample, "bbox_length1"),
             l2 = dict(sample, "bbox_length2"), a = dict(sample, "bbox_phi");
        for (auto *v : {&r, &c, &l1, &l2, &a})
            length(*v, n);
        for (Hlong i = 0; i < n; i++)
        {
            auto rr =
                cv::RotatedRect({(float)c[i].D(), (float)r[i].D()}, {(float)(2 * l1[i].D()), (float)(2 * l2[i].D())},
                                (float)(-a[i].D() * 180 / CV_PI));
            out.push_back({(int)ids[i].I(), rectPoints(rr)});
        }
    }
    return out;
}
static void progress(Hlong i, Hlong n)
{
    line("PROGRESS " + std::to_string(i) + " " + std::to_string(n));
}
static bool hasKey(const HTuple &sample, const char *key)
{
    HTuple exists;
    GetDictParam(sample, "key_exists", key, &exists);
    return exists.Length() && exists[0].I() != 0;
}
static const char *taskName(Task t)
{
    return t == Task::Det ? "Det" : t == Task::Seg ? "Seg" : "Obb";
}
// HALCON 分割样本可同时带有 rectangle1 和掩码。在写出配对前预检任务类型。
static bool checkSampleTypes(const Args &a, const HTuple &samples, Task selected)
{
    for (Hlong i = 0; i < samples.Length(); ++i)
    {
        checkCancel(a);
        HTuple sample = samples[i];
        try
        {
            if (!hasKey(sample, "bbox_label_id") || !dict(sample, "bbox_label_id").Length())
                continue;
            const bool mask = hasKey(sample, "mask");
            const bool obb = hasKey(sample, "bbox_row") && hasKey(sample, "bbox_col") &&
                             hasKey(sample, "bbox_length1") && hasKey(sample, "bbox_length2") &&
                             hasKey(sample, "bbox_phi");
            const bool det = hasKey(sample, "bbox_row1") && hasKey(sample, "bbox_col1") &&
                             hasKey(sample, "bbox_row2") && hasKey(sample, "bbox_col2");
            if (!mask && !obb && !det)
                continue; // 字段缺失交由逐样本校验报告。
            Task actual = mask ? Task::Seg : obb ? Task::Obb : Task::Det;
            if (actual != selected)
            {
                line(std::string("TASK_MISMATCH ") + taskName(selected) + " " + taskName(actual) +
                     " HALCON sample " + std::to_string(i + 1));
                return false;
            }
        }
        catch (const HException &)
        {
            // 损坏样本由单样本的异常边界处理。
        }
    }
    return true;
}
// 字典只读取一次，逐样本处理并提交对应的图像和标签。
static int exportYolo(const Args &a, Task t)
{
    fs::path src = get(a, L"hdict"), dest = get(a, L"output");
    HTuple h;
    ReadDict(src.c_str(), HTuple(), HTuple(), &h);
    auto ids = dict(h, "class_ids"), names = dict(h, "class_names"), samples = dict(h, "samples");
    fs::path dir = ws(dict(h, "image_dir"));
    if (dir.is_relative())
        dir = src.parent_path() / dir;
    if (!get(a, L"imageOverride").empty())
        dir = get(a, L"imageOverride");
    if (!checkSampleTypes(a, samples, t))
        return 1;
    fs::create_directories(dest / "images");
    fs::create_directories(dest / "labels");
    auto classPath = dest / "class_info.json";
    auto info = classes(ids, names);
    if (fs::exists(classPath))
    {
        if (readText(classPath) != info)
            throw std::runtime_error("class_info.json exists with different content");
    }
    else
        writeText(classPath, info);
    Hlong good = 0, bad = 0;
    for (Hlong i = 0; i < samples.Length(); i++)
    {
        checkCancel(a);
        std::string name = "sample " + std::to_string(i + 1);
        try
        {
            HTuple sample = samples[i];
            fs::path file = ws(dict(sample, "image_file_name"));
            name = utf8(file.wstring());
            auto image = readImage(dir / file);
            auto l = clipped(fromDict(sample, t), t, {0, 0, float(image.cols), float(image.rows)}, 0);
            auto stem = file.stem().wstring();
            auto outImage = dest / "images" / (stem + L".jpg");
            auto outLabel = dest / "labels" / (stem + L".txt");
            auto text = labelText(l, image.size(), t, flag(a, L"angleOutput"), flag(a, L"degrees"));
            // 保留完整解码校验，JPEG 输出时直接复制压缩数据。
            if (isJpeg(dir / file))
                copyImagePair(dir / file, outImage, outLabel, text);
            else
                savePair(outImage, outLabel, image, text);
            good++;
            line("FILE_OK " + name);
        }
        catch (const HException &e)
        {
            bad++;
            line("FILE_ERROR " + name + ": " + hs(e.ErrorMessage()));
        }
        catch (const std::exception &e)
        {
            bad++;
            line("FILE_ERROR " + name + ": " + e.what());
        }
        progress(i + 1, samples.Length());
    }
    line("SUMMARY " + std::to_string(good) + " " + std::to_string(bad));
    return good || !bad ? 0 : 1;
}
// 为单个 DL 样本生成类别与几何元组，元组索引逐对象对齐，HALCON 句柄按作用域释放。
static HTuple sampleDict(const fs::path &image, const Labels &labels, Task t, Hlong id)
{
    HTuple h;
    CreateDict(&h);
    set(h, "image_id", id);
    set(h, "image_file_name", image.filename().c_str());
    HTuple ids, r1, c1, r2, c2, r, c, l1, l2, phi;
    HObject masks;
    GenEmptyObj(&masks);
    for (auto &l : labels)
    {
        ids.Append(l.id);
        if (t == Task::Obb)
        {
            auto box = cv::minAreaRect(l.points);
            double angle = -box.angle * CV_PI / 180., L1 = box.size.width / 2., L2 = box.size.height / 2.;
            if (L1 < L2)
            {
                std::swap(L1, L2);
                angle -= CV_PI / 2;
            }
            while (angle <= -CV_PI / 2)
                angle += CV_PI;
            while (angle > CV_PI / 2)
                angle -= CV_PI;
            r.Append((double)box.center.y);
            c.Append((double)box.center.x);
            l1.Append(L1);
            l2.Append(L2);
            phi.Append(angle);
        }
        else if (t == Task::Seg)
        {
            HTuple rows, cols;
            for (auto p : l.points)
            {
                rows.Append((double)p.y);
                cols.Append((double)p.x);
            }
            HObject region;
            GenRegionPolygonFilled(&region, rows, cols);
            HObject concat;
            ConcatObj(masks, region, &concat);
            masks = std::move(concat);
            HTuple A, B, C, D;
            SmallestRectangle1(region, &A, &B, &C, &D);
            r1.Append(A);
            c1.Append(B);
            r2.Append(C);
            c2.Append(D);
        }
        else
        {
            float x = l.points[0].x, y = l.points[0].y, X = x, Y = y;
            for (auto p : l.points)
            {
                x = std::min(x, p.x);
                y = std::min(y, p.y);
                X = std::max(X, p.x);
                Y = std::max(Y, p.y);
            }
            r1.Append((double)y);
            c1.Append((double)x);
            r2.Append((double)Y);
            c2.Append((double)X);
        }
    }
    set(h, "bbox_label_id", ids);
    if (t == Task::Obb)
    {
        set(h, "bbox_row", r);
        set(h, "bbox_col", c);
        set(h, "bbox_length1", l1);
        set(h, "bbox_length2", l2);
        set(h, "bbox_phi", phi);
    }
    else
    {
        set(h, "bbox_row1", r1);
        set(h, "bbox_col1", c1);
        set(h, "bbox_row2", r2);
        set(h, "bbox_col2", c2);
        if (t == Task::Seg)
            SetDictObject(masks, h, "mask");
    }
    return h;
}
// 元数据句柄保留到字典落盘，完整图像的解码缓冲区逐样本释放。
static int importYolo(const Args &a, Task t)
{
    fs::path dir = get(a, L"images"), labels = get(a, L"labels"), dest = get(a, L"output"), ci = get(a, L"classes");
    if (fs::exists(dest))
        throw std::runtime_error("Output hdict already exists");
    auto json = readText(ci);
    if (json.rfind("\xef\xbb\xbf", 0) == 0)
        json.erase(0, 3);
    cv::FileStorage storage(json, cv::FileStorage::READ | cv::FileStorage::MEMORY | cv::FileStorage::FORMAT_JSON);
    auto jids = storage["class_ids"], jnames = storage["class_names"];
    if (!jids.isSeq() || !jnames.isSeq() || jids.size() != jnames.size() || jids.empty())
        throw std::runtime_error("Invalid class_info.json");
    HTuple ids, names, samples;
    std::set<int> allowed;
    auto name = jnames.begin();
    for (auto v : jids)
    {
        if (!v.isInt())
            throw std::runtime_error("class_ids must contain integers");
        auto id = (int)v;
        if (id < 0 || !allowed.insert(id).second || !(*name).isString())
            throw std::runtime_error("Invalid class metadata");
        ids.Append(id);
        names.Append(wide((std::string)*name).c_str());
        ++name;
    }
    auto files = images(dir);
    if (files.empty())
        throw std::runtime_error("No images found");
    std::set<std::wstring> used;
    Hlong good = 0, bad = 0;
    for (size_t i = 0; i < files.size(); i++)
    {
        checkCancel(a);
        auto file = files[i];
        std::string n = utf8(file.filename().wstring());
        try
        {
            auto key = file.stem().wstring();
            std::transform(key.begin(), key.end(), key.begin(), ::towlower);
            if (!used.insert(key).second)
                throw std::runtime_error("Duplicate image stem");
            auto sz = flag(a, L"fastSize", false) ? readImageSize(file) : readImage(file).size();
            auto l = clipped(readLabels(labels / (file.stem().wstring() + L".txt"), sz, t, flag(a, L"degrees"),
                                        flag(a, L"missingEmpty")),
                             t, {0, 0, float(sz.width), float(sz.height)}, 0);
            for (auto &q : l)
                if (!allowed.count(q.id))
                    throw std::runtime_error("Class ID absent from class_info.json");
            samples.Append(sampleDict(file, l, t, (Hlong)i + 1));
            good++;
            line("FILE_OK " + n);
        }
        catch (const HException &e)
        {
            bad++;
            line("FILE_ERROR " + n + ": " + hs(e.ErrorMessage()));
        }
        catch (const std::exception &e)
        {
            bad++;
            line("FILE_ERROR " + n + ": " + e.what());
        }
        progress((Hlong)i + 1, (Hlong)files.size());
    }
    checkCancel(a);
    if (!good)
        throw std::runtime_error("No valid samples; hdict not written");
    HTuple anno;
    CreateDict(&anno);
    set(anno, "class_ids", ids);
    set(anno, "class_names", names);
    set(anno, "image_dir", (fs::absolute(dir).wstring() + L"/").c_str());
    set(anno, "samples", samples);
    auto tmp = uniqueTemporaryPath(dest);
    try
    {
        WriteDict(anno, tmp.c_str(), HTuple(), HTuple());
        fs::rename(tmp, dest);
    }
    catch (...)
    {
        std::error_code ec;
        fs::remove(tmp, ec);
        throw;
    }
    line("SUMMARY " + std::to_string(good) + " " + std::to_string(bad));
    return 0;
}
int wmain(int argc, wchar_t **argv)
{
    try
    {
        auto a = args(argc, argv);
        waitForNativeDebugger(a);
        configureOpenCv();
        SetSystem("clip_region", "false");
        auto op = get(a, L"op");
        if (op == L"runtime")
        {
            // 实际执行转换用到的字典操作，检查运行库和许可证。
            HTuple version, dict;
            CreateDict(&dict);
            GetSystem("version", &version);
            line("RUNTIME " + utf8(ws(version)));
            const HMODULE module = GetModuleHandleW(L"halcon.dll");
            wchar_t path[32768];
            const auto length = module ? GetModuleFileNameW(module, path, ARRAYSIZE(path)) : 0;
            if (length > 0 && length < ARRAYSIZE(path))
                line("MODULE " + utf8(std::wstring(path, length)));
            return 0;
        }
        auto t = task(a);
        if (op == L"export")
            return exportYolo(a, t);
        if (op == L"import")
            return importYolo(a, t);
        throw std::runtime_error("Unknown conversion");
    }
    catch (const HException &e)
    {
        line("ERROR HALCON: " + hs(e.ErrorMessage()));
        return 1;
    }
    catch (const std::exception &e)
    {
        line(std::string("ERROR ") + e.what());
        return 1;
    }
    catch (...)
    {
        line("ERROR unknown exception");
        return 2;
    }
}
