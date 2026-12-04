# 05 · 测试与结构审查

## 回归测试

在解决方案 Release | x64 编译发布后：

    .\tests\smoke.ps1
    .\tests\edge_cases.ps1
    .\tests\ui_smoke.ps1
    .\tests\layout_smoke.ps1

smoke.ps1 也可通过 -Configuration Debug 验证 Debug native 依赖和功能。
如没有 HALCON SDK/许可证，需明确使用 -SkipHalcon；此时仅验证 OpenCV 功能，不代表转换通过。
测试脚本自动在 tests 的时间戳目录生成合成图片、标注和日志，无真实生产数据上传。

## 本次结构审查

- 明确 WPF 与 C++ 责任边界；主窗口拆分为布局、页面、调度和预览四个 partial 文件。
- 进程通信单独放 WorkerClient，标准输出与错误流同时逐行读取，防止大量第三方诊断累积成单个字符串。
- 预览在目录扫描前锁定任务类型和页面，防止异步枚举过程中切换和重复加载。
- Debug 与 Release 使用严格区分的 OpenCV/CRT 配置；C++ 各子项目独立，WPF 依赖两个 worker，无需 CMake 生成解决方案。
- 目录、路径、标注、几何、输出冲突与错误隔离沿用上版代码中的保护；本次不变更已验证算法策略。
- WPF 窗口使用 monitor work area，默认最大化；DPI manifest、可换行 OBB 参数、滚动页、固定开始按钮、可折叠动态日志和动态预览高度避免固定 930px 窗口超出屏幕。

## 性能参考

之前同机使用合成 4096×3072 RGB JPEG，100 个框，640×640、步长600，输出42张：原 Python 中位547ms/峰值工作集88.9MiB，C++ worker 中位579ms/峰值工作集62.0MiB（3次）。
该数据仅为上一版本单图 worker 对比，而非本次全套 WPF 内存数据；串行耗时没有稳定提升。详见 MIGRATION_REVIEW.md。
生产验收须使用真实数据，测试 1、2、4 并行时准确率、吞吐、内存、长时间稳定性和磁盘异常。未测的情况不作通过声明。

## 本轮验证记录（2026-12-04）

- VS MSBuild Release | x64 全解决方案构建及发布成功。
- Release 三任务、三任务 HALCON 双向转换、裁切/增强/预览、边界专项及 WPF 双并行错误隔离测试通过。
- WPF 窗口 1920×1020 工作区内启动；缩至 800×600，五个功能页可访问，裁切/增强开始按钮可见；发布 EXE 图标可提取。
- Debug 源码编译通过，但本次环境的 MSVC 生成 PDB 报 LNK1101；通过显式 -NoNativeSymbols 诊断模式生成 Debug 运行时并通过三任务冒烟测试。调试等待 PID 和取消测试通过。尚未验证带原生 PDB 的断点命中；默认项目配置仍保留 PDB。
- Native-only CMake 替代入口配置成功。
- 无生产数据集、不同 DPI 实体屏幕及长时间压力测试，不作完成声明。
