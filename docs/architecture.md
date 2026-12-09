# 02 · 软件架构和代码导航

## 分层

    WPF DataEnhance.exe
       |  参数快照、调度、状态、取消、日志
       |  UTF-8 stdout/stderr + exit code
       +-- VisionWorker.exe --> VisionCore.lib --> OpenCV
       +-- HalconWorker.exe --> VisionCore.lib --> OpenCV + HALCON
       +-- Python / Inference/yolo_worker.py --> Ultralytics --> ONNX Runtime / TensorRT

OpenCV 或 HALCON 的异常错误由本机处理进程隔离。批处理图像在 worker 中解码，裁切进程最多处理64张、增强最多32张后退出。图像标注页用 WPF 解码当前图像，在画布上编辑原图坐标，保存后通过 YOLO 文件与处理进程衔接。

## 源码定位

| 文件 | 职责 | 调试切入点 |
| --- | --- | --- |
| app/App.xaml / app/Themes/Workspace.xaml | 全局控件和工作区导航、卡片、操作条样式 | WorkspaceNavigation、WorkspaceGroup、WorkspaceFooter |
| app/App.xaml.cs | 应用启动 | OnStartup |
| app/MainWindow.xaml | 主窗口和六个功能页入口 | VS Designer、XAML 编辑器 |
| app/MainWindow.xaml.cs / MainWindow.Layout.cs | 窗口生命周期、页间切换和自适应尺寸 | MainWindow、UpdateWorkspaceLayout、ApplyResponsiveLayout |
| app/Controls/PathField.xaml / NumberField.xaml | 公共路径和数字输入控件 | 对应代码-behind |
| app/MainWindow.Pages.cs | 注册 XAML 控件、路径重载/同级输出目录生成、执行状态 | RegisterPages、TryAutoOutputs、RefreshAction |
| app/DatasetFiles.cs | 路径边界校验、图像扫描、类别 JSON 解析 | ValidateOutputDirectories、ListImages、ParseClassInfo |
| app/MainWindow.Batch.cs | 参数快照、任务验证、执行、停止和日志 | Collect、Validate、Run、Cancel_Click |
| app/MainWindow.AnnotationTypes.cs | 批处理与预览的标签类型预检 | CheckAnnotationType、CheckDatasetAnnotationTypes |
| app/MainWindow.ImageBatches.cs | 有界分块调度、逐文件状态、崩溃恢复 | RunImageBatches、Lane |
| app/MainWindow.Preview.cs | 文件浏览、临时预览图、类别 JSON 自动查找与列表、任务锁 | LoadPreview、LoadPreviewClasses、ShowPreviewCore |
| app/Annotations/AnnotationEditor.xaml / .xaml.cs | 图像标注的画布、类别、文件列表和编辑历史 | Open_Click、SetImage、SaveCurrent |
| app/Annotations/AnnotationExporter.cs | 选择范围后将已注释对象和负样本写到新目录 | Export、ReadFrames |
| app/Annotations/TrainedModel.cs、app/Inference/yolo_worker.py | 通过独立进程加载训练模型和生成候选对象 | Open、Predict |
| app/Annotations/AnnotationCanvas.cs / AnnotationGeometry.cs | 鼠标交互、缩放平移与像素顶点编辑 | DrawAt、GeometryAt、CommitGeometry |
| app/Annotations/AnnotationDataset.cs / YoloAnnotationFile.cs | 图像与标签映射、类别读取、YOLO 坐标及格式转换 | Open、Read、Serialize |
| app/Annotations/PointPromptModel.cs / SmartLabel.cs | SAM 2.1 与 SlimSAM 编码缓存、点提示、悬停请求和过期防护 | Encode、Predict、RunLatest |
| app/Controls/CopyableText.cs | 支持文本选择和复制的只读信息控件 | OnPreviewMouseLeftButtonUp |
| app/HalconRuntime.cs | 为转换子进程定位运行库和许可证目录 | Configure、FailureMessage |
| app/WorkerClient.cs | 进程启动、UTF-8 双管道、退出码 | RunAsync |
| native/core.hpp / core.cpp | 坐标模型、校验、几何裁切、文件读写 | readLabels、clipped、savePair |
| native/worker.cpp | 裁切、增强和可视化 | tile、warp、augment、preview |
| native/halcon_worker.cpp | HALCON 字典双向转换 | fromDict、exportYolo、sampleDict、importYolo |
| native/NativeDependencies.props | SDK 路径与构建配置 | OpenCv* / Halcon* |

## 修改入口

调整控件位置或分组可从 MainWindow.xaml 和 Themes/Workspace.xaml 进入。表单字段的 `Tag` 同时是 worker 参数名。新增或重命名字段时顺着 RegisterPages → Collect → Run → WorkerClient.RunAsync → 原生入口 `wmain` 核对参数。批量任务从 RunImageBatches 生成清单，最终按图像进入 `processFile`。路径、输出冲突和类别 JSON 规则由 DatasetFiles 提供，供标注、批处理和预览调用。

主窗口的运行状态在 WPF Dispatcher 上更新。WorkerClient 的逐行回调沿用调用端 Dispatcher，同一任务的计数和控件更新顺序执行。修改原生协议时，同步核对退出码以及单图和分块两种入口。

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

标注页从「打开数据…」进入 AnnotationDataset.Open，再由 AnnotationEditor.ReadImage 在后台读取原图和 TXT。画布将 WPF 逻辑像素换算为原图像素边界坐标，标签保存时按原图宽高归一化。AnnotationFileSnapshot.Save 将新文本写入同目录的临时文件，检查自读取以来的磁盘改动后再替换目标文件。自动保存将尚无 TXT 的可编辑空图写成空文件。

导出使用已采纳的当前图像快照，其余图像按对应文件读回。输出先写入目标位置的独立暂存目录，标注和配图全部写入后再移动成结果目录。COCO、VOC、LabelMe 和 DOTA 使用原图像素坐标，YOLO 文本使用归一化坐标。

点提示将 RGB 按模型配置归一化为 1×3×1024×1024 float32。SAM 2.1 缩放为方形并缓存三组图像特征，SlimSAM 等比缩放并在右侧与底部补零。悬停点按实际输入宽高映射到模型坐标。解码器的多组掩码按 IoU 和包含该点的连通域筛选。分数相近时优先较小实例。

小目标细化在最多 256×256 原图像素内先验证两档颜色容差的连通域是否紧凑、闭合且稳定。条件合适时直接用源像素生成轮廓，否则对子图编码并推理。局部编码只在图像或有效窗口变更时更新。VisionWorker 的 `maskShape` 接收临时 RGB 字节或 float32 小端掩码，生成 Det、Seg 或 Obb 几何。Seg 近似使用原图像素作为误差单位。SmartLabel 将子图坐标平移回原图并验证几何，在鼠标移动、切图或换模型时丢弃过期结果。采纳后才把候选写入编辑历史。

小目标轮廓偏移在二值区域上按原图像素计算欧氏距离。工作区允许向提示窗口外扩展，最远到原图边界。内缩导致区域消失时，worker 返回 `OFFSET_EMPTY`，编辑器提示调小半径。

训练模型在持久 Python 子进程中复用推理上下文。标准输入按行传递图像路径和置信度，标准输出返回 JSON 像素坐标、类别和评分。WPF 核对图像尺寸，验证候选几何，并在切图后丢弃过期结果。标准错误保留最近的诊断用于报告推理失败。候选被采纳后进入标注编辑历史。
