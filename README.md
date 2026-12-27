# Gaussian Room · Unity 编辑器预览

用 Unity 6000.3.24f1 打开根目录 **Office0_3DGS_PICO**。要在 PICO 4 Pro 里看 map.ply，请打开 [Map 场景](Assets/Scenes/Map.unity)，连接头显后直接点击 Unity 顶部 **▶ Play**。此场景包含室内出生点和地图朝向。另一份 [GaussianRoom 场景](Assets/Scenes/GaussianRoom.unity) 原本为 Office 0 标定，换上其他模型时会自动完整取景，可能离房间很远。

只用键鼠时，可在 Edit → Project Settings → XR Plug-in Management → PC 选项卡关闭 Initialize XR on Startup。恢复串流时重新勾选。桌面模式在 Game 视图内拖动鼠标转头，WASD 移动，Q / E 升降，Shift 加速，滚轮前后移动，F 完整取景，R 复位，H 隐藏提示。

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

1. 用 USB 数据线连接已开启开发者模式的头显，退出两端的 PICO Connect，打开 PICO Developer Center（PDC）。唤醒头显，按实际活动空间完成安全边界确认，确认 PDC 的设备和串流服务就绪。
2. 在源工程的 Project 面板双击 **Assets → Scenes → Map**。标题栏显示 **Android** 和 **DX11** 是正常的。编辑器通过 PC 端的 PICO Live Preview 串流，Android 打包仍使用 PICO XR 和 Vulkan。串流时不用启动 APK、切换构建平台、打开副本或运行外部脚本。
3. 点击 Unity 工具栏的 **▶**。等待模型加载，确认 PDC 进入 Streaming。Game 窗口默认显示左眼。移动控制为左摇杆平移，右摇杆转向和升降，右手 A 键复位。Windows 不使用 Android 的手势移动逻辑。
4. 点击 **■** 结束串流。休眠或安全边界界面打断视频时，先停止 Play，完成头显提示并确认 PDC 就绪，再点 ▶。Unity 的帧率和镜像只能说明电脑正在渲染。

在编辑状态下选中 **Gaussian Scene → Gaussian Viewer → PICO Live Preview · 电脑串流**。调整后下次点 ▶ 生效。

| 选项 | 默认值 | 作用 |
|---|---|---|
| Preview Opacity | 0.16 | 0 保留原画。动态模式控制过渡区和外围的采样强度，固定模式控制全局阈值。当前本机场景设为 0.05 |
| Preview Hz | 90 | 本机头显接收端为 90 Hz。0 关闭额外节奏控制 |
| Preview Mirror | 开 | Game 窗口显示左眼。关闭可减少电脑镜像开销，此时 Game 可能是黑色 |
| Dynamic Lod | 开 | 按视角和投影尺寸选择高斯。关闭后恢复原固定采样 |
| Prefer Eye Gaze | 开 | 有效 XR Eyes 注视点优先，否则采用头部前向。运行时在 Inspector 或 LIVE_LOD 日志查看当前来源 |
| Focus Degrees | 6 | 原画区域半角。越大越消耗渲染资源 |
| Adaptive Lod | 开 | 转头或帧耗时增加时优先降低外围负载，稳定后逐步恢复 |

动态模式保留完整源模型，双眼共享后台排序的选择结果。中心保留原始不透明度和二阶球谐，外围连续过渡并限制绘制半径。可见集随相机移动而变化。低于 50 万个高斯或 Preview Opacity 为 0 时直接用完整模型。超过 4194304 个高斯回退固定采样。Splat Budget 设为 0 可避免全局数量上限对中心区域额外抽样。外围可能出现色块，快速转向时可能有短暂排序误差。原 PLY 不变。

本机 Live Preview 1.0.5 实测只收到头部姿态，日志为 focus=head、eyeDevices=0。注视点偏移使用离屏模拟验证。未验证真实眼球跟踪。动态模式使用完整源模型，保留原始半精度尺度，按需生成固定抽样序号。每 4096 个高斯复用一份 16 位四边形索引。以 345 万高斯为例，动态路径的索引缓冲从 82,800,000 字节减至 49,152 字节，LOD 辅助数组从 27,600,000 字节减至 6,900,000 字节。上述数字为指定缓冲大小，不代表 Unity 进程的全部内存或显存。

自适应控制在播放开始时预热两秒，之后约每 250 ms 评估一次更新耗时和渲染回调间隔。3 秒一次的日志计时不再重复触发预热。转头时预留余量，连续稳定后再逐步恢复外围细节。相机保持实时跟踪。首次计算同步编译 LOD 作业，可能增加启动等待。

### 内存保护与验证

