# PICO 4 Pro 串流选点

在原工程打开 [Map](../Assets/Scenes/Map.unity)。头显启动 PicoFacialBridge，电脑的 PICO Developer Center 显示已连接后，选择 **Gaussian Scene → USB · 眼动 + 手柄**，按 Unity 顶部 **▶**。日常播放没有时间限制，不会自动启动九点测试。

## 两路输入和一份场景

```mermaid
flowchart LR
    subgraph H[PICO 4 Pro]
        eyes[真实眼动] --> bridge[PicoFacialBridge]
        hands[头显姿态与左右手柄]
        screen[双眼画面]
    end
    subgraph PC[电脑上的 Unity 编辑器]
        usb[UsbGazeClient] --> valid{视线有效且新鲜}
        valid -->|有效| gaze[青色注视圈]
        valid -->|有效| lod[动态 LOD]
        valid -->|无效| center[仅让 LOD 回到画面中心]
        center --> lod
        xr[PICO Live Preview] --> rays[手柄模型与射线]
        xr -->|头部姿态| render[GPU 双眼渲染]
        lod --> render
        rays --> render
        gaze --> render
        gaze -->|B 或 Y| surface[高斯表面查询]
        rays -->|食指扳机| surface
        surface -->|命中| point[ScenePoint]
        point -->|绿色外圈| render
        point -.-> sink[预留的本地回调]
    end
    hands --> xr
    bridge -->|USB 回环转发| usb
    render -->|PICO Live Preview| screen
```

使用同一个 Unity 项目、同一个场景和同一台 XR 相机。Windows 仍用 PICO Live Preview 的 `PXR_PTLoader`，保留原动态 LOD、双目渲染、异步排序和内存保护。未切换系统 OpenXR 运行时。独立的 OpenXR 实验分支不参与此流程。本机 PICO XR 路径已有可用的双目画面、头姿和手柄，独立 USB 通道补充了原预览路径缺少的视线。

## 开始与停止

