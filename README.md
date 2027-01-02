# Gaussian Room · Unity 编辑器预览

用 Unity 6000.3.24f1 打开根目录 **Office0_3DGS_PICO**。要在 PICO 4 Pro 里看 map.ply，请打开 [Map 场景](Assets/Scenes/Map.unity)，在 Gaussian Scene 上勾选 **Static Gaussian Source** 并选好模型，连接头显后点击 Unity 顶部 **▶ Play**。此场景包含室内出生点和地图朝向。另一份 [GaussianRoom 场景](Assets/Scenes/GaussianRoom.unity) 原本为 Office 0 标定，换上其他模型时会自动完整取景，可能离房间很远。

系统总流程、RGB-D 输入、建图算法、GSP2/GSV1 传输、Unity 接收、PICO 电脑串流、动态 LOD、注视点渲染、眼动选点、日志和验证边界见 [系统总览与注视点渲染](Docs/系统总览与注视点渲染.md)。

实验阶段的眼动、手柄、手势和地图版本回传见 [交互实验与数据通路](Docs/InteractionExperiments.md)。意图识别和机器狗控制目前保持在数据接口之外。

只用键鼠时，实时组件点击 **电脑演示 · 不启动头显**，静态组件可用独立的限时试播按钮。两者都无需更改 XR 初始化设置。桌面模式在 Game 视图内拖动鼠标转头，WASD 移动，Q / E 升降，Shift 加速，滚轮前后移动，F 完整取景，R 复位，H 隐藏提示。

## 两个独立的地图输入组件

直接打开 [Office0Stream 场景](Assets/Scenes/Office0Stream.unity)，选中 **Gaussian Scene**。在编辑模式勾选想用的组件标题，另一个输入会自动关闭。保留 **Gaussian Viewer** 启用，它负责两种输入共用的渲染、画质和交互。已有 Map、GaussianRoom 等旧场景可通过 **3DGS → 添加独立的静态和实时组件** 一次性添加，沿用原模型和对齐。该操作支持撤销，场景由你决定何时保存。

| 组件 | 用法 |
|---|---|
| [Static Gaussian Source](Assets/Office0/Runtime/StaticGaussianSource.cs) | 选择 PLY 文件、拖入静态模型、调整轴、取景、设置出生点。静态加载上限默认 400 万，资产导入器的 Vertex Limit 另计 |
| [Live Gaussian Source](Assets/Office0/Runtime/LiveGaussianSource.cs) | 选 **本机建图 · Office0 RGB-D**、**本机建图 · RealSense USB** 或 **连接发送端 · TCP**。接收上限默认 100 万。可独立打开电脑 RGB-D 窗口 |

### 选择实时建图算法

在 **Gaussian Scene → Live Gaussian Source** 选择数据源。Office0 和 RealSense 可以在本机选择建图算法，退出 Play 后切换，新一轮从空地图开始。**连接发送端 · TCP** 使用建图机决定的算法，可加入已有地图。所有入口共用高斯接收、RGB-D 窗口、自由视角、动态 LOD 和选点。

