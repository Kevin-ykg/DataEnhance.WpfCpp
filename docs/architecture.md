# 02 · 软件架构和代码导航

## 分层

    WPF DataEnhance.exe
       |  参数快照、调度、状态、取消、日志
       |  UTF-8 stdout/stderr + exit code
       +-- VisionWorker.exe --> VisionCore.lib --> OpenCV
       +-- HalconWorker.exe --> VisionCore.lib --> OpenCV + HALCON

本机进程边界是刻意设计：OpenCV 或 HALCON 的异常错误不会跨 C++/C# ABI。图像只在处理进程解码，不在 WPF 与 C++ 之间传递大字节数组。每张图像的 RAII 资源在处理结束释放，裁切进程最多处理64张、增强最多32张后退出，以限制资源驻留。

## 源码定位

| 文件 | 职责 | 调试切入点 |
| --- | --- | --- |
| app/App.xaml | WPF 全局样式 | Button/GroupBox/TabItem |
| app/App.xaml.cs | 应用启动 | OnStartup |
| app/MainWindow.xaml | 完整窗口与五功能页的真实 XAML 布局 | VS Designer、XAML 编辑器 |
| app/MainWindow.xaml.cs | 窗口逻辑、屏幕自适应、公共状态 | ApplyResponsiveLayout、Cancel_Click |
| app/Controls/PathField.xaml / NumberField.xaml | 公共路径和数字输入控件 | 对应代码-behind |
| app/MainWindow.Pages.cs | 注册 XAML 控件、路径重载/同级输出目录生成、执行状态 | RegisterPages、TryAutoOutputs、RefreshAction |
| app/MainWindow.Batch.cs | 参数快照、目录验证、任务生命周期、日志 | Collect、Validate、Run |
| app/MainWindow.ImageBatches.cs | 有界分块调度、逐文件状态、崩溃恢复 | RunImageBatches、Lane |
| app/MainWindow.Preview.cs | 文件浏览、临时预览图、类别 JSON 自动查找与列表、任务锁 | LoadPreview、LoadPreviewClasses、ShowPreviewCore |
| app/WorkerClient.cs | 进程启动、UTF-8 双管道、退出码 | RunAsync |
| native/core.hpp / core.cpp | 坐标模型、校验、几何裁切、文件读写 | readLabels、clipped、savePair |
| native/worker.cpp | 裁切、增强和可视化 | tile、warp、augment、preview |
| native/halcon_worker.cpp | HALCON 字典双向转换 | fromDict、exportYolo、sampleDict、importYolo |
| native/NativeDependencies.props | SDK 路径与构建配置 | OpenCv* / Halcon* |

## 批处理状态机

空闲 → 参数检查 → 记录日志/生成取消标记路径 → 运行 → 输出统计 → 已执行（按钮灰色）。重选/修改路径重置。未通过参数检查不会锁定按钮；不同任务类型独立记录。
对一批图像开有限数量 worker（裁切1～4，默认2；增强1～16，默认8），不超过可用逻辑CPU数。每个 lane 处理 manifest 分块，裁切最多64张、增强最多32张；小批次均匀分配。增强复用同一源图的图像与变换/噪声缓冲区。native worker 在每张图中捕获普通错误，并发出 FILE_RESULT。一张坏图不会中止本分块。若原生进程崩溃，调度器使用 FILE_BEGIN 确定当前文件，标为失败并重启剩余未处理文件，不自动重跑可能已经写出部分结果的文件。
HALCON 转换每次传递字典给一个 worker，样本级 C++/HALCON 异常隔离；进程级致命故障结束此次字典转换但不会带崩 WPF。

## 协议

参数为交替的 key value（Unicode），通过 ProcessStartInfo.ArgumentList 传入，不经过 shell。
stdout 使用 UTF-8，每行一个事件。常用事件：

- OK n：本文件成功产生的输出数量；PARTIAL n：失败前已提交的输出数量。
- FILE_BEGIN index / FILE_RESULT index OK|ERROR|CANCEL n [message]：分块图像级状态；BATCH_DONE 表示清单遍历完。
- FILE_OK / FILE_ERROR：HALCON 单样本状态。
- PROGRESS i n：当前样本进度。
- OBJECTS n：预览发现的对象数；CLASS_ID id：当前图像实际标注的不同ID，用于界面类别表。
- ERROR / WARN：错误或告警。
- DEBUG：Debug worker 的 PID/等待信息。

分块进程退出码 0 表示清单遍历结束，单文件失败看 FILE_RESULT；单图 CLI 使用原退出码语义。非0可能表示进程异常或取消；stderr 逐行读取并标记。WPF 调度器的状态和计数在 dispatcher 上串行更新。用户取消写入同一 marker，各 worker 在安全检查点检查，不强杀正在写文件的进程。

## 所有权与资源

cv::Mat、vector、fstream、HALCON HTuple/HObject 均为 RAII；ROI 只在源图生命周期内使用。输出图像及标签先写临时文件，再原子式重命名到最终路径，常见异常回滚本次配对。不提供跨断电的文件系统事务保证。
WPF 预览从临时 PNG 以 OnLoad 方式读取并 Freeze，完成后删除临时文件；只保留当前预览。窗口的最近日志缓冲为 180 行，完整日志写盘。
