# 02 · 软件架构和代码导航

## 分层

    WPF DataEnhance.exe
       |  参数快照、调度、状态、取消、日志
       |  UTF-8 stdout/stderr + exit code
       +-- VisionWorker.exe --> VisionCore.lib --> OpenCV
       +-- HalconWorker.exe --> VisionCore.lib --> OpenCV + HALCON

本机进程边界是刻意设计：OpenCV 或 HALCON 的异常错误不会跨 C++/C# ABI。图像只在处理进程解码，不在 WPF 与 C++ 之间传递大字节数组。系统负责回收单图 worker 的内存。

## 源码定位

| 文件 | 职责 | 调试切入点 |
| --- | --- | --- |
| app/App.xaml | WPF 全局样式 | Button/GroupBox/TabItem |
| app/App.xaml.cs | 应用启动 | OnStartup |
| app/MainWindow.cs | 主窗口、屏幕自适应、公共状态 | ApplyResponsiveLayout、RequestStop |
| app/MainWindow.Pages.cs | 五功能页、输入控件、参数规则 | BuildTile、BuildAugment、BuildPreview |
| app/MainWindow.Batch.cs | 参数快照、目录验证、并行调度、日志 | Collect、Validate、Run、Lane |
| app/MainWindow.Preview.cs | 文件浏览、临时预览图、任务锁 | LoadPreview、ShowPreviewCore |
| app/WorkerClient.cs | 进程启动、UTF-8 双管道、退出码 | RunAsync |
| native/core.hpp / core.cpp | 坐标模型、校验、几何裁切、文件读写 | readLabels、clipped、savePair |
| native/worker.cpp | 裁切、增强和可视化 | tile、warp、augment、preview |
| native/halcon_worker.cpp | HALCON 字典双向转换 | fromDict、exportYolo、sampleDict、importYolo |
| native/NativeDependencies.props | SDK 路径与构建配置 | OpenCv* / Halcon* |

## 批处理状态机

空闲 → 参数检查 → 记录日志/生成取消标记路径 → 运行 → 输出统计 → 空闲。
对一批图像开有限数量 worker（1～4），每个 lane 处理一个文件后获取下一个文件。
native worker 的普通异常由入口转换为非零退出码；一张坏图不会中止后续图。
HALCON 转换每次传递字典给一个 worker，样本级 C++/HALCON 异常隔离；进程级致命故障结束此次字典转换但不会带崩 WPF。

## 协议

参数为交替的 key value（Unicode），通过 ProcessStartInfo.ArgumentList 传入，不经过 shell。
stdout 使用 UTF-8，每行一个事件。常用事件：

- OK n：本文件成功产生的输出数量；PARTIAL n：失败前已提交的输出数量。
- FILE_OK / FILE_ERROR：HALCON 单样本状态。
- PROGRESS i n：当前样本进度。
- OBJECTS n：预览发现的对象数。
- ERROR / WARN：错误或告警。
- DEBUG：Debug worker 的 PID/等待信息。

退出码 0 表示 worker 成功结束，非 0 表示失败或取消；stderr 逐行读取并标记。WPF 调度器的状态和计数在 dispatcher 上串行更新。用户取消写入同一 marker，各 worker 在安全检查点检查，不强杀正在写文件的进程。

## 所有权与资源

cv::Mat、vector、fstream、HALCON HTuple/HObject 均为 RAII；ROI 只在源图生命周期内使用。输出图像及标签先写临时文件，再原子式重命名到最终路径，常见异常回滚本次配对。不提供跨断电的文件系统事务保证。
WPF 预览从临时 PNG 以 OnLoad 方式读取并 Freeze，完成后删除临时文件；只保留当前预览。窗口的最近日志缓冲为 180 行，完整日志写盘。
