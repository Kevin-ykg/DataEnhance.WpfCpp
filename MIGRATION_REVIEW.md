# 迁移审查及验证记录

## 原 Python 代码中已观察到的问题与本项目修复

| 观察 | 现有代码位置（根目录） | 新实现 |
| --- | --- | --- |
| 批次只在整个循环外 catch，一次异常结束全任务 | YoloDetToolGUI.py TileWorker/AugmentWorker；YoloSegToolGUI.py TileWorker/AugmentWorker；HdictToYoloDet.py / Seg.py 等 | 逐文件异常边界；WPF 调度独立 C++ 进程，进程异常退出也记录并继续；HALCON 逐样本 catch |
| 可能无限循环 | DataAugmentforYoloDet/Obb/Seg.py 的 while change_num < 1；Seg 的 cutout while overlap | 至少一个启用且非零概率的增强，概率抽样一次并保底；Cutout 每孔有限次尝试，无法放置时记录告警 |
| Seg 概率比较方向不一致 | DataAugmentforYoloSeg.py rotate/light/contrast 等使用 random.random() > rate | 统一 random < rate；参数含义一致 |
| 遮挡矩阵大、额外图像浮点复制 | DataAugmentforYoloSeg.py _cutout 中 float32 多通道 mask 与图像乘法 | 直接在图像 ROI 设置遮挡，不构建整张 mask；同时检查 IoU 与目标覆盖比例 |
| 不检查写入返回值，可能有标签无图像 | TileYolo*.py / DataAugmentforYolo*.py 中 _imwrite_unicode 返回布尔值，多个调用点未检查 | 编码和写入均验证，成对临时文件写入后重命名；普通异常回滚当前未完成 pair |
| Seg 输出扩展名写死 .jpg | YoloSegToHdict.py image_file_name 构建 | 使用真实图像文件名与扩展名 |
| OBB 直接 clamp 拟合矩形各顶点可能破坏矩形 | TileYoloObb.py save_yolo_obb_txt | 物理裁剪后 minAreaRect，必要时整框等比缩小；不逐顶点独立压扁 |
| 裁切后凹形多边形跨边界产生虚假连接 | TileYoloSeg.py 简单 Sutherland-Hodgman | 拆分边界反向重合边、提取独立闭环，检查面积守恒 |
| GUI 对长批次不断追加日志 | 三类 GUI 多处 progress.emit | 磁盘记录每文件，UI 封顶 180 行并限频更新 |
| 类别/坐标配对可能不一致 | YoloDetToHdict / YoloSegToHdict / YoloObbToHdict 中分别累积 ID、对象 | 严格解析、长度一致性检查、类别元数据校验；无效样本跳过 |
| Python 包与 HALCON 环境耦合 | requirements.txt、打包脚本 | OpenCV C++ worker 与 HALCON worker 分开，WPF 不加载 native DLL；无需 Python、PyQt、NumPy |

注：以上是静态源码发现及相应新实现验证，不声称已复现旧软件崩溃，也没有改动旧代码。

## 测试证据

- CMake / MSVC Release x64 编译成功，WPF .NET 10 Release 发布成功。OpenCV 4.12 头文件在 MSVC 14.51 下有 C4864 兼容性警告，非本项目编译错误。
- 三任务冒烟测试：每种分别 4 个滑窗输出、预览、8 个独立增强项、坏图像、非法标注、输出冲突、停止标记以及真实 HALCON 24.05 双向字典转换，均通过。
- OBB 角度输入/输出（deg）及四点默认格式验证通过。
- 专项：凹 U 形 Seg 裁切产生两个轮廓、黑边后的归一化精确匹配、HALCON 批中一张坏图之后下一张仍然转换成功。
- WPF 启动后窗口响应正常；UI Automation 核实 5 个 Tab，并通过真实控件填写目录和并行数 2，启动裁切，正常→损坏→正常三张图最终 2 成功、1 失败，正确生成两对输出。
- 相关日志可查看 tests/run_*/results.txt、tests/edge_*/results.txt、tests/ui_*/results.txt。

## 速度与内存

同一机器、合成 4096×3072 RGB JPEG、100 个矩形框、640×640 裁切、600 步长，42 张输出。测量包括进程启动、编码、写盘，单进程串行，3 次重复；采样间隔 10 ms。

| 实现 | 耗时 ms（3次） | 中位耗时 ms | 峰值物理工作集 MiB（3次） | 中位峰值 MiB |
| --- | --- | ---: | --- | ---: |
| Python 原 TileYoloDet.py | 642 / 479 / 547 | 547 | 119.5 / 87.9 / 88.9 | 88.9 |
| C++ VisionWorker | 563 / 588 / 579 | 579 | 62.0 / 62.6 / 59.6 | 62.0 |

C++ worker 的中位峰值工作集约减少 30%，串行时间未得到稳定改善，中位数约慢 5.9%。此比较只含各自处理进程，而非全软件（WPF 主进程有额外开销）。原 Python 与 C++ OpenCV 版本不同，且新实现增加文件事务、安全校验等工作，结果仅用于本机小规模参考。并行模式已验证功能正确，尚未证明能在用户生产负载中取得确定吞吐提升。

原始记录：tests/bench_20261203_170623_811/benchmark.csv。

## 后续生产验收

1. 使用真实数据集对比像素级数据和标注，尤其贴边、密集小缺陷、OBB 角度与带洞 Seg。
2. 按 1、2、4 并行进程跑相同数据，测总吞吐、工作集、私有字节、失败率和磁盘瓶颈。
3. 运行数小时，注入损坏图片、错误编码、权限受限、磁盘满等故障，检查是否有遗留配对文件。
4. 转换后的 HALCON 字典在 Deep Learning Tool 中加载，并用实际模型训练前的数据校验工具复核。
