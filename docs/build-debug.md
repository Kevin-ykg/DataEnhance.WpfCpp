# 01 · 构建与 Visual Studio 调试

## 环境

- Windows 10/11，x64。
- Visual Studio 2026（v145）。也可在兼容 .NET 10 的 VS/MSBuild 环境中使用相应工具集，项目默认对 VS 17 选择 v143；本项目实测环境为 VS 2026。
- .NET 10 SDK、Windows Desktop Runtime 10、Windows SDK。
- OpenCV C++ SDK，推荐与当前验证一致的 4.12.0（world 库）。需要 include、x64/vc16/lib、x64/vc16/bin；Debug 必须有带 d 后缀的 lib 和 DLL，Release 必须有不带 d 后缀的版本。
- HALCON 24.05 Progress（可选）。若构建机器不具备 HALCON SDK，生成提示性质的 HalconWorker，不影响 OpenCV 功能。使用真正的转换还需要 HALCON 许可证。

## 配置 SDK（只做一次）

在克隆目录运行 `.\setup-opencv.ps1 -OpenCvRoot "C:\SDK\opencv\build"`，传入本机 OpenCV 解压目录或 `build` 目录。脚本默认核对 Debug 和 Release 的头文件、导入库和运行时 DLL，再写入本机的 `build.local.props`。检查失败时会列出缺失文件。加 `-CheckOnly` 可只检查，使用 `-Configuration Debug` 或 `-Configuration Release` 可限定配置。

路径优先使用显式参数，其次读取现有本机配置，再查找环境变量 `OPENCV_ROOT`。自定义 SDK 布局可用 `-OpenCvVersion` 与 `-OpenCvToolset` 指定版本编号和工具集目录。例如 `4120` 对应 `opencv_world4120.lib` 与 `opencv_world4120d.lib`。HALCON 可通过 `-HalconRoot` 或环境变量 `HALCONROOT` 设置。

需要直接指定库文件时，参考 [build.local.props.example](../build.local.props.example) 并在本机配置中使用 MSBuild 的 `OpenCvLibrary` 和 `OpenCvRuntime` 属性，构建时由原生项目校验。Git 忽略本机配置。Visual Studio 已打开解决方案时可重新打开以加载新配置。

构建完整解决方案时，HalconWorker 从 HalconRoot 暂存 HALCON x64 转换所需的 DLL，WPF 构建和发布将其复制至 halcon/bin/x64-win64。发布包不从 SDK 复制许可证。构建时可单独传入 -HalconRoot 指向选定的 SDK。

### 点提示模型部署

点提示通过 NuGet 的 Microsoft.ML.OnnxRuntime 在 CPU 上运行。构建时把下表中的目录内容复制到程序的 `Models/` 下。SAM 2.1 的 `vision_encoder.onnx` 和 `prompt_encoder_mask_decoder.onnx` 各自需要同名的 `.onnx_data` 文件。保留模型目录内的许可证和来源记录。

如果已有可运行的构建或发布包，可在克隆目录用下列命令一次性导入 `Models` 下的三套模型。脚本检查完整性，再准备下表中的目录。重新加载解决方案并构建后，Debug、Release 和发布包各自获得需要的模型。

    .\setup-models.ps1 -SourceModels "<已有 Models 目录>"
    .\build.ps1 -Configuration Debug
    .\build.ps1 -Configuration Release

也可运行 `.\build.ps1 -Configuration Debug -ModelSource "<已有 Models 目录>"`。首次准备模型时，可按表格从原始来源取得权重，并保留许可证和来源记录。

