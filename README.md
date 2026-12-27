# Gaussian Room · Unity 编辑器预览

用 Unity 6000.3.24f1 打开本工程，双击 [GaussianRoom 场景](Assets/Scenes/GaussianRoom.unity)。在 Game 视图点击 Play，点击画面后拖动鼠标转头。WASD 移动，Q / E 下降和上升，Shift 加速，滚轮前后移动，F 完整取景，R 复位，H 隐藏提示。

## 更换文件

1. 在 Unity 顶部选择「3DGS → 选择 PLY 文件并加载…」。编辑模式会将外部文件复制到 [数据目录](Assets/Office0/Data)，Play 模式只临时加载。导入期间大文件可能让编辑器暂停数秒。
2. 也可以将单个新文件拖进 Project 面板下的 Assets。场景中只有一个 Gaussian Viewer 且 Auto Load Single Import 打开时，新模型会自动显示。对已有资源可右键选择「3DGS → 在当前场景加载」，或拖到 Gaussian Scene 的 Cloud。
3. 单文件不提供可靠的地面朝向或实际单位。默认按 Flip Y 读取，其他坐标约定可改 Axis、Transform 旋转和统一缩放。完整取景后可沿视线向前移动进入室内。换文件时不沿用 Office 0 的位置标定和范围限制。
4. 新模型调好后，关闭 Auto Frame New Files，调整 Spawn Point 的世界坐标和朝向，在 XR Origin 的 Room Navigation 里设定移动范围。可将 Staged Cloud 指定为新文件，并将 Example Alignment 置空或改为自己的对齐对象。保存场景后再次打开。

只需一个非压缩 3DGS PLY。支持 binary_little_endian 和 ASCII，属性按名字匹配，球谐阶数 0 至 3。默认上限 300 万个高斯，由导入器的 Vertex Limit 控制，实际容量还取决于设备。需要 x/y/z、f_dc_0…2、各阶 f_rest_*、opacity、scale_0…2、rot_0…3。旋转四元数按 wxyz 排列，尺度为 log 值，透明度为 logit。普通点云、网格 PLY、压缩 PLY、SPZ、PT 不适用。

## 工程结构

- [PLY 解析](Assets/Office0/Runtime/GaussianPly.cs) 与 [编辑器导入](Assets/Editor/GaussianCloudImporter.cs) 分离。运行时可调用 GaussianViewer.OpenFile(path) 读取有权限访问的本地路径，或用 Load(cloud, true) 切换已有资源。
- [渲染组件](Assets/Office0/Runtime/GaussianViewer.cs) 负责显存、视锥筛选和深度排序。[着色器](Assets/Office0/Shaders/OfficeGaussian.shader) 按每只眼的投影计算高斯椭圆和颜色。双眼共享中心视角的排序，近距离透明交叠可能有误差。Splat Budget 为 0 时不限制数量，非零时对可见集采样，可能有空洞。SH Degree 限制实际使用的最高阶数。
- [移动组件](Assets/Office0/Runtime/RoomNavigation.cs) 负责桌面和 XR 输入。模型本身不提供碰撞体，当前移动范围只约束软件移动，不限制真实头部跟踪。
- [示例标定](Tools/ExamplePose.json) 仅在首次创建示例场景时使用，已写入场景。加载新模型无需读取该文件或任何相机轨迹。
- [桌面渲染验证](Evidence/room.png) 与 [另一份文件取景](Evidence/alternate-fit.png) 来自编辑器。项目包含 PICO Integration SDK 3.4.0、XRI 3.3.2、Built-in 管线和 Android PICO XR Loader。已完成本地 Android 测试构建和启动。

## PICO 4 Pro 电脑独显串流

在原工程保存场景。用 USB 数据线连接已开启开发者模式的头显，打开 PICO Developer Center，确认设备与串流服务就绪，退出两端的 PICO Connect。双击根目录的 **启动 PICO 独显串流.cmd**。预览编辑器打开后保持 Game 窗口可见，等待首轮加载和着色器初始化。结束时停止 Play 并关闭 LivePreview 窗口。无需在头显中打开 Gaussian Map 独立 APK。