- Windows 编辑器在大 PLY 导入、播放和上传模型前检查系统提交额度和可用物理内存，并估算新增分配。渲染时每半秒检查一次。剩余提交额度低于 4 GiB 或可用物理内存低于 2 GiB 时释放渲染缓冲并请求退出播放。保护无法覆盖编辑器启动的所有原生分配，也无法防止其他程序突然占用内存。
- 先用 `./Tools/Start-LivePreview.ps1 -CheckMemoryOnly` 查看余量。诊断脚本在提交余量不足 10 GiB 或可用物理内存不足 5 GiB 时拒绝启动。批量离屏测试期间低于 5 GiB 或 3 GiB 时停止本次诊断进程。以上阈值是本机大模型测试的保守选择。请勿同时运行多个编辑器做对比。
- `./Tools/Test-PreviewPolicy.ps1 -Ply Assets/Office0/Data/map.ply` 只调用 C# 编译器和 Mono，复用已有 Library 中的 Unity.Mathematics。它验证内存边界、分块索引、抽样和帧率反馈，不启动 Unity 编辑器。PLY 检查只支持小端二进制、全 float32 的输入。该测试不能验证 GPU 绘制或真实串流帧率。

内存充足时用 `./Tools/Start-LivePreview.ps1 -ConfigureOnly -SkipFixedCopies -OpacityTarget 0.05` 做离屏诊断。它跳过两份额外的固定采样模型，保留同机位完整图、动态预览、偏移注视点、压力测试和回到原位的一致性检查。去掉 `-SkipFixedCopies` 可额外生成固定 0.05 和 0.16 的对照图。LIVE_DENSE 为离屏重复绘制加读回的计时，不包含串流编解码。旧版对照可用 `-FixedLod`。

### 换电脑或从 Git 重新获取

本机已将官方插件安装在 `Packages/com.unity.pico.livepreview`，插件包由本机提供，Git 管理 XR 配置、场景和优化代码。新电脑请在打开工程前将同版官方插件解压到此目录，确认其下直接包含 package.json、Editor 和 Runtime。也可在 Unity 的 Package Manager 中选择 Install package from disk，指向插件的 package.json。不要同时安装两份。

在 XR Plug-in Management 的 PC 选项卡勾选 Initialize XR on Startup，加载器只选 **PICO Live Preview**。Windows 图形接口使用 Direct3D11，改动后重新打开 Unity。无需修改 Android 选项卡。

本机使用 Unity 6000.3.24f1、Integration SDK 3.4.0、XRI 3.3.2、PICO Live Preview 1.0.5、PDC 1.5.0、Streaming Service 2.5.5.8 和 PICO OS 5.13.7。Windows 使用 Direct3D 11 与单独的 PXR_PTLoader。保留现有 PICO XR 路径和双目场景，无需迁移 Unity OpenXR 或 Spatial。该插件仅供 Unity 编辑器预览。参考 [PICO 实时预览](https://developer.picoxr.com/document/unity/preview-app-scenes/) 和 [PDC 排查指南](https://developer.picoxr.com/zh/document/unity/pdc-troubleshooting/)。

### 固定采样基线与可选诊断

源工程点 Play 已在 RTX 4060 上测试。首次关闭镜像时，四个连续的转头窗口共约 12 秒，Unity 为 89.4–90.0 FPS，1,079 次渲染回调间隔均未超过 21 ms。第二次开启镜像，在另一个可见高斯更多的静止视角，头显双路 1920 × 1920 视频在 20:13:22–20:13:35 记录到 78–81 FPS。两次视角不同，不能把帧率差全部归因于镜像。记录保存在本机 Evidence/EditorPlay-native.log 和 Evidence/EditorPlay-mirror-device.log。

日常使用只需要 Unity 播放按钮。下方命令仅用于读取当前编辑器日志或单独复测。第一条读取 `%LOCALAPPDATA%\Unity\Editor\Editor.log`，其余三条会打开 Builds/LivePreview 诊断副本。副本只接收源工程已保存的改动，不回写源工程。不要让两个编辑器同时串流。

```powershell
.\Tools\Measure-LivePreview.ps1 -Last 12 | Format-Table HostTime,FPS,Visible,P95ms,Over21ms,Frames,Turning
.\Tools\Start-LivePreview.ps1
.\Tools\Start-LivePreview.ps1 -Scene Assets/Scenes/Map.unity -OpacityTarget 0 -Mirror
.\Tools\Start-LivePreview.ps1 -OpacityTarget 0.21 -PaceHz 90
```

诊断副本默认关闭镜像，可加 `-Mirror` 开启。需要分析副本日志时，给 Measure-LivePreview.ps1 加上 `-Log Logs/LivePreview.log`。首次原画模式试验约 24–33 FPS。控制器有连接记录，未逐项验证串流端按键。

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