| 模型 | 构建暂存目录 | ONNX 来源 |
| --- | --- | --- |
| SAM 2.1 Tiny | `build/PointPromptModels/SAM2.1-Tiny/` | [ONNX Community 固定版本](https://huggingface.co/onnx-community/sam2.1-hiera-tiny-ONNX/tree/b9034919d2d898944252ac8984061e0efa48ed21/onnx) |
| SAM 2.1 Small | `build/PointPromptModels/SAM2.1-Small/` | [ONNX Community 固定版本](https://huggingface.co/onnx-community/sam2.1-hiera-small-ONNX/tree/e0218acf80c8609ba2c7e53ef9666927653193fa/onnx) |
| SlimSAM | `build/SlimSAM/` | [Xenova SlimSAM ONNX](https://huggingface.co/Xenova/slimsam-77-uniform/tree/main/onnx) |

### 训练模型预标注部署

训练模型预标注会发布 Inference/yolo_worker.py，使用选定的 Python 环境中的 Ultralytics、PyTorch 和推理运行时。运行后可在标注页设置 Python，写入 `%LOCALAPPDATA%\DataEnhance\config\python-path.txt`。也可使用 `DATAENHANCE_YOLO_PYTHON` 指定测试或部署所用解释器。build/YoloRuntime/python-path.txt 和发布目录 Inference 下的旧路径仍可作为首次迁移来源。已有兼容的本地 ONNX Runtime 包可暂存于 build/YoloRuntime/python-packages。附带包仅供 Windows x64 的 Python 3.10 使用，用户环境中已有的包优先。TensorRT 依赖安装在相应的 Python 和 CUDA 环境中。 [Ultralytics 推理依赖](https://docs.ultralytics.com/integrations/tensorrt)

## 查看与编辑真实 XAML 界面

在解决方案资源管理器展开 DataEnhance → MainWindow.xaml，可查看主窗口与七个功能页入口。图像标注和划分数据集的布局分别位于 `Annotations/AnnotationEditor.xaml` 和 `Annotations/SplitTrainingDataset.xaml`。五个处理页共用 `Controls/LabelTaskSettings.xaml` 控件定义，各持有一份参数状态。可在对应的 `.xaml.cs` 中调试交互。

## VS F5 调试管理代码

1. 打开根目录 DataEnhance.sln，不需要先执行 CMake。
2. 选择 Debug | x64。
3. 右键 DataEnhance 项目，选择“设为启动项目”。
4. 在 `MainWindow.Batch.cs` 的 `Collect` 或 `WorkerClient.cs` 的 `RunAsync` 设置断点，F5 后从目标页选择任务并开始处理。划分或质检可分别断在 `TrainingSplit.Export` 与 `DatasetAudit.Inspect`。
5. 解决方案自动先生成两个 C++ worker，之后将同配置的 exe、DLL 及存在的 PDB 复制到 WPF 运行目录。

## C++ 源码断点调试

### 方式 A：直接启动 worker（推荐定位算法）

将 VisionWorker 或 HalconWorker 设为启动项目；在项目属性 → 调试 → 命令参数中填下列参数。工作目录为 $(OutDir)，无需 Python。
在 worker.cpp 的 wmain、tile、augment 或 core.cpp 的 readLabels、clipped 中设断点。

准备一张测试图片和对应标签文件。例如 Det 标签：

    0 0.5 0.5 0.4 0.4

裁切命令参数（目录按本机修改，输出目录先创建）：

    op tile task Det image "C:\test\images\a.png" label "C:\test\labels\a.txt" outImages "C:\test\out_images" outLabels "C:\test\out_labels" width 640 height 640 overlapX 40 overlapY 40 minArea 1

预览命令参数：

    op preview task Det image "C:\test\images\a.png" label "C:\test\labels\a.txt" preview "C:\test\preview.png"

HALCON 反向转换示例：

    op import task Det images "C:\test\images" labels "C:\test\labels" classes "C:\test\class_info.json" output "C:\test\out.hdict"

### 方式 B：由 WPF 启动后附加到 C++ 子进程

WPF 调试器并不会自动附加到新启动的 native worker。为便于短时间任务调试：

1. 选择 Debug | x64，WPF 启动配置选 “DataEnhance (wait for native debugger)”。
2. 只选一张测试图片，并行数设为 1。
3. 点击开始处理，日志出现 DEBUG waiting for native debugger; PID ...
4. VS 菜单：调试 → 附加到进程，选择该 PID 对应 VisionWorker.exe / HalconWorker.exe，代码类型选择本机（Native）。
5. 附加后 worker 自动中断，可继续单步进入算法。默认至多等待120秒；停止标记在等待中也生效。
6. 普通运行使用 “DataEnhance (WPF)” 配置；Release 不等待。

若运行配置未显示第二项，可在 VS 启动配置中设置环境变量 DATAENHANCE_WAIT_FOR_NATIVE_DEBUGGER=1。

## 命令行与输出

    .\build.ps1 -Configuration Debug -NoPublish
    .\build.ps1 -Configuration Release
    .\build.ps1 -Configuration Release -OpenCvRoot "C:\SDK\opencv\build" -HalconRoot "C:\Program Files\MVTec\HALCON-24.05-Progress"

本项目以 VS MSBuild 为主构建方式。原 CMakeLists.txt 仅为 native 替代构建入口，并非 VS 解决方案前置步骤。
输出：artifacts/native/{Configuration}、artifacts/app/{Configuration}；release 为 Release 发布目录。日志在主程序目录下 logs。

## 排查

- 找不到 OpenCV：核对 build.local.props 和 OpenCvVersion/Toolset。不要将 Debug 配置链接到 Release OpenCV。
- 找不到 HALCON DLL：核对 HALCONROOT 和 PATH（HALCON 的 bin/x64-win64）。
- LNK1101：MSPDB140.DLL 版本错误。当前自动化环境曾遇到 Debug 链接器生成 PDB 时的此错误；项目仍保留 Debug 的 /Z7、/DEBUG:FULL 和非增量链接设置，通常应从正常 VS 开发环境检查/修复一致的 MSVC 安装后重试。若运行时测试需要临时绕开 PDB 生成，执行 .\build.ps1 -Configuration Debug -NoNativeSymbols（即 NativeDebugSymbols=false），仅用于环境诊断，不是实际断点调试配置。
- 断点空心：确认是 Debug 子进程、已附加正确的 PID，VS“模块”窗口中符号已加载。

- C4864：OpenCV 4.12.0 的 mat.inl.hpp 第591行存在依赖模板名称的语法兼容警告。项目在 core.hpp 内仅对 OpenCV include 范围抑制 C4864，保持本项目 /W4 及其他告警；不修改共享 OpenCV SDK、不关闭标准一致性检查。
- 2026-12-04 16:38 用户实际 VS Debug x64 全部重新生成成功，并确认 VisionWorker.pdb、HalconWorker.pdb 已生成。此前自动化环境的 LNK1101 不代表用户正常 IDE 构建仍有问题。