原工程是开发入口。脚本将磁盘上的 Assets、Packages 和 ProjectSettings 增量复制到 Builds/LivePreview，插件引用和 Windows XR 加载器只写入副本。未保存的编辑、已删除的旧文件不会自动同步。不要在副本里做需要保留的修改。副本已打开时，脚本拒绝覆盖。关闭后重新启动即可同步。原 APK、原 PLY、Android 加载器均独立保留。

本机使用 Unity 6000.3.24f1、Integration SDK 3.4.0、XRI 3.3.2、PICO Live Preview 1.0.5、PDC 1.5.0、Streaming Service 2.5.5.8 和 PICO OS 5.13.7。Windows 使用 Direct3D 11 与单独的 PXR_PTLoader。保留现有 PICO XR 路径和双目场景，无需迁移 Unity OpenXR 或 Spatial。该插件仅供 Unity 编辑器预览。参考 [PICO 实时预览](https://developer.picoxr.com/document/unity/preview-app-scenes/) 和 [PDC 排查指南](https://developer.picoxr.com/zh/document/unity/pdc-troubleshooting/)。

### 启动与调节

在工程根目录运行以下命令。每次启动前先关闭旧串流副本。本机插件路径在不入库的 UserSettings/LivePreviewPlugin.txt。其他电脑可传入 `-Plugin` 指向含 package.json 的目录，或设置 PICO_LIVE_PREVIEW，编辑器路径可传 `-UnityEditor`。

```powershell
.\Tools\Start-LivePreview.ps1
.\Tools\Start-LivePreview.ps1 -Scene Assets/Scenes/Map.unity -OpacityTarget 0 -Mirror
.\Tools\Start-LivePreview.ps1 -OpacityTarget 0.21 -PaceHz 90
.\Tools\Measure-LivePreview.ps1 -Last 12 | Format-Table HostTime,FPS,Visible,P95ms,Over21ms,Frames,Turning
```

- 第一条使用默认 Map。右手 A 键复位，左摇杆平移，右摇杆转向和升降。头显跟踪使用原始姿态，没有额外平滑。控制器有连接记录，未逐项验证串流端按键。Android 手势移动逻辑不用于 Windows。
- 第二条用于原画对照，显示电脑镜像，保留完整源模型。原画更吃显卡，首次完整模型试验约 24–33 FPS。默认请求关闭电脑镜像，优先保留头显分辨率。需要看电脑端 Game 画面可加 `-Mirror`。
- 第三条进一步减少低透明度高斯，适用于复杂视角持续掉帧。默认 OpacityTarget 为 0.16，50 万个高斯以下不抽样。采样固定，保留入选高斯原有位置、形状和球谐，补偿低透明度。还会缩小透明尾部及极大投影。可能出现颗粒、透明叠加变化和快速转向时短暂的排序误差。修改只在内存中生效。
- 最后一条查看最近 12 个三秒窗口。先确认头显保持唤醒，PDC 正在串流。Unity 的跟踪标记可能在休眠时保持旧值，不能单独证明视频到达。休眠后建议停止 Play，避免独显继续绘制。

### 转头抖动复核

本机头显接收应用的 PxrMetric 为 90 Hz，Unity 插件未回报有效刷新率。默认取消额外的软件限帧，预览副本限制为一帧排队，按 90 Hz 调度更新。换设备后按接收端刷新率设置 `-PaceHz`，0 关闭该节奏控制。排序在后台运行，上一份排序可复用，左右眼投影使用当前相机矩阵。

运行 `./Tools/Start-LivePreview.ps1 -MeasurePacing` 可做约 36 秒的自动对照。保持头显静止，每 12 秒切换一次，先无节奏控制，再启用，随后暂时关闭透明尾部优化，最后恢复默认。普通启动没有自动切换。主机日志为 Logs/LivePreview.log。对比 LIVE_RENDER 中每个 Unity 帧一次的 OnPostRender 回调间隔，Over21ms 统计大于 21 ms 的回调间隔，Turning 统计相邻相机方向变化超过 0.1° 的帧。回调时间不等同于 GPU 完成时间或镜片呈现时间。头显用 `adb logcat -d -s PSS:I PxrMetric:I` 查看两路视频的 frame_rate，传输延迟出现负值的字段不用于判断。

在同一静止视角，每眼 1920 × 1920、1011384 个二阶高斯、654661 个可见高斯，关闭与开启透明尾部优化各取连续四个三秒窗口。本机记录见 Evidence/LivePreview-steady.log 与 Evidence/LivePreview-steady-device.log。日志和图像仅在本机保存。

| 指标 | 关闭 | 开启 |
|---|---:|---:|
| Unity 三秒窗口平均 FPS | 78.9 | 89.0 |
| 回调间隔超过 21 ms | 215 / 949 | 21 / 1069 |
| 各窗口第 95 百分位间隔 | 23.94–24.77 ms | 16.92–17.68 ms |

另用 `./Tools/Start-LivePreview.ps1 -ConfigureOnly` 在 Builds/LivePreviewCheck 离屏渲染 1200 × 680 同机位对照与 181 帧左右各 40° 扫视，输出到该副本的 Evidence 文件夹。单机位 RGB PSNR 以完整桌面渲染为参考，独立版 v5 为 21.12 dB，默认串流渲染为 28.30 dB。只评估编码前相对原画的差异。离屏扫视不包含真实手持转动、USB 编解码、光学显示或佩戴感受。

## PICO 独立版

在工程根目录用 PowerShell 运行 `./Tools/Build-LocalTest.ps1 -BuildNumber 4 -DualInput`，可复现第 4 版的构建配置。后续更新请递增版本号。脚本将保存到磁盘的工程复制到 Builds 下单独编译，使用标准 Android 调试签名。不要在原工程直接调用 RoomAndroidBuild.BuildLocalTest，因为它会改写构建副本的场景。若 Unity 不在默认位置，可传入 -UnityEditor 指定 Unity.exe。

原始 PLY 和桌面完整画质保留。Android 构建时按空间分组，对高对比度区域保留单独的高斯，使用零阶颜色及中等固定注视点渲染。Office 0 的清晰版为 73,157 个高斯，每眼 1360 × 1360。图像仍可能比桌面版柔和。双输入选项允许头显在手势模式下打开应用，虚拟移动使用手柄。实测帧率记录是每三秒的应用帧率均值。

Gaussian Viewer 中的 Mobile Cell Width、Mobile Discard、Detail Threshold、Merged Spread 和 Mobile Eye Scale 分别控制合并宽度、透明度下限、颜色标准差阈值、合并后尺度和渲染分辨率。调整后保存场景再构建。将 Mobile Cell Width 设为 0 会保留完整版渲染路径，PICO 4 Pro 上可能严重卡顿。

## 头显验证范围

当前针对 PICO 4 Pro 预设 Android API 29、IL2CPP、ARM64、Activity、Vulkan、Multiview 和 72 Hz 目标。左摇杆平移，右摇杆左右分段转向、上下升降，右手 A 键复位。本地测试脚本使用 Android 调试签名。请勿用于正式发布。

参考 [PICO Integration SDK](https://github.com/Pico-Developer/PICO-Unity-Integration-SDK)、[官方 3.4.0 Skills](https://github.com/Pico-Developer/PICO-Unity-SDK-Skills/tree/3.4.0)、[XR 场景](https://developer.picoxr.com/document/unity/create-an-xr-scene/)、[Multiview](https://developer.picoxr.com/document/unity/multiview-rendering/)、[Unity 双目着色器](https://docs.unity3d.com/6000.0/Documentation/Manual/SinglePassInstancing.html)。