| 建图算法 | Office0 | RealSense USB | 使用建议 |
|---|---|---|---|
| 轻量级表面融合 · CPU | 数据集位姿或 RGB-D 里程计 | RGB-D 里程计 | 保留为默认和对照，按体素融合，不做梯度训练 |
| GPS-SLAM · GPU 训练 | 由训练器跟踪 | 由训练器跟踪 | 启动统一版 `slam_trainer`，TSDF 跟踪、局部优化和 SH2 导出 |
| 其他 · 已注册算法 | 按后端支持范围 | 按后端支持范围 | 填 Python 服务的算法注册名，使用其默认参数。详见[接入步骤](Docs/GaussianStream.md#更换建图算法) |

**第一次使用 GPS-SLAM**　选择含统一版训练器的 GPS-SLAM 仓库根目录，具体依赖见[安装与运行](Docs/GaussianStream.md#启动-gps-slam)。路径保存在本机 `UserSettings/GpsSlamRoot.txt`。先选快速、输入 48 帧、帧率上限 12、优化间隔 12，点 **电脑演示 · 不启动头显**。首轮优化在第 13 帧，画面会先出现 RGB-D 再出现地图。先看日志里是否有 `gps_ready`、`gps_update`、`drawn`。若 GPU 或训练器不可用，会报错并停止，不会切换算法。

**直接用 D435i**　选 **本机建图 · RealSense USB**，打开「电脑显示原始 RGB-D」。相机先固定朝向有远近层次的场景。默认等待曝光稳定约 0.8 秒再开始。输入帧数选 0 可连续建图，启动时需保证相机未被其他程序占用。GPS-SLAM 失跟中断后会保留最后有效版本，若要重建请停止再播放。

**Office0 回放**　选择含 `camera` 和 `depth` 的 Office0 输入目录。输入帧数为 0 时播放整个序列。GPS-SLAM 只用首帧已知方向摆正 Unity 中的房间，不向训练器提供数据集轨迹。两种算法都逐帧读取 RGB-D，不读取预制 PLY。要串流到 PICO，连接 PDC 后用顶部 **▶**。[历史画质记录](Docs/Office0Quality.md)比较的是轻量模式和之前的离线训练模型。

**设备占用时**　在工程根目录用 PowerShell 运行 `./Tools/Test-Offline.ps1`。离线检查只用测试数据和本地文件，不启动 Unity、串流、GPU 训练、相机或网络监听。安装位置与可选依赖见[工程内回归](Docs/GaussianStream.md#工程内回归)。

**桌面渲染检查**　`3DGS → GPS-SLAM 验证` 可分别运行 Office0 和 RealSense 的 48 帧隔离渲染测试，不启动头显。原来的两个验证菜单继续使用轻量算法。测试会查看显卡实际渲染结果和自由视角变化，检查静态对照能否恢复。真机只保存数字日志。

**多机数据流**　机器狗 USB 相机 → 机载电脑发 RGB-D 和标定（TCP 47651）→ 建图机估计位姿、融合或训练 → 高斯地图（47652）和原始图像对（47653）分别到达渲染电脑。Unity 在独显上根据用户视角绘制，PICO 通过现有 Live Preview 接收双眼画面。转头或选点不需要等待新地图版本。

**远端演示**　[部署手册与实测](Docs/GaussianStream.md) 包含机载中继、相机直连、外部 GPU 训练器和双机参数。建图主机运行 `Tools/GaussianStream/map_server.py`，Unity 选择 TCP，填写主机地址与地图端口 47652，勾选「电脑显示原始 RGB-D」并使用视频端口 47653。机器狗端可另运行 `camera_relay.py`。地图默认使用 GSP2，Unity 也可自动接收 GSP1。旧版接收器可在建图端加 `--protocol gsp1`。用可信内网或 VPN。

**操作与日志**　实时模式在 Play 后看 Game。按 **P** 冻结或恢复地图显示，接收继续。末图可继续浏览，停止播放后切换输入。静态和实时各自显示上限、实际点数和可见数。实时的「收发日志」打开本轮 `Logs/GaussianStreams`。外部服务器日志在建图电脑上。

**接入自己的建图器**　[只看接口和示例](Docs/GaussianStream.md#更换建图算法)。用 [TrainerBridge](Tools/GaussianStream/app/trainer_bridge.py) 的 `on_input` 交相机帧，再用 `publish` 交整图或 `publish_blocks` 交变化块。可传原始尺度与旋转，或直接传米制协方差。Unity 配置和渲染逻辑通用。用 `py -3.12 -B Tools/GaussianStream/package_server.py` 生成 `Builds/GaussianStream-Server.zip`。

## 静态 PLY 一键设置出生点

1. 在编辑模式下选中 **Gaussian Scene**，勾选 **Static Gaussian Source**，确认已加载想看的 PLY，勾选 **Draw In Scene View**。
2. 在 **Scene** 透视视图中移动到期望的眼睛位置，调整朝向。点击视图上方的 **用当前 Scene 视角设置出生点**。Inspector 和 3DGS 菜单也有同名入口。
3. **Ctrl+Z** 可以撤销本次设置。**Ctrl+S** 保存当前场景。播放后按右手柄 **A** 或桌面 **R** 复位。

出生点使用 Scene 相机的世界位置与旋转，保存在当前场景的 Spawn Point。桌面还原完整朝向，PICO 使用眼睛位置和水平朝向，俯仰与侧倾由真实头部控制。视野角由各自的相机决定。点击会打开 **Anchor At Spawn**，对非预设模型还会关闭 **Auto Frame New Files**，避免播放和复位时自动拉远。此场景共用一个出生点，切换 PLY 后可重新指定。模型变换、示例对齐和实时地图的临时起点保持原样。

## PICO 4 Pro 眼动和手柄

**日常使用直接按 ▶，无需运行脚本或九点测试。** 已在本机 [Map](Assets/Scenes/Map.unity) 实测电脑渲染、USB 真眼动和手柄按键同时工作。[连接示意图、实测数据与开发接口](Docs/PicoUsbGaze.md)

1. 头显打开系统眼动。在 PicoFacialBridge 里选「仅 USB（ADB）」，打开独立原生视线，关闭虚拟形象的眼动和面部输出。点击「开始」，保留后台服务。第一次按头显提示授权。设置会影响眼动数据的传输范围，请使用自己的可信电脑。
2. 连接 USB 数据线，打开 PICO Developer Center，确认已连接，唤醒手柄。Unity 打开 Map，选中 **Gaussian Scene**，展开 **Gaussian Viewer → PICO 串流与交互**，选择 **USB · 眼动 + 手柄**。模式按当前电脑用户和项目路径保存，换机后要重新选择。
3. 点击 Unity 顶部 **▶**。看向柜子或地面，青圈出现中心点后按右手 **B** 或左手 **Y**。也可以对准目标扣相应手柄的食指扳机。绿色外圈表示选中。停止时点 **■**，不用时再到头显里停止桥接服务。
4. 想用原有方式时，退出播放，选 **原版 · 头向 + 手柄**，再按 ▶。此模式不会订阅 USB 眼动。

### 右摇杆分段转向

静态 PLY 和实时地图默认使用 **Snap**。右摇杆向左或向右推到底，围绕当前头部位置转 **30°**。一直推住只转一次，回中后再推。头部跟踪维持连续，电脑鼠标操作不变。

在 **XR Origin → Room Navigation → Snap Degrees** 调整每次的角度（10° 到 90°）。**Stick Turn Mode** 可切换为 **Smooth**，此时 **Turn Degrees Per Second** 和 **Turn Ease Seconds** 才生效。旧场景保存的 Turn Mode 不再覆盖新默认值，场景原有的步长保留。

上下推杆仍用于升降。按住右侧握键时摇杆只微调射线。松开侧握键、复位、重新获得跟踪或切回 Game 后，先回中再推杆，避免意外转动。

### VR 移动暗角（Tunneling）

在 **XR Origin → Room Navigation → VR 舒适度 · 移动暗角 → Tunneling** 选择 **Low**（默认轻度）、**High**（加强）或 **Off**（关闭）。已有静态和实时场景共用这一项，无需添加组件。建议先用 **Low + Snap 30°**。在 Play 中可以临时切换，长期保留需退出 Play 后设置并保存对应场景。

摇杆平移、升降、手势行走或 Smooth 转向时，双眼视野边缘约 0.15 秒渐暗，停止后约 0.30 秒恢复。真实转头、眼动选点、单独的 Snap 跳转和地图刷新不会触发。电脑键鼠模式不显示暗角。详见[移动暗角参数和验证方式](Docs/PicoUsbGaze.md#移动暗角)。

### 串流实时日志

Windows 原工程的 PICO Live Preview 播放时可自动打开独立命令行。可在 **Gaussian Viewer → PICO 串流与交互 → 串流时打开日志命令行** 切换，选 **查看日志** 定位文件。普通 ▶ 和验证入口共用同一检测逻辑。关闭命令行后串流继续，退出播放后窗口约 4 秒自动关闭。

串流状态保存在 `Logs/LiveSessions`。地图收发另见 `Logs/GaussianStreams`。绿色表示正常，黄色表示等待或需检查，青色为交互事件。若 Game 失焦，点击 Game 画面并让摇杆回中。`.host` 是 Unity 侧的状态，`.log` 是命令行合并的主机及设备状态。未开启命令行时只保留主机记录。记录包含按键、命中来源、转向帧数和转角总量，不包含原始注视方向、选点坐标、设备序列号或整份系统日志。[更多说明](Docs/PicoUsbGaze.md)

### 串流选点

在 [Map3450k](Assets/Scenes/Map3450k.unity) 中可直接查看已标定的 345 万点模型。打开自己的场景也可使用同一功能。连接 PDC，唤醒头显和手柄，点 Unity 的 ▶。确认 **Gaussian Scene → Gaussian Viewer → 渲染与画质 → Point Interaction** 开启。PICO Live Preview 开始后自动挂载选点组件，两个手柄和标记均由原 XR 相机渲染。关闭 Preview Mirror 只关电脑镜像。

| 操作 | 效果 |
|---|---|
| 左、右扳机 | 选中该手射线的表面落点。左侧蓝色，右侧粉色，长按只确认一次 |
| B（右）或 Y（左） | 确认注视圈指向的位置，即使手柄指向别处 |
| 按住侧握键，同时推同侧摇杆 | 射线变白，推摇杆微调方向，按扳机确认。松开侧握键恢复手柄方向，摇杆回中后恢复移动 |
| X（左） | 清除绿色标记和当前选择 |
| A（右） | 返回出生点 |
| 左、右摇杆 | 原有移动、转向、升降。微调期间仅占用同侧摇杆 |
| 无手柄时，在 Unity Game 窗口按空格 | 确认圆圈位置。退格键清除 |

青色圈跟随有效眼动，琥珀色圈跟随头部前向。空心表示没有可靠落点，点选不会触发回调。带中心点时可以选取。选中后外圈为绿色，内圈青色为眼动、蓝色为左手、粉色为右手、琥珀色为头向。标记保留到下次选择、清除或切换模型。同帧按键时先处理清除，其次是扳机，最后是 B / Y。左右手柄按跟踪状态独立显示。电脑串流在两只手柄都断开后支持 XR Hands。右手食指捏合确认手部射线，左手食指捏合确认眼动圆圈，双手同时捏住清除，中指长捏控制前后移动。手柄一旦恢复跟踪，手柄输入优先。此功能只接入电脑串流，不修改 Android APK。

USB 模式保留 **Prefer Eye Gaze**、**Point Interaction** 开启，并清空 **Eye Source**。眼动过期或无效时，隐藏注视圈，暂停 B / Y 和空格确认。动态 LOD 暂时以视野中心保清晰度，扳机依然可用。**Allow Head Pointer** 仅对原版模式生效。原版保留自定义 `IPreviewEyeSource`、PICO 合成视线、Unity XR Eyes 与可选头向回退路径。

**落点坐标**由高斯中心估算，使用透明度加权、沿射线分层并取前方有足够支撑的局部峰值。动态 LOD 使用完整源数据建立索引，固定抽样模式使用当前抽样模型。模型变换、Flip Y、XR Origin 移动和 Camera Offset 都计入换算。默认最大射程 15 个 Unity 单位，基础搜索半径 0.012，可用 Pointer Reach、Pick Radius 和 Pointer Euler 调整。透明物、薄边、空洞、漂浮点、未标定尺度与场景外视角会有误差。用于机器人前还需标定机器人地图坐标系，单独处理可达性和避障。

### 给电脑端预留的接收接口

播放中选中 Gaussian Scene 可查看最近一次确认的世界坐标和原始 PLY 坐标。给已有组件实现 [IScenePointSink](Assets/Office0/Runtime/ScenePoint.cs)，把组件拖到 Point Receiver，或订阅 GaussianViewer.PointSelected。两种接法选一种。回调只发生在显式确认、且射线命中时。默认留空，无网络发送，不保存连续注视轨迹。当前接口在 Unity 主线程调用，后续通信请用非阻塞队列。

```csharp
using RoomXR;
using UnityEngine;

public sealed class LocalPointReceiver : MonoBehaviour, IScenePointSink
{
    public ScenePoint? Latest { get; private set; }
    public void OnPointSelected(ScenePoint point) => Latest = point;
}
```

字段包括 `WorldPosition`、`ModelPosition`、`Source`、`Model` 和 `UnixMilliseconds`。静态模式的 ModelPosition 为原始 PLY 坐标。实时模式为地图原始米制坐标，`MapId` 与 `MapFrame` 提供会话号和显示版本。来源为 LeftRay、RightRay、Eyes 或 HeadForward。清除操作只影响本地显示和 LastPoint，不会向接收方发送坐标。

**可选诊断** 在编辑模式下使用 3DGS 菜单的「验证选点（模拟手柄）」运行几何、按键边沿、重连、清除和坐标回算检查。图片只写入本机 Evidence/Points-*。静态输入可选择「限时串流验证（30 秒）」检查 LIVE_POINTING、LIVE_POINTER、LIVE_POINT 和 LIVE_XR 日志。模拟验证不等于控制器、眼动或头显实测。普通 ▶ 没有 30 秒上限。

依据包括本机官方 Skills 仓库的 3.4.0 分支、[手柄与头显映射](https://developer.picoxr.com/document/unity/input-mapping/)、[实时预览](https://developer.picoxr.com/document/unity/preview-app-scenes/)、[眼动追踪](https://developer.picoxr.com/document/unity/eye-tracking/) 和 [Unity Eyes 数据](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/XR.Eyes.TryGetFixationPoint.html)。

### 原版头向和手柄的基线记录（2026-12-28 下午）

Unity 6000.3.24f1、PICO Integration SDK 3.4.0、Live Preview 1.0.5、RTX 4060 Laptop GPU、DX11、PICO 4 Pro USB 串流。采用已有 PICO XR 跟踪空间和 PC 的 PXR_PTLoader。未切换到 OpenXR 或 Spatial。两次限时验证均用本机已保存的 Map 场景，345 万个高斯、Preview Opacity 0.05、8° 半角、90 Hz、左眼镜像、动态和自适应 LOD 开启。测试时动态壁纸已停止，用户本机的场景变换与 Git 中的预设不同。场景文件、原始日志和图片不随这次交互提交更改。

| 项目 | 首次 14:59 | 最终 15:08 |
|---|---:|---:|
| Unity 预热后 9 个三秒窗口平均 FPS | 89.53 | 89.47 |
| 超过 21 ms 的回调间隔 | 5 / 2,421 | 4 / 2,418 |
| 头显 PSS 两路平均视频 FPS | 89.68 / 89.68 | 89.36 / 89.29 |
| 头显有效双路一秒记录 | 19 组 | 14 组 |
| Windows 最低采样提交余量 | 11,404 MiB | 11,355 MiB |

本机 Evidence/PointTest-1459 和 Evidence/PointTest-1508 下有 host.log 与 device.log。Unity 统计排除首个三秒加载窗口，最终一轮首窗为 58.9 FPS。头显统计使用 PSS 报告的 1920 × 1920 双路视频样本，仅覆盖记录到的区间。最终一轮左、右、头向分别确认 9、2、5 次，清除 2 次，4 次射线未命中。未收到有效真眼动。侧握微调的完整实机手感待验证。

编辑器模拟测试通过了前后表面、坐标镜像与缩放、未命中、长按、重连、清除、摇杆回中、4.86° 偏轴模拟注视和无手柄确认。225 条测试射线中 215 条命中，不能用该比例推断空间精度。索引数组约 27.1 MiB。图像保存在 Evidence/Points-20261228-150633-833。单机位离屏画质图位于 Evidence/Focus-20261228-151025-564，1200 × 680、垂直视角 56°、外围压力 0.35。以同一机位未抽样 RGB 为参考，6° 和 8° 全图 PSNR 分别为 28.79 和 28.93 dB，中心半角 8° 区域分别为 46.13 和 46.12 dB。只反映编码前的单一视角差异。

## 更换文件

1. 在 Unity 顶部选择「3DGS → 选择 PLY 文件并加载…」。编辑模式会将外部文件复制到 [数据目录](Assets/Office0/Data)，Play 模式只临时加载。导入期间大文件可能让编辑器暂停数秒。
2. 也可以将单个新文件拖进 Project 面板下的 Assets。场景中只有一个 Gaussian Viewer 且 Auto Load Single Import 打开时，新模型会自动显示。对已有资源可右键选择「3DGS → 在当前场景加载」，或拖到 Static Gaussian Source 的静态模型栏。
3. 单文件不提供可靠的地面朝向或实际单位。默认按 Flip Y 读取，其他坐标约定可改 Axis、Transform 旋转和统一缩放。完整取景后可沿视线向前移动进入室内。换文件时不沿用 Office 0 的位置标定和范围限制。
4. 新模型调好后，关闭 Auto Frame New Files，调整 Spawn Point 的世界坐标和朝向，在 XR Origin 的 Room Navigation 里设定移动范围。可将 Staged Cloud 指定为新文件，并将 Example Alignment 置空或改为自己的对齐对象。保存场景后再次打开。

只需一个非压缩 3DGS PLY。支持 binary_little_endian 和 ASCII，属性按名字匹配，球谐阶数 0 至 3。默认上限 300 万个高斯，由导入器的 Vertex Limit 控制，实际容量还取决于设备。需要 x/y/z、f_dc_0…2、各阶 f_rest_*、opacity、scale_0…2、rot_0…3。旋转四元数按 wxyz 排列，尺度为 log 值，透明度为 logit。普通点云、网格 PLY、压缩 PLY、SPZ、PT 不适用。

## 工程结构

- [PLY 解析](Assets/Office0/Runtime/GaussianPly.cs) 与 [编辑器导入](Assets/Editor/GaussianCloudImporter.cs) 分离。运行时可调用 StaticGaussianSource 实例的 OpenFile(path) 读取有权限访问的本地路径，或用 StaticGaussianSource.UseAsset(viewer, cloud) 切换已有资源。
- [渲染组件](Assets/Office0/Runtime/GaussianViewer.cs) 负责显存、视锥筛选和深度排序。[着色器](Assets/Office0/Shaders/OfficeGaussian.shader) 按每只眼的投影计算高斯椭圆和颜色。双眼共享中心视角的排序，近距离透明交叠可能有误差。Splat Budget 为 0 时不限制数量，非零时对可见集采样，可能有空洞。SH Degree 限制实际使用的最高阶数。
- [移动组件](Assets/Office0/Runtime/RoomNavigation.cs) 负责桌面和 XR 输入。模型本身不提供碰撞体，当前移动范围只约束软件移动，不限制真实头部跟踪。
- [示例标定](Tools/ExamplePose.json) 用于静态 Office0 示例标定。实时模式的对齐和出生点由首版地图给出。
- [桌面渲染验证](Evidence/room.png) 与 [另一份文件取景](Evidence/alternate-fit.png) 来自编辑器。项目包含 PICO Integration SDK 3.4.0、XRI 3.3.2、Built-in 管线和 Android PICO XR Loader。已完成本地 Android 测试构建和启动。

## PICO 4 Pro 电脑独显串流

1. 用 USB 数据线连接已开启开发者模式的头显，退出两端的 PICO Connect，打开 PICO Developer Center（PDC）。唤醒头显，按实际活动空间完成安全边界确认，确认 PDC 的设备和串流服务就绪。
2. 在源工程的 Project 面板双击 **Assets → Scenes → Map**。标题栏显示 **Android** 和 **DX11** 是正常的。编辑器通过 PC 端的 PICO Live Preview 串流，Android 打包仍使用 PICO XR 和 Vulkan。USB 眼动模式需先启动头显桥接服务。两种模式都无需单独运行场景 APK、切换构建平台、打开副本或运行外部脚本。
3. 点击 Unity 工具栏的 **▶**。等待模型加载，确认 PDC 进入 Streaming。Game 窗口默认显示左眼。移动控制为左摇杆平移，右摇杆转向和升降，右手 A 键复位。Windows 不使用 Android 的手势移动逻辑。
4. 点击 **■** 结束串流。休眠或安全边界界面打断视频时，先停止 Play，完成头显提示并确认 PDC 就绪，再点 ▶。Unity 的帧率和镜像只能说明电脑正在渲染。

在编辑状态下选中 **Gaussian Scene → Gaussian Viewer → 渲染与画质 → PICO Live Preview · 电脑串流**。调整后下次点 ▶ 生效。

| 选项 | 默认值 | 作用 |
|---|---|---|
| Preview Opacity | 0.16 | 0 使用全量绘制。动态模式控制过渡区和外围的采样强度，固定模式控制全局阈值。最新平滑转向复测使用 0.02，实际值以 Inspector 和串流日志为准 |
| Preview Hz | 90 | 本机头显接收端为 90 Hz。0 关闭额外节奏控制 |
| Preview Mirror | 开 | Game 窗口显示左眼。关闭可减少电脑镜像开销，此时 Game 可能是黑色 |
| Dynamic Lod | 开 | 按视角和投影尺寸选择高斯。关闭后恢复原固定采样 |
| Prefer Eye Gaze | 开 | 让 LOD 跟随所选模式提供的有效视线。失效时 LOD 使用头部前向，USB 模式禁止头向替代眼动选点 |
| Focus Degrees | 8 | 原画区域半角。越大越消耗渲染资源 |
| Adaptive Lod | 开 | 转头或帧耗时增加时优先降低外围负载，稳定后逐步恢复 |
| LOD Refresh Hz | 60 | 注视区域可见列表的最高更新频率。头显仍按 Preview Hz 渲染，60 Hz 可减少眼动微抖造成的整图筛选 |

动态模式保留完整源模型，双眼共享后台排序的选择结果。中心保留原始不透明度和二阶球谐，外围连续过渡并限制绘制半径。可见集随相机移动而变化。低于 50 万个高斯或 Preview Opacity 为 0 时直接用完整模型。超过 4194304 个高斯回退固定采样。Splat Budget 设为 0 可避免全局数量上限对中心区域额外抽样。外围可能出现色块，快速转向时可能有短暂排序误差。原 PLY 不变。

本机 Live Preview 1.0.5 单独使用时未收到眼球数据。USB 眼动走独立输入通道，确认工作时看 `LIVE_USB state=Live` 和 `LIVE_LOD focus=eyes`。此时 `eyeDevices=0` 也正常，该字段仅计 Unity XR 设备。动态模式使用完整源模型，保留原始半精度尺度，按需生成固定抽样序号。每 4096 个高斯复用一份 16 位四边形索引。以 345 万高斯为例，动态路径的索引缓冲从 82,800,000 字节减至 49,152 字节，LOD 辅助数组从 27,600,000 字节减至 6,900,000 字节。上述数字为指定缓冲大小，不代表 Unity 进程的全部内存或显存。

自适应控制在播放开始时预热两秒，之后约每 250 ms 评估一次更新耗时和渲染回调间隔。3 秒一次的日志计时不再重复触发预热。转头时预留余量，连续稳定后再逐步恢复外围细节。相机保持实时跟踪。LOD Refresh Hz 只限制可见列表重算频率，不限制头显跟踪和最终画面刷新。默认 60 Hz 时，90 Hz 串流仍保持中心区域清晰，并避免眼动微抖在每个渲染帧触发整图筛选。首次计算同步编译 LOD 作业，可能增加启动等待。
`LIVE_LOD` 中的 `updates` 是已经完成的可见列表更新，`deferred` 是由于刷新频率限制而暂缓的重算帧数。它们用于观察优化是否生效，不代表丢失头显帧或丢失地图数据。

### 内存提示与验证

- Windows 编辑器在大 PLY 导入、播放和上传模型前检查系统提交额度和可用物理内存，并估算新增分配。渲染时每半秒检查一次。播放前建议至少保留 10 GiB 提交余量和 6 GiB 可用 RAM。运行中会按预计新增分配和剩余空间告警，低余量本身不会强制退出播放。点数上限、原生分配失败或训练器异常仍会中断相关任务。
- 先用 `./Tools/Start-LivePreview.ps1 -CheckMemoryOnly` 查看余量。低于建议值时脚本会警告并继续，实际分配失败仍可能由 Unity 或原生库报告。以上阈值是本机大模型测试的建议值。请勿同时运行多个编辑器做对比。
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