1. 在 PICO 系统中开启眼动。头显上安装的是第三方 [PicoFacialBridge v0.9.0](https://github.com/WolalaQAQ/PicoFacialBridge/releases/tag/v0.9.0)，已核对安装包 SHA-256。首次运行时由佩戴者处理眼动和面部追踪权限。选择 **仅 USB（ADB）**，开启 **独立原生视线**，关闭 Avatar 的眼动和面部转发，点「开始」。保留服务，可返回主页。没有订阅时可能显示暂停。
2. 连接一台已授权的 USB 头显，打开 PDC，唤醒手柄。不要同时运行其他眼动客户端。Unity 使用自带 Android SDK 的 adb。初次准备可参考 [工程和串流配置](../README.md)。
3. 确认 **Point Interaction**、**Prefer Eye Gaze** 开启，**Eye Source** 和 **Point Receiver** 留空。选 **USB · 眼动 + 手柄**。模式只保存在当前用户的本机编辑器设置中，更换项目路径或用户时默认使用原版。用 **3DGS → 输入方式** 也可切换。
4. 按 **▶**，保持 Game 窗口处于活动状态，等几秒让模型和选点索引准备好。青圈跟随眼动，中心点表示找到表面。按右手 B 或左手 Y 确认注视点，扣扳机确认该手射线的落点。按住侧握键再推同侧摇杆可微调射线。X 清除，A 复位。每次按下最多确认一次。若同帧发生多个操作，清除优先，其次是扳机，再是注视键。扳机未命中不会改选眼动。
5. 确认后的外圈为绿色，内圈青色表示眼动、蓝色表示左手、粉色表示右手、琥珀色表示头向。Inspector 展示当前选中点的世界坐标、PLY 坐标和来源。停止后仅保留本次各来源的确认次数，直到下次串流或关闭 Unity。
6. 点 **■** 退出，Unity 退订并移除本次临时端口。头显里的桥接服务独立运行，使用完可在该应用里点「停止」。不用眼动时在编辑模式选择 **原版 · 头向 + 手柄** 即可沿用原流程。

## 故障排查

| 看到的现象 | 处理 |
|---|---|
| 没有串流画面 | 检查 PDC 连接、头显唤醒和边界提示，确认 Windows 编辑器 DX11、PC 端只启用 PICO Live Preview，关闭冲突的串流应用 |
| 等待 USB 头显 | 确认 USB 数据线、调试授权、Unity Android SDK 和 PDC。多个 USB 调试设备同时连接时只保留目标头显 |
| 有画面，等待服务 | 确认 PicoFacialBridge 已开始，选择仅 USB，独立视线已开启。不要同时运行带 -Device 的诊断脚本 |
| 有包但有效数不增长 | 佩戴头显并检查系统眼动开关。untracked 表示头显标记为无效，badDirection 表示方向异常。未佩戴时收到无效包属于可能情况 |
| 眼动暂时丢失 | USB 模式下青圈与 B / Y、空格选点暂停，手柄射线仍可用。重新追踪后松开再按。只有 LOD 会自动回到头部前向 |
| 圆圈空心 | 当前方向缺少足够的高斯表面支撑。尝试柜体、墙面或地面。落点依赖重建质量、模型比例与遮挡 |
| 日志出现 eyeDevices=0 | 该值只反映 Unity XR 眼动设备列表。检查 LIVE_USB、LIVE_LOD focus=eyes 和 LIVE_POINT source=Eyes |

## 开发入口

| 文件 | 职责 |
|---|---|
| [UsbGazeMenu.cs](../Assets/Editor/UsbGazeMenu.cs) 和 [RoomSetup.cs](../Assets/Editor/RoomSetup.cs) | 编辑器模式切换、限时验证、状态与选点结果 |
| [UsbGazeClient.cs](../Assets/Office0/Runtime/UsbGazeClient.cs) | 后台线程建立临时 USB 转发，独立视线订阅、续租、解码、丢弃失效数据与重连 |
| [UsbGazeSource.cs](../Assets/Office0/Runtime/UsbGazeSource.cs) | 适配 IPreviewEyeSource，管理播放、焦点和程序集重载 |
| [PreviewStats.cs](../Assets/Office0/Runtime/PreviewStats.cs) 和 [GaussianViewer.cs](../Assets/Office0/Runtime/GaussianViewer.cs) | 启用选中输入，向动态 LOD 和注视圈提供统一方向，保留指标与回调 |
| [PreviewPointing.cs](../Assets/Office0/Runtime/PreviewPointing.cs)、[PreviewPointVisuals.cs](../Assets/Office0/Runtime/PreviewPointVisuals.cs) 和 [PointIndicator.shader](../Assets/Office0/Shaders/PointIndicator.shader) | 按键边沿、选点、来源统计、手柄和注视标记 |
| [ScenePoint.cs](../Assets/Office0/Runtime/ScenePoint.cs) | 原有发送接口。实现 IScenePointSink 并挂到 Point Receiver，或订阅 GaussianViewer.PointSelected，两者任选一种 |
| [UsbGazeCheck.cs](../Assets/Office0/Runtime/UsbGazeCheck.cs)、[PointingChecks.cs](../Assets/Office0/Runtime/PointingChecks.cs) 和 [PreviewCheck.cs](../Assets/Editor/PreviewCheck.cs) | 可选的头显标靶诊断、编辑器模拟按键回归、房间限时串流 |

确认命中后回调一次，提供世界坐标、原始 PLY 坐标、模型名、来源和毫秒时间戳。示例见 [README](../README.md)。保留本机回调，未实现外发协议。表面查询估算深度，尚未建立机器人地图坐标系的变换，也没有可达性或避障检查。

眼动接收仅编入 Windows 编辑器。头显回环端口为 19030，电脑通过 `adb -d forward tcp:0 tcp:19030` 分配临时端口。PC 仅连接本机回环地址。按 [独立视线协议](https://github.com/WolalaQAQ/PicoFacialBridge/blob/v0.9.0/GAZE-PROTOCOL.md) 读取有效标志和合成方向，把头显的负 Z 前向转换为 Unity 的正 Z 前向，世界变换仅应用一次。接收端比较头显时间戳的增量与本地单调时钟，等待或额外积压超过 100 ms 的样本失效。该阈值不表示端到端延迟。每秒续租，3 秒没有有效确认则更换订阅并重连。

原始协议包包含额外的眼睛开合和瞳孔字段，Unity 不使用这些字段，也不订阅 Avatar 数据。客户端不写入原始视线、眼部数据或坐标日志。仅记录状态、计数、按键事件和性能统计。USB 通道无应用层身份认证，请使用可信设备。固件或桥接版本变化后应重新验证兼容性。

## 2026-12-28 本机验证

Windows，Unity 6000.3.24f1，PICO Integration SDK 3.4.0，PICO Live Preview 1.0.5，RTX 4060 Laptop GPU，DX11，PICO 4 Pro，PICO OS 5.13.7。Map 使用 3,450,000 个高斯、二阶球谐、8° 半角、0.05 采样阈值、动态与自适应 LOD、90 Hz 目标、左眼镜像。上次 15:08 的同模型头向基线见 README。

| 项目 | 15:08 原版头向 | 18:39 USB 眼动 |
|---|---:|---:|
| 首个三秒窗口 Unity FPS | 58.9 | 54.0 |
| 后续 9 个三秒窗口平均 FPS | 89.47 | 89.34 |
| 预热后超过 21 ms 的渲染回调间隔 | 4 / 2,418 | 6 / 2,417 |
| 头显两路视频均值，每路 1920 × 1920 | 89.36 / 89.29 | 89.32 / 89.37 |
| 头显有效双路一秒记录 | 14 组 | 19 组 |
| 真实眼动确认 | 0 | 8 |
| 最低采样提交余量 | 11,355 MiB | 6,175 MiB |

房间串流自动停止。最后一个采样窗口累计 2,499 个包，其中有效 2,497 个、头显标记无效 2 个、方向异常 0 个。左右手柄跟踪与射线命中均有记录，佩戴者确认此次 8 次均为眼动选点。此轮没有按扳机。15:08 原版有左右扳机确认记录。两次视角与运动未严格配对，头显统计仅覆盖可用窗口。不能从短测推断长时稳定性、眼动空间精度或画质无损。

18:34 的可选标靶验证中，佩戴者看到青点跟随眼睛。2,225 包中 2,222 个有效，旧版要求头部相对起始方向小于 4°，综合判定 1/9，未通过。随后将跟随与头稳分开统计，未重测，未执行校准或修正视线。18:39 实机测试后补充了双色标记、按键日志和同帧优先级，最后这些更改只在编辑器模拟验证，未再次上头显。

本机记录位于 `Evidence/UsbGaze-20261228-1839/` 下的 `host.log`、`device.log` 和 `simulated.log`。18:50 编辑器离屏画面在 `Evidence/Points-20261228-185047-916/selection.png`。这些文件只保存在本机，不随代码提交。

## 可重复验证

- 在 Unity 选 **3DGS → 验证选点（模拟手柄）**。本次 9 次模拟回调通过，覆盖双手、坐标回算、长按、断线、重连、同时按键和未命中，不会调用正式发送接口。
- 选择 **当前房间 · 限时串流 30 秒** 可复测。用 **LIVE_BUTTON** 核对按键边沿，**LIVE_POINT** 核对最终来源，**LIVE_USB** 与 **LIVE_XR** 核对数据和帧率。日志在 `%LOCALAPPDATA%\Unity\Editor\Editor.log`。九点跟随仅供诊断，无须先运行。
- 可选的离线检查从项目根目录执行。两个脚本只编译测试程序，不启动第二个 Unity 编辑器。其他安装路径可传 `-EditorData`。实机独占诊断需先停止 Play，再给第一个脚本加 `-Device`，它会订阅约 10 秒。

```powershell
./Tools/Test-UsbGaze.ps1
./Tools/Test-PreviewPolicy.ps1
```

本机通过解码、分包、过期、续租、重连、退订、内存保护、索引、百万次抽样一致性和帧率反馈检查。安装包 SHA-256 为 `377fcd71468c616c3e4bb9bbc0d4ea1554321e59a894f6186403cbacda6dec63`。
