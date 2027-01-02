# RGB-D 实时高斯地图服务部署

地图和视频使用两条独立 TCP 连接。GSP2 默认传高斯参数，GSV1 传同一输入的彩色图与 16 位深度图。Unity 在渲染电脑本地计算自由视角，PICO 通过原来的 Live Preview 接收双眼画面。模拟与实机共用建图和发布接口。独立静态模式可加载 PLY，实时服务不读取预制模型。

## 先选接线方式

| 设备 | 相机直连建图机 | 机器狗 + 云端建图 |
|---|---|---|
| 机器狗 / 机载电脑 | 可省略 | USB 接 RealSense，运行 camera_relay.py，监听 47651 |
| 建图电脑 | USB 接 RealSense，运行 map_server.py 的 realsense 模式 | 运行 map_server.py 的 upstream 模式，主动连接机载电脑 |
| 渲染电脑 | Unity 连建图电脑的 47652 和 47653 | 同左，云端电脑须能连接机载电脑 |
| PICO | 通过现有 PDC / Live Preview 接收本地 Unity 双眼视频 | 同左 |

默认端口可改。建议三个节点加入同一可信虚拟专网。服务仅提供单向 TCP 数据，未内置身份验证和加密。默认仅监听 127.0.0.1。多机使用时，绑定本机的专网 IP 并限制可访问的对端。不要把端口直接开放到公网。若机器狗只有出站网络，先用专网或隧道解决建图机到相机的可达性。

## 部署到建图电脑

解压服务包 **GaussianStream-Server.zip** 或复制仓库内的 `Tools/GaussianStream`。下文在有 `map_server.py` 的目录执行，使用 Python 3.12 虚拟环境。默认 `--mapper fusion` 只依赖 CPU 建图环境。选择 `--mapper gpsslam` 的建图机另需 GPU 和原生训练器。两种模式都可以脱离 Unity、Studio 和预制 PLY 运行。请将示例中的专网 IP 换成实际地址。包内 README.md 给出独立启动命令，以下 C 节针对 Unity 源码目录。校验下载包时，在 Linux 运行 `sha256sum -c GaussianStream-Server.zip.sha256`，Windows 运行 `Get-FileHash .\GaussianStream-Server.zip -Algorithm SHA256` 并与校验文件对照。

```bash
python3.12 -m venv .venv
source .venv/bin/activate
python -m pip install -r requirements.txt
python -c "import cv2,numpy,PIL; print(cv2.__version__,numpy.__version__,PIL.__version__)"
```

Windows 可用 `py -3.12 -m venv .venv` 和 `.\.venv\Scripts\Activate.ps1`，或在后续命令中用 `.\.venv\Scripts\python.exe` 代替 python。已在开发电脑上验证 Python 3.12.4、NumPy 2.3.2、Pillow 12.2.0、OpenCV headless 5.1.0.95 和 pyrealsense2 2.59.2.11152 的导入。后两项在本工程的 `UserSettings/CameraRuntime`，由 Unity 本机建图启动器按需加入模块路径，未打包进服务。

### A　RealSense 插在建图电脑

相机连接主机要有 librealsense 的 Python 接口。能安装对应架构 wheel 的机器上执行以下命令。枚举为 0 时先检查 USB、供电、驱动、访问权限和相机占用。

```bash
python -m pip install pyrealsense2
python -c "import pyrealsense2 as rs; print([d.get_info(rs.camera_info.serial_number) for d in rs.context().query_devices()])"
python -u map_server.py --source realsense --bind 10.42.0.20 --shape 640 480 --sensor-fps 30 --fps 12 --batch 12 --preview-fps 10 --max-points 1000000
```

如果设备只提供 SDK 的 system_time 帧时间，程序会报告警告。只有两幅图像时钟域相同、时间差不超过半帧、时间和各自帧号递增时才接受。系统时间配对不能保证曝光时刻同步。要求设备时钟时，在 USB 采集进程加 `--device-clock-only`。时钟域定义与单位见 [RealSense SDK 的 rs_frame.h](https://github.com/realsenseai/librealsense/blob/master/include/librealsense2/h/rs_frame.h)。

D435i 启动时默认等待约 0.8 秒的有效图像对稳定曝光，再从帧 0 开始建图。USB 主机上的 `map_server.py` 和 `camera_relay.py` 都支持 `--warmup-seconds`，0 关闭，范围为 0 至 3。日志 `warmupPairs` 记录预热用掉的帧对数。此时间不计入融合帧数，但包含在程序首次启动到末图的耗时内。遇到 tracking lost 请查看日志中的 reason，原始图像仍可查看。重新对准有纹理和有效深度的起始区域，可尝试恢复跟踪。

多台相机附加 `--serial 序列号`。初次调试建议相机保持水平静止，对准有层次、有纹理的物体，看到首图后再慢移。若相机接在运行 Unity 的这台电脑，可直接在实时组件选「本机建图 · RealSense USB」。此时 Unity 自动管理本机服务、端口和退出，不要再单独打开同一台 USB 相机。

### B　RealSense 插在机器狗的 Jetson 或机载电脑

机载端只需相机 SDK、NumPy 和 Pillow。Jetson 的 SDK 绑定必须与本机 JetPack、CPU 架构及 Python 匹配。若没有相容的 pyrealsense2 wheel，请使用机载端已有的可导入 pyrealsense2 的 Python 环境或为它编译匹配绑定。下列命令假定该环境已能枚举相机。

机载端的专网地址示例为 10.42.0.10。

```bash
python -m pip install numpy Pillow
python -u camera_relay.py --bind 10.42.0.10 --port 47651 --shape 640 480 --fps 15
```

云端建图机的地址示例为 10.42.0.20。先启动机载端，再在建图机执行以下命令。需要留日志时可将标准输出和标准错误一起写入文件。

```bash
python -u map_server.py --source upstream --camera-host 10.42.0.10 --camera-port 47651 --bind 10.42.0.20 --port 47652 --preview-port 47653 --fps 24 --batch 8 --preview-fps 20 --stride 7 --voxel-mm 16 --max-points 1000000
```

`READY`、`VIDEO_READY` 表示端口开始监听，不能据此认定相机和地图已经可用。检查 `calibration`、`integrated`、`map rev`，再检查 Unity 收到同一会话的视频及地图。相机联机时默认连续运行。有限采集完成会释放 USB 或断开到中继的连接，日志出现 `source released`。服务仍保留最后的完整地图及图像对供重连。独立运行的机载中继需另外停止。按 Ctrl+C 正常关闭服务。机载连接意外断开后最多重试 3 次，仅恢复同标定、同会话且时间递增的输入。断网期间相机若已大幅移动，轨迹仍可能失跟。若 GSV1 图像对损坏，先丢弃该不完整包并重连。若会话或标定改变、重试耗尽、时间倒退，或里程计无法恢复，请重新启动建图服务并在 Unity 中重新 Play。相机服务和地图服务各自只运行一份。

### C　在一台电脑验证独立发送端

从工程根目录开一个 PowerShell。与接真机一样使用 TCP 接收。直接用 Office0 输入时，服务等待 Unity 连接后读取数据，结束后保留末图等候客户端，按 Ctrl+C 退出。

```powershell
$inputDir = (Get-Content UserSettings/Office0Rgbd.txt -Raw -Encoding UTF8).Trim()
py -3.12 -B -u -X utf8 Tools/GaussianStream/map_server.py --source office0 --rgbd-dir "$inputDir" --fps 12 --batch 12 --frames 2000
```

想同时模拟机器狗与云端，先停掉上述服务。第一个终端保留 `$inputDir`，执行下行。中继不读取位姿。

```powershell
py -3.12 -B -u -X utf8 Tools/GaussianStream/camera_relay.py --rgbd-dir "$inputDir" --fps 8
```

第二个终端从工程根目录执行下行。开发电脑已有独立的 OpenCV 目录，其他机器用已配置好的虚拟环境即可。测试限制为 144 对被建图端读取的帧，正式实机连续采集时去掉 `--frames`。有限输入用完会关闭相机连接，若建图端还未达到设定帧数则报告断流。需要逐帧覆盖全部 2,000 帧时用直接 Office0 模式。

```powershell
$env:PYTHONPATH = "$PWD/UserSettings/CameraRuntime"
py -3.12 -B -u -X utf8 Tools/GaussianStream/map_server.py --source upstream --camera-host 127.0.0.1 --fps 14 --batch 8 --frames 144
```

## 启动 GPS-SLAM

**本机 Unity**　给 Office0 或 RealSense 选择 `GPS-SLAM · GPU 训练`，第一次用「选择 GPS-SLAM」指定仓库根目录，配置仅保存在 `UserSettings/GpsSlamRoot.txt`。未设本机目录时读取环境变量 `GPS_SLAM_ROOT`。本机按钮自动使用回环地址和空闲端口，勿同时手动启动同一相机或 GPU 任务。算法和输入在停止播放后切换。默认仍为轻量级，训练失败不会自动改用 CPU。

**建图机依赖**　使用支持实时二进制输入、`LIVE_POSE`、`LIVE_MAP` 和 `PROGRESS` 的统一版 GPS-SLAM，开发机版本 `dd2a4e8`。仓库下应有 `configs/release/replica/office0.yaml` 和 `build/windows/slam_trainer.exe`。Windows 运行库默认在该仓库的同级目录 `runtime/win` 下，含 `cuda/bin`、`libtorch/lib`、`opencv/build/x64/vc16/bin`。可设置 `GPS_SLAM_RUNTIME` 覆盖运行库根目录，或将 DLL 目录放在 PATH。已有编译环境时，在这个版本的 GPS-SLAM 根目录运行 `py -3.12 -B windows/build.py all 2` 可重建训练器。Linux 端预期可执行文件为 `build/slam_trainer`，也可用 `GPS_SLAM_TRAINER` 指向同协议的可执行文件。Linux 需自行准备匹配的 CUDA、LibTorch、OpenCV 等原生依赖，本轮只实测 Windows。服务包不分发原生训练器和运行库。

在解压目录的 PowerShell 中准备环境。下例使用已激活的 Python 环境。选 USB 时还要在相机所在机器安装 pyrealsense2。已有机载中继时，建图机不必连接 USB。

```powershell
python -m pip install -r requirements.txt -r requirements-gpsslam.txt
$env:GPS_SLAM_ROOT = (Resolve-Path '..\GPS-SLAM').Path
nvidia-smi --query-gpu=index,name,memory.free --format=csv
```

将上面的相对路径换为实际路径。也可在下列命令加 `--gps-root "仓库路径"`。以下三条命令每次只运行一条，Office0 样例目录为 `input`，相机中继地址按 B 节填写。

```powershell
python -u map_server.py --mapper gpsslam --source office0 --rgbd-dir "input" --frames 48 --fps 12 --batch 12
python -u map_server.py --mapper gpsslam --source realsense --sensor-fps 30 --shape 640 480 --fps 12 --batch 12 --frames 48
python -u map_server.py --mapper gpsslam --source upstream --camera-host 10.42.0.10 --camera-port 47651 --bind 10.42.0.20 --port 47652 --preview-port 47653 --fps 12 --batch 12
```

默认监听 `127.0.0.1`。跨机时加 `--bind 建图机专网地址`，Unity 选择 TCP，连接该地址的 47652 和 47653。Office0 或有限帧模式等待地图接收端连接再开始。去掉 `--frames 48` 时，Office0 读取全部帧，实机持续采集。GPS-SLAM 不接受 `--tracking dataset` 或 `--tracking odometry`。

| 面板与命令行 | 默认值和语义 |
|---|---|
| 优化预设 `--gps-preset` | quick 每轮 14 次，balanced 36 次，detail 50 次。新增高斯预算依次为 10000、16200、21500。更高档位会增加 GPU 占用和延迟 |
| 优化间隔 `--batch` | 12。第 13、25、37…帧优化，有限序列最后一帧也优化。首帧只初始化，至少需要两帧。连续采集中按停止是取消，不会为尚未优化的尾段伪造末图 |
| 输入帧率上限 `--fps` | 12。采集单线程预取最多 4 对，训练顺序消费。满时施加背压。实时设备或中继可跳过尚未读取的物理帧。`maxSourceGapMs` 记录交给训练器的相邻源时间戳最大间隔 |
| GPU 编号 `--gps-device` | 0。按建图机 NVIDIA 编号选择。每个 GPU 在同一用户临时目录下限一个本服务训练进程 |
| TSDF 块数 `--gps-blocks` | 98304，约 384 MiB 体素池。范围 16384–262144 且为 16 的倍数。体素边长 7 mm，块池容量控制可覆盖范围 |
| 关键帧颜色 `--gps-rgb` | uint8 或 float32，默认 uint8，存放在 CPU 端。关键帧深度保持 float32 |
| 接收高斯上限 `--max-points` | 服务默认 100 万，原生 LIVE_MAP 本身最多 300 万。超限直接停止，不抽样、不降低分辨率 |

**内存提示与回收**　启动前和训练期间记录提交余量、RAM 和显存。低于建议值时输出 warning，不主动停止实时流程。训练进程每 0.2 秒检查并记录提交与 RAM，读取完整地图前仍会记录预计临时空间。高斯数量上限、协议合法性、TSDF 块池、显存读取失败和原生分配失败仍会停止当前任务。远程相机和 RealSense 读取支持停止信号，停止建图时会主动关闭输入连接。运行目录临时创建，正常退出后释放。Windows Job 管理本次训练子进程。不会写入旧模型、保存相机图像或自动导出新的 PLY。

**确认算法和结果**　`gps_start` 记录训练器和参数，`gps_ready` 表示原生训练器握手成功。`gps_update` 是优化确认，`trainer` 包含实际导出版本、输入帧号、时间戳和空间分块耗时。`gps_progress` 的 done 和 mapped 为从 1 开始的处理数与最近一次导出对应的帧数，input 为源帧号。`gps_finished status=complete` 表示有限序列完成。相机发生跟踪中断或单步跳变超过 0.30 米、25 度时，已有完整地图会以 `partial` 标记结束。首版之前中断则没有地图可保留。先稳定相机、确保有远近不同的静止物体，再重新开始。此模式没有跨会话重定位。

## Unity 接收与 PICO

在新的渲染电脑上使用带 Tk 的 Python 3.12，默认启动器是 py.exe。只连接 TCP 并看 RGB-D 窗口时安装 NumPy 和 Pillow 即可。若要在这台电脑上运行里程计，请装 requirements.txt 中的 OpenCV，直连 RealSense 时另装驱动及 pyrealsense2。若使用虚拟环境，将 Unity 的「Python 路径」指向它的 python.exe。

```powershell
py -3.12 -m pip install numpy Pillow
py -3.12 -c "import numpy,PIL,tkinter; print(tkinter.TkVersion)"
```

多机部署在网络连通性排查时，可以从渲染电脑运行 `Test-NetConnection 10.42.0.20 -Port 47652` 和 `Test-NetConnection 10.42.0.20 -Port 47653`。该检查会产生实际连接，可能触发有限回放提前开始。做有限回放前先重启已探测过的服务。

1. 用 Windows 上的 Unity 6000.3.24f1 打开原工程。在 Office0Stream 场景选 **Gaussian Scene**。旧场景若只有 Viewer 可用 **3DGS → 添加独立的静态和实时组件**。编辑模式勾选 **Live Gaussian Source**，保持 Gaussian Viewer 启用。勾选 **Static Gaussian Source** 会切回静态对照。
2. 选 **连接发送端 · TCP**。主机填建图机地址，多机示例填 `10.42.0.20`，单机填 `127.0.0.1`。地图 TCP 端口 47652，勾选「电脑显示原始 RGB-D」，视频主机留空，视频端口 47653。Python 可留空使用 py.exe -3.12 或选能导入 NumPy、Pillow、Tk 的解释器。仅接地图的 C# 客户端无需 Python。
3. 初次点 **电脑演示 · 不启动头显**。在 Game 拖动视角，用 WASD、Q/E 自由移动，R 复位。P 仅暂停地图显示，网络接收继续。恢复时优先使用最新完整版本。相机窗口显示彩色、伪彩深度、中心深度、帧号、发送时最新地图版本。该版本可覆盖多帧，不代表这一帧已写入当前可见地图。
4. 电脑预览通过后退出 Play，连接 PDC 与 PICO，保持原有眼动桥和手柄设置，点击顶部 **▶**。头显接收电脑按双眼位姿绘制的视频。原始 RGB-D 留在电脑窗口。B/Y 用当前视线选点，扳机用手柄射线选点，A 复位。还没有把选点自动发送给机器狗执行的命令。
5. 输入上限是整图硬限制。实时默认 100 万，静态默认 400 万，范围 1 到 400 万。静态超限拒绝整份加载，新资产导入还有独立 Vertex Limit。远端和 Unity 最好采用相同上限。实时超限时保留上个有效地图并报错，服务端超限会终止本次建图。它不会自动降低地图质量或腾出旧区域。长距离任务请接入带分区或淘汰策略的建图后端。

### 本机 Office0 帧源

本机选 `input` 这一级，含 `camera/frame000000.jpg`、`depth/depth000000.png` 和默认的 `camera/pose000000.txt`。目录记录在 `UserSettings/Office0Rgbd.txt`，也可用 `ROOMXR_OFFICE_RGBD`。分辨率 1200×680，fx=fy=600，cx=599.5，cy=339.5，深度除以 6553.5 得米。默认用数据集 c2w，首帧位置和水平朝向定义地图基准。勾选「用 RGB-D 估计位姿」或添加 `--tracking odometry` 后使用与 USB、机载中继相同的视觉里程计。此时不读轨迹，第一帧有效相机定义原点，没有独立重力方向。

## 采集、建图与传输分别做什么

- **采集**　RealSenseSource 从设备读取 RGB8、Z16、彩色内参和深度比例，按 SDK 返回的同域时间检查帧对，跳过缺帧、乱序以及时间差超过半帧的帧对。深度对齐彩色。固定相机到机身后，另测相机与机器狗 base_link 的刚体外参。内置服务没有融合机器人姿态、IMU、雷达或外部定位。要求提供符合针孔模型的已配准图像，残余镜头畸变需要在输入端校正。
- **轻量建图**　MappingPipeline 输入 RGB、光轴深度、内参、时间戳和可选位姿。没有外部位姿时由 OpenCV 特征跟踪和 PnP 估计运动。跟踪失败会跳过融合，视频继续。首图需要有效深度和位姿。内置 CPU 算法按交错像素格反投影，估计法线，拒绝跨深度突变的邻域，再按体素融合颜色和几何。重复观测后收窄高斯覆盖范围。颜色使用 SH 的常数项。没有可微训练、全局回环、可靠的跨场景重定位或移动物体剔除。
- **原生 GPU 建图**　GpsSlamMapper 向同一训练器传输逐帧图像。Office0 和中继复用编码字节，USB 直连的 RGB8 和 Z16 在本机训练管道中使用无损 PNG。按实际内参、宽高同步设置 READER.depth_scale 与 PIPE.stream_depth_scale。训练器独立跟踪并执行 TSDF 融合和局部高斯优化。Office0 可用首帧方向摆正 Unity 房间，后续 GT 不参与训练。真机在首帧相机坐标系中工作，未接入 IMU 重力方向。完整高斯通过 TrainerBridge 分块发布。
- **数据上行**　相机中继先用 GSC1 小端 `<4sII5d` 给出宽、高、fx、fy、cx、cy、深度单位数/米，再发送 GSV1 图像对。相机和服务器采用最新完整帧策略，慢时允许跳过中间帧。机载端不计算高斯。
- **数据下行**　GSP2 发送三维高斯参数，第一版全图，后续替换变化的空间块。GSV1 独立发送 RGB-D。两条下行用相同会话 UUID。视频可在首张地图前显示，错会话会拒绝显示。彩色为原有 JPEG 或相机 RGB 编成的 JPEG 质量 85，深度为 16 位 PNG。伪彩仅用于观看。不会向头显发送整张高斯参数表。
- **本地渲染**　Unity 在后台接收并检查地图，按块合并并展平，双缓冲分帧上传到独显，排序并按当前视角投影、混合和绘制。选点索引与可见模型一起切换。原始视频由独立进程显示，慢时只保留最新帧。关闭视频不影响地图。动态 LOD、注视区域优先、眼动、手柄和静态对照仍走原渲染与交互组件。

## 更换建图算法

### 本机注册或外部 TCP

**已有独立建图程序**时，直接用下方的导出回调，在 Unity 选择“连接发送端 · TCP”。如果算法需要自定义启动参数、不同 Python 环境或在另一台电脑训练，也可以独立启动服务。无需修改 Unity 或让两个进程同时打开相机。

**复用本项目的 Office0、USB、机载中继输入**时，按以下方式注册一个 Python 后端。内置参考实现是 `app/fusion_mapper.py` 和 `app/gpsslam_mapper.py`。

1. 在 `app/` 下新增模块，按下表实现接口。在 `app/map_server.py` 中导入类并加入 `MAPPERS`，例如 `MAPPERS["my_mapper"] = MyMapper`。名称区分大小写，首字符为英文字母，其余可含英文字母、数字、下划线和短横线。示例名仅供说明。
2. 从服务目录运行 `python map_server.py --mapper my_mapper --help`。只有公共参数和所选算法的专用参数可用。不同后端可以有同名专用参数，各自设置默认值。未注册的名称或混用其他算法的参数会报错。
3. 在 **Live Gaussian Source** 选择本机 Office0 或 RealSense，建图算法选 **其他 · 已注册算法**，填入 `my_mapper`。运行时 Unity 只传注册名和公共选项，如数据源、输入帧数、帧率、发布间隔和上限。请给算法专用参数提供默认值，额外依赖安装到所选 Python 环境。内置的 fusion、gpsslam 仍直接使用各自面板。
4. 将新增模块纳入 Git 后重新打包。打包脚本会保留 `app/` 下受 Git 管理的 Python 子包目录，未跟踪的试验脚本不会随包分发。权重和本机配置单独部署。Unity 的 TCP 接收、上传、渲染、选点都无需修改。

| 后端入口 | 职责 |
|---|---|
| `options(parser)` | 静态方法，注册算法专用参数。通用参数由服务提供。重型依赖在真正使用时导入 |
| `configure(args)` | 静态方法，检查参数并设置 `args.tracking`。可选 `dataset`（仅 Office0 提供位姿）、`odometry`（后端调用里程计）或 `internal`（后端自行跟踪） |
| `__init__(source, state, video, args)` | 从 `source.calibration` 取内参和每米深度单位。使用已有 `state` 和可为空的 `video`，共享同一会话 |
| `run(source, fps, stop)` | 读取 `source.read()`，按上限节流，响应停止事件。有限输入用 `getattr(source, "total", args.frames)` 取长度，0 表示连续。通过 `TrainerBridge` 或 `MapState` 发布。有效末图调用 `state.finish()`，提前中断且已有地图用 `state.finish(partial=True)`。相机和监听器由服务关闭 |

本机算法可选用 Python logging 的 INFO 级别输出 `mapper_progress done=24 total=live rev=4 fps=11.2 inputGaps=0 tracking=ok`。有限流的 total 填总帧数，失跟时用 `tracking=lost`。Inspector 和日志窗口共用 `MapperProgress` 解析。TCP 客户端按协议判断进度和结束，不依赖发送端的文字日志。

**算法只需提供相机帧和高斯更新。** 输入回调用 `bridge.on_input(step, frame)`。地图回调按算法的输出类型，选择下表中的一种。两者不必同频。Unity 保持「连接发送端 · TCP」，接口不启动训练器，不打开相机，不依赖工作台。

| 建图器能给什么 | 接口 |
|---|---|
| 完整数组，位置、透明度 logit、对数尺度、旋转、球谐 | `bridge.publish(step, *pack_gaussians(xyz, logits, log_scales, wxyz, sh))` |
| 完整数组，已有透明度和米制协方差 | `bridge.publish(step, *pack_covariance(xyz, alpha, covariance_m2, sh))` |
| 已有稳定块 ID | `bridge.publish_blocks(step, blocks)`，第一次交全部非空块，随后只交替换块和删除 ID |
| 已有打包数组 | `bridge.publish(step, centers, packed)`，布局见线格式 |
| 已有时间戳和块管理，无须匹配训练步骤 | 直接用 `MapState.publish_snapshot`、`publish_delta` 和 `RgbdServer.publish_input` |

### 两个回调的最小例子

下例由现有建图程序持有相机和训练状态。将 `on_input`、`on_map` 注册到自己的采集和导出回调。已有自己的命令行、线程模型或任务调度时，可直接复用它们。地址、端口、内参、出生点、上限和结束时机由调用方提供。若训练器已打开 USB 相机，不要再启动 map_server.py 打开同一设备。

```python
from app.gaussian_stream import MapState, StreamServer, pack_covariance
from app.rgbd_stream import RgbdServer
from app.trainer_bridge import TrainerBridge

def expose(bind, map_port, video_port, pose, calibration, point_limit, run, shutdown):
    state = MapState(pose, max_points=point_limit)
    with StreamServer(state, bind, map_port, protocol="gsp2", announce_camera=True), \
         RgbdServer(state.session, bind, video_port) as video:
        bridge = TrainerBridge(state, video, calibration)

        def on_map(step, xyz, alpha, covariance_m2, sh):
            bridge.publish(step, *pack_covariance(xyz, alpha, covariance_m2, sh))

        run(bridge.on_input, on_map)
        if state.revision:
            state.finish()
        shutdown.wait()
```

`run` 代表你们的建图入口。它在接收相机输入时调用 `on_input(step, frame)`，在一版高斯已完成后调用 `on_map(step, ...)`。所有导出写入后再结束会话。若上游已能输出变化块，可以将上面 on_map 的内容替换为以下形式。每个会话选用一种发布方式，避免手动块 ID 和自动分块 ID 冲突。

```python
from app.gaussian_stream import Block, Tag

def send_changed_blocks(bridge, step, changed, removed_ids, base_revision):
    blocks = [Block(block_id, centers, packed) for block_id, centers, packed in changed]
    blocks.extend(Block.delete(i) for i in removed_ids)
    if blocks:
        return bridge.publish_blocks(step, blocks, tag=Tag.CORRECT, base_revision=base_revision)
```

### 输入和输出的约定

- `app.frame_source.Calibration((fx, fy, cx, cy), units, width, height)` 使用彩色内参，units 是每米深度计数。`RgbdInput(frame_id, timestamp_us, rgb, depth)` 的 RGB 为 uint8 H×W×3，配准深度为 uint16 H×W。可附上同一帧的 `jpeg=` 和 `png=` 复用编码。
- 输入 step、帧号、微秒时间戳各自递增。地图 step 填最后实际纳入的输入，允许小于最新采集 step。一个输入可按顺序发布多次优化，早于已发布 step 的结果会被拒绝。默认保留 128 个输入的帧号和时间戳，无需保留视频历史。用 `history=` 适配算法延迟。视频的 rev 是发图时最新地图版本，匹配来源要核对地图的源帧号、时间戳和会话。
- XYZ 单位米，右、下、前。alpha 是 [0,1]，协方差用平方米，形状为 N×3×3 对称矩阵或 N×6，顺序 xx、xy、xz、yy、yz、zz。原始优化参数用 logit、对数尺度和 wxyz 四元数。SH 是 N×K×3，DC 在前，K 可用 1、4、9，实时最多保留 SH2。只有 [0,1] RGB 常量时可用 `sh = ((rgb - 0.5) / 0.2820947918)[:, None, :]`。GSP1/2 都按原有半精度布局传递形状与颜色。
- `app.gaussian_stream.Pose` 指定对齐和出生点，首帧光学坐标为地图坐标时可用 `app.frame_source.IDENTITY`。整体坐标基准重置后要新建会话。选点转到机器狗机身坐标还需要机身定位和相机外参。
- 导出使用同一时刻的 NumPy 数组。GPU 张量需先 detach 并传到 CPU。每会话用一个串行发布者。整图必须完整非空，传视野内子集会删除其他区域。`FullMapPublisher` 默认按 0.4 米划分空间块，`cell_metres=` 可调。完全相同的导出和仅重排不产生新版本。若训练持续修改全部点，流量仍可能接近发全图。
- 直接调用 `MapState` 时，`source=(frame_id, timestamp_us)` 表示整张地图最后纳入的帧。修正旧区域时仍填当前最新纳入帧，不能改填被修正区域第一次出现的帧。允许同一对值重复优化。新一帧的帧号和时间须同时递增，未知来源不会重置上次已知来源。重启时钟或改变对齐和出生点，请创建新会话。Unity 在遇到来源倒退或同会话更新快照改变对齐时保留现有地图，重新连接以获取有效快照。
- 手动分块须使用稳定 ID。跨格移动时将旧块、新块和必要的 `Block.delete(id)` 一起交付。用 `base_revision` 拒绝过时编辑。合并待发版本时保留自最后一次发布以来全部变更和删除。

### 可选的 GPS-SLAM 适配器

只有已有统一训练器的二进制 `LIVE_MAP` 导出使用 `gpsslam_adapter.py`。通用传输层不导入该模块。已核对的导出来自 GPS-SLAM 提交 `dd2a4e8` 的 `slam/live_rgbd.cpp`。在现有输入进程写入第 i 对图像前调用 `bridge.on_input(i + 1, frame)`。标准输入编号从 0 开始，标准输出的 `LIVE_POSE` 和 `LIVE_MAP` 使用从 1 开始的已处理帧数。下例放在已有的二进制读取器解析 `LIVE_MAP step count` 后，不要启动第二个读取器。它没有内置版本或单位字段，须显式声明源布局和单位。

```python
from app.gpsslam_adapter import LIVE_MAP_LAYOUT, live_map_bytes, unpack_live_map

def on_live_map(bridge, step, count, buffered_stdout):
    limit = bridge.state.max_points
    size = live_map_bytes(count, limit)
    payload = buffered_stdout.read(size)
    if len(payload) != size:
        raise EOFError("short LIVE_MAP")
    arrays = unpack_live_map(count, payload, limit, layout=LIVE_MAP_LAYOUT,
                             covariance_unit="cm2")
    return bridge.publish(step, *arrays)
```

该布局前段为按 1024 行补齐的 float32 XYZA，后段为按 256 行补齐的 float16 属性。透明度已做 sigmoid，中心为米。源协方差的单位是平方厘米，以对角元最大值 s 归一化并写入米制尺度 `sqrt(s) × 0.01`。27 个 SH 系数按原序保留。使用平方米的其他算法请直接调用通用 `pack_covariance`。训练器若输出 `LIVE_PARTIAL` 或异常，保留最后有效版本并报告截断。

网络写入与发布分线程。每客户端只有一个正在发送的数据包，发送端维护最新快照和最近一次增量。GSP2 对落后的同一连接保留已发送的块 ID，按最近变化版本计算累计增量，包含期间删除的旧块。若只有新增后又消失的临时块，重发当前最小块推动版本号。模拟有一个 50,000 点大块和一个单点小块的场景时，此类追赶从 1,800,172 B 降到 104 B。跨过全图替换、累计增量无优势或新连接时发送当前完整快照。GSP1 无连续基准时始终回退到快照。默认最多 4 个客户端、心跳 1 秒、单包发送时限 10 秒。Unity 的单次读取连续 15 秒没有数据才触发超时。它与服务端限制整个包的发送耗时不同。接收端连续无进展最多重试 5 次。断线保留屏幕上的完整地图。开始新一轮任务请重新创建 MapState 和监听器。完成包终结当前播放的输入，末版仍可浏览。

## GSP1 与 GSP2 线格式

`map_server.py` 默认 GSP2，可显式添加 `--protocol gsp1` 为旧 Unity 客户端服务。直接调用 Python 的 StreamServer API 时默认保持 GSP1，传 `protocol="gsp2"` 开启新版。每个监听端口固定一种协议，客户端按起始标记自动识别。需要同时服务两代客户端时可在同一 MapState 上监听两个不同端口。

按 TCP 字节流连续读取。固定头为小端 `<4sHH16sIIII`，共 40 字节，无额外填充。UUID 采用 Python `uuid.bytes` 的 16 字节顺序。

| 字段 | 说明 |
|---|---|
| magic | ASCII `GSP1` 或 `GSP2` |
| kind | 1 快照、2 增量、3 完成、4 心跳 |
| tag | 地图包为 0 普通、1 扩图、2 补扫、3 修正。GSP2 完成包为 0 正常、1 提前中断。GSP1 完成包仍发 0，旧接收端只能知道已结束 |
| session | 16 字节非零 UUID。每次新建图重新生成 |
| revision / baseRevision | 正整数版本，最大 2,147,483,647。快照基准为 0。增量必须以接收方当前版本为基准。GSP1 只能加 1，GSP2 累计增量可跨多版。完成和心跳两字段都等于当前版本。等待首次定位时可以发送 0 / 0 心跳，供视频通道识别会话 |
| blockCount / payloadBytes | 不含固定头。单版最多 65,536 块。完成、心跳都为零块和零字节 |

GSP2 快照和增量紧随固定头增加 20 字节 `<QQI`，依次是最后成功纳入的帧号、该帧源时间微秒、本次新增和替换块的总点数。前两个字段的未知值为 uint64 最大值。该前缀计入 payloadBytes。GSP1 无此前缀。两版的完成和心跳均只有 40 字节固定头。

接下来的快照带 15 个 float32，顺序为 translation、forward、up、eye、look，各 3 个数。原始地图坐标为右、下、前，单位米。先翻转 Y，再按 Unity 世界坐标中的 forward 和 up 定向并加 translation。eye 和 look 给出世界坐标出生位置及朝向，look 要有非零水平投影。会话内保持对齐固定，禁止按每批包围盒重定位。

快照和增量主体均按块依次发送。完整格式的每块是 uint32 ID、uint32 点数 N、连续的 N×4 个 float32 和 N×36 个 float16。每点共 88 字节。前者为 XYZ 和 [0,1] 范围的 alpha。后者为归一化协方差 xx、xy、xz、yy、yz、zz，9 组 RGB 球谐系数，再加 0、尺度、0。尺度等于最大协方差对角元的平方根，归一化时除以其平方。SH0/1 补零，SH3 在传输时截断到 SH2。静态 PLY 路径仍支持 SH3。

GSP2 允许相同地图内混合完整和常数颜色块。点数字段最高位置 1 表示常数颜色，低 31 位为实际数量。前 N×4 个 float32 完全保留，随后 N×10 个 float16 依次为六个协方差分量、DC 的 RGB 和尺度，共 36 B/点。仅在可省略的字段每一位都是零时使用。接收端恢复原有 88 字节布局供渲染。删除块标志必须为 0。观察到非零高阶 SH 的块仍按每点 88 B 发送。两版协议的精度边界均为 SH2 和上述线格式，不能把对 GSP1 的无损还原理解为对原训练张量无损。

同一版每个 ID 只能出现一次。N 为零仅允许在增量中删除已有块。非零块整块替换或新增。整版校验成功后才生效，不能删成空图。缺少基准会重新连接，重复版本不覆盖当前状态。地图与视频通道不回传视线、头部姿态或选点。实验记录可另行启用单向 UDP 镜像。选点仍经原有 IScenePointSink 对外提供 MapId、MapFrame 和世界、模型坐标，MapFrame 表示当前显示的地图版本。

## GSV1 图像对与运行日志

视频固定头为小端 `<4s16sQQIdII` 共 56 字节。依次是 GSV1、UUID、帧号、采集时间微秒、发布图像时的地图版本、深度单位数/米、JPEG 长度、PNG 长度，后接原始 JPEG 字节和单通道 16 位 PNG 字节。版本 0 表示尚无关联地图。时间戳使用输入源时基，不可直接跨主机作单向时延。GSP1、GSP2、GSV1 和 GSC1 都是项目协议。视频头单帧上限 JPEG 12 MiB、PNG 8 MiB，长边至多 2560，短边至多 1440。

运行时的动态状态面板按行显示发送、接收、绘制、原始画面和最近事件。细节记录在 Unity 根目录下。

| 位置 | 看什么 |
|---|---|
| Logs/LiveSessions/*.host 与 *.log | 静态或实时、当前高斯与上限、串流和输入状态 |
| Logs/GaussianStreams/会话/sender.log 或独立服务的标准输出 | source / pose、内参、帧数、inputGaps、lost、变化块、TCP 发送 |
| 同一会话的 receiver.log | 收到的版本、合并、上传、绘制提交和 end 汇总 |
| 同一会话的 video.log | 视频是否在线、原始帧号、接收和显示数、关闭状态 |

`inputGaps` 统计建图器连续收到的相机帧号之间的跳号，无法检测传感器在分配帧号前丢弃的帧。`lost` 表示输入已到、位姿估计失败而未融合。`noDepth` 表示有位姿但没有可用于融合的深度像素。`upstreamSkipped` 是跳过的中间版本数，累计增量仍保留所有必要变化。`merged` 与 `superseded` 是客户端跳过的中间地图状态。原始视频窗口可独立限帧。只有接收、应用和绘制统计一致时才可说逐版提交。末版应有 `end=complete` 和 `lastDrawn=revision`。绘制提交不保证头显已显示该帧。

视频的 `FRAME` 只定期输出。有限流结束时看 `video.log` 的 `CLOSED`。预览进程会等待最后已收图像显示，并在有目标时等到目标源帧或更新帧，最多等 2.5 秒。`result=drained` 表示窗口已完成这一步。隔离渲染测试还会核对 session、last、timestampUs 与末图完全一致。失跟或无深度时，相机可以先于有效地图结束，二者的最后源帧可能不同。

相机预览收到更大帧号、时间却未递增的图像时，保留最后有效画面，`CLOSED` 的 `clockErrors` 统计这类异常。遇到会话切换，Unity 先通知旧窗口退出，逐帧查询并启动最新会话，忽略旧进程迟到的结束回执。等待相机初始标定和读取图像期间都可取消。GPS-SLAM 失跟产生的 `partial` 和正常完成共用视频收尾逻辑，界面仍标明提前中断。

**定位延迟**　按 session 和 revision 匹配两端日志。地图的 input 和 timestampUs 标识最后纳入帧，GSV1 的 id 和 timestampUs 标识当前图像。publishMs 是打包和发布，发送端 ms 包含网络写入等待，rawBytes 是本次更新按 GSP1 完整格式发送的等效字节数。接收端 payloadReadMs 是正文读取，decodeMs 是正文校验和合并，flatten 是后台展平。uploadMs 含多帧上传和等待准备，readyToDrawMs 截止到绘制提交。两者时间范围重叠。视频日志的 offered、ready、failed 对应提交、准备完成和编码失败，video closed 按连接记录写出的完整图像对、字节和跳过的已就绪对数。

**网络与算力**　每秒一版、每版 10 万点时，常数颜色块约 28.8 Mbit/s，完整 SH2 约 70.4 Mbit/s。另计视频和网络开销。100 万点全图约 36 或 88 MB。实际带宽由变化范围、点数、发布节奏和编码决定。慢网下可通过 `--preview-fps` 调整视频速率、`--batch` 调整发布间隔，不影响输入分辨率。若首图无法在 10 秒内发完，按全图 MB × 8 / 可用 Mbit/s 估算并留余量，设置例如 `--send-timeout 45`。地图接收与视频接收独立，不能保证弱网下每版可见。客户端保留内存不足警告和整图点数上限。

**故障定位**　有图无地图时查深度单位、对齐、初始纹理和跟踪状态。地图正常但无视频时核对 VIDEO_READY、视频端口、UUID、Python 环境，点击「重开原始画面」。若出现上限错误，先调大体素或降低运行区域规模，再评估内存余量。不要直接去掉保护。接入真机先确认平面距离与屏幕中心深度一致，缓慢侧移、回到原点，检查重影和漂移，再试双眼及选点。

## 本轮回归与性能对照（2027-01-02）

Windows、Python 3.12、NumPy 2.3.2 和 Unity 6000.3.24f1 自带 Mono。整图发布基线为 `89cec3a`，C# 解码对照为 `a6ba955` 与 `0bc827a`。计时范围不包含头显、GPU 绘制或跨机传输。

| 环节与样本 | 优化前 P50 / P95（ms） | 优化后 P50 / P95（ms） |
|---|---:|---:|
| 61,500 点历史 GPS-SLAM 末图，首次分块发布 | 29.90 / 30.84 | 21.05 / 22.10 |
| 同一末图，仅前 100 行颜色系数变化 | 27.94 / 29.33 | 19.12 / 21.02 |
| 同一末图，所有行颜色系数变化 | 28.54 / 30.08 | 19.86 / 21.88 |
| 同一末图，内容完全不变 | 27.63 / 28.86 | 18.82 / 19.72 |
| 246,000 点合成扩展，所有行颜色系数变化 | 113.96 / 115.19 | 73.48 / 75.70 |
| 61,500 点完整 SH2 快照，C# 内存流读取和校验 | 5.04 / 5.83 | 3.70 / 4.63 |

- 用同一份保存的 `LIVE_MAP 100 61500` 载荷解包。按固定 0.4 米网格对照旧版与新版 `FullMapPublisher.publish`，交替先后顺序。每组预热两次，原图取 21 次，合成图取 9 次。颜色变化用第 6 列（从 0 开始）的 SH 常数项交替改值。合成扩展是复制四份后将各轴坐标随机平移 ±5 mm 内。首图为 293 个块，GSP2 占 5,414,464 B。快照和增量分别对照 GSP1 与 GSP2 的原有输出，在同协议内逐字节相同。没有改变分块大小、坐标精度、球谐或接收上限。
- C# 用 `MemoryStream` 读取同一份 GSP2 快照，测 `ReadHeader` 加 `ReadUpdate`，每轮预热 4 次后取 35 次。表中为首轮，第二轮 P50 为 4.93 → 3.60 ms。预览切换另用故意延迟 420 ms 退出的无窗口子进程模拟，首次切换调用由 430.46 ms 降到 1.12 ms。新画面仍需等待旧进程退出及新进程启动。
- Office0 轻量回放使用前 60 帧、9 px、20 mm、每 4 帧更新一次。独立 C# 客户端暂停消费 950 ms，收到 16 版，合并 2 版，内存缓冲应用 14 版，末版 v16 对应源帧 59。单独做 48 Mbit/s 接收限速和 8 ms 抖动，GSP2 地图包共 20,039,016 B，接收 P50 / P95 / P99 为 232.27 / 242.36 / 247.42 ms。输出字节数与历史同参数基线相同。
- 旧 2,000 帧桌面日志 `20261230-220208-987-6a8458` 的 167 版中，`exportMs` 中位数为 215.48 ms，`uploadMs` 为 180.8 ms。后者包含分帧等待。本轮仅复用已有日志，不根据短测推算整段增益。新版本全量、物理相机、Jetson、云端和 PICO 实际帧时仍需单独测量。

## GSP2 传输验证

开发机使用 Windows、Python 3.12.4 和 Unity 6000.3.24f1 自带的 Mono。以下为本机回环或独立测试。测量日期为 2026 年 12 月 29 日。原先 Unity 桌面和头显日志的适用范围见工程内的 `Docs/Office0Quality.md`。

| 测量 | 兼容 GSP1 | GSP2 |
|---|---:|---:|
| Office0 前 60 帧，共 16 个地图包，44,609 点 | 48,944,508 B | 20,039,016 B |
| 两客户端并行回环，单版接收 P50 / P95 / P99 | 7.56 / 9.25 / 9.40 ms | 6.08 / 7.66 / 7.78 ms |
| 接收端限速 48 Mbit/s，每 9 次读取加 8 ms 抖动，P50 / P95 / P99 | 562.75 / 584.12 / 584.66 ms | 232.38 / 242.93 / 247.43 ms |

两连接共用同一地图，逐版检查还原字节和末版一致性。9 px、20 mm、每 4 帧更新一次。数据量只统计地图更新，不计完成包、视频、链路开销。单版计时从发布前开始，包含发送、接收、限速和独立 Python 解析。先收齐本版再发布下一版以隔离包体积的影响。16 个样本的高分位仅供诊断。接收端节流无法代表公网或头显端到端延迟。

- 同一短序列 C# 接收测试，故意暂停消费 950 ms。两轮均收到 16 版，合并 2 版、应用 14 版并到达末版 v16，末帧 59。含完成包的总接收量为 20,039,056 B。每次切换双缓冲后逐字节验证。这是内存版的上传计划测试，未调用 GPU。
- 旧 C# 测试 `Logs/OfficeLoopback/20261229-204400-863` 的接收与解码 P50/P95 为 3.37/5.12 ms。新版 `20261229-234225-916` 和 `20261229-234235-883` 分别为 1.24/2.55 ms、1.25/2.24 ms。末轮后台展平 P50 从 0.31 升至 0.57 ms，常数颜色在这里恢复为原渲染布局。Unity 分帧上传和绘制预算保持不变。
- 旧 2,000 帧会话 `20261229-201146-302-9ff768` 的地图增量 P50/P95 为 4.28/6.81 MB。应用上传跨帧用时 P50/P95 为 88.8/111.1 ms，这个计时含等待排序和表面索引，不等于 GPU 在一帧内耗时。请勿把 GSP2 的接收耗时当成地图可见耗时。
- 慢消费者测试用一块 50,000 点不变区域和两个小块模拟版本 1 到 7。保留大块，累计更新含新增、替换和删除，只需 156 B。断线重连和迟到的新用户收到完整 v7。另测一张 10 万点合成 SH2 地图，0.4 米分块，首图 8,808,120 B，局部改变 827 个点后传 8 块共 72,900 B，重复导出未发布。两者都属于合成测试。
- 相机数组编码用 17 张 Office0 深度图独立对照，PNG 级别 1 到 3 平均从 595,019 B 到 346,825 B，编码 P50 从 10.18 增到 14.77 ms。逐像素一致。已有 PNG 的 Office0 直接回放和机载转发保持原文件，不从这项优化获益。
- 这组基线使用 Office0 和合成数据，不能代替物理相机或头显测试。12 月 30 日的 USB 与 Unity 验证单独列在下一节。

## 2026 年 12 月 30 日 Unity 与 D435i 实测

Windows、Unity 6000.3.24f1、DX11、RTX 4060 Laptop GPU。在隔离的编辑器预览场景中，使用原工程的接收器、渲染器和相机做两次独立视角的 GPU 像素回读。只保留真实相机的数字统计，无真实相机画面、点云或场景截图文件。以下时延均为本机回环，未经过公网或头显编码。

| 输入 | 成功融合 | 地图接收 / 应用 / 绘制 | 末版 / 输入帧号 | 视频收到 / 显示 | 地图接收字节（含控制包） |
|---|---:|---:|---:|---:|---:|
| Office0，给定位姿 | 48/48 | 5 / 5 / 5 | v5 / 47 | 45 / 39 | 9,257,580 |
| D435i，USB 直连与里程计 | 48/48 | 5 / 5 / 5 | v5 / 47 | 47 / 47 | 1,949,408 |
| D435i，独立中继 → 建图服务 → Unity | 48/48 | 7 / 6 / 6 | v7 / 464 | 34 / 27 | 1,885,868 |

机载拓扑在本机用独立进程重现。上行相机先启动，建图端取到源帧 417–464，跳号 0、失跟 0、缺少有效深度 0。Unity 合并 1 个中间地图状态。视频窗口启动后从第 431 帧接收，预览限速会跳过画面。三次测试均核对末版地图与视频的源帧号和时间，视角独立移动 0.12 米、旋转 12 度，中心射线命中，静态输入切回与上限检查通过。

| 阶段，单位 ms，P50 / P95 | 直连 5 版 | 中继 7 版，绘制 6 版 |
|---|---:|---:|
| 建图打包发布 | 3.98 / 5.46 | 2.70 / 3.02 |
| 正文读取及解码 | 0.80 / 3.04 | 0.71 / 3.45 |
| 后台展平 | 0.38 / 1.39 | 0.24 / 5.04 |
| 上传及等待准备 | 12.50 / 27.88 | 12.35 / 19.38 |
| 地图就绪至绘制提交 | 21.90 / 41.18 | 22.50 / 97.18 |

仅供短测定位。包含冷启动，样本少。就绪至绘制包括上传及等待，不能和上传时间相加。直连时 Unity 主进程工作集峰值 1,328 MiB、系统最低可用提交额度 13,262 MiB、最低可用 RAM 8,179 MiB。中继对应为 1,342、13,331、11,428 MiB。独显空闲显存从启动前至采样最小值分别少 96 和 87 MiB，这是整卡采样变化，无法当作进程显存峰值。

- 本机日志根为 `Builds/LivePreviewCheck/Logs/GaussianStreams`。Office0 目录 `20261230-041904-421-fd6638`，USB 直连 `20261230-182923-964-74f111`，外部 TCP `20261230-183621-832-5868a7`。独立中继与建图进程的日志在 `Logs/StreamDev/Bundle-20261230-183551`。日志和本机资产均未放入部署包。
- 设备为 D435i、USB 3.2、640×480，SDK 使用 system_time。另一次 32 对短测的 RGB 与深度时间差中位数 9.34 ms、P95 为 9.49 ms。初版首帧曝光偏暗，跟踪中断，只纳入 3/48。加入预热后，直连正式计数前用了 24 对图像稳定曝光，48 对全部纳入。受光照、视野和运动影响，这些统计不能保证长时间跟踪精度。
- 使用已有训练器真实导出的 100 帧 Office0 末版 `LIVE_MAP` 做单包回环。61,500 个高斯、293 块，与源帧 99 的 RGB-D 同会话。对照同轮模型参数，中心与量化到 float16 的 SH2 系数一致，透明度最大绝对差约 1.2×10⁻⁷，协方差最大绝对差约 2.31×10⁻⁶ 平方米。此项验证导出转换，不是本轮启动 GPU 训练。多版本异步回调另有合成测试。
- 还未在 Jetson、跨机专网、云端 4090 或 PICO 双目上联测新版，也未做机器狗长距离运动、重定位、地图大范围修正的实地验证。

## 两种算法的 Unity 回归

Windows、Unity 6000.3.24f1、DX11、RTX 4060 Laptop，2026 年 12 月 30 日。本机隔离场景每次 48 对 RGB-D，采集上限 12，间隔 12，GPS-SLAM 使用 quick、98304 块、uint8。真实 USB 相机为 D435i。四次都实际绘制了末版，最后一版和视频的源帧号均为 47。独立移动观察相机后像素改变，中心射线命中，静态输入和点数上限恢复通过。图像对显示数是电脑预览窗口统计。测试记录位于开发机 `Builds/LivePreviewCheck/Logs/GaussianStreams` 下的对应子目录。

| 建图与输入 | 地图接收 / 绘制 | 视频接收 / 显示 | 最低提交余量 MiB | 会话 |
|---|---|---|---:|---|
| GPS-SLAM Office0 | 4 / 4 | 48 / 48 | 12490 | 20261230-210543-960-331a87 |
| GPS-SLAM D435i | 4 / 4 | 48 / 48 | 11021 | 20261230-205656-182-48b323 |
| 轻量 Office0 | 5 / 5 | 45 / 44 | 13777 | 20261230-210301-195-4df9a6 |
| 轻量 D435i | 5 / 5 | 48 / 48 | 13512 | 20261230-210328-303-212df7 |

GPS-SLAM 第 13 帧才生成第一版。轻量模式首帧就发布一次。预览可合并视频帧，数量与地图版数无一一对应关系。另一次 USB 短测在第 19 帧检测到 25.18 度突跳，保留了第 13 帧的地图。相机稳定后通过上表短测。真机画面未落盘。这些结果未涵盖长距离移动、全 2000 帧、跨机、PICO 串流或清晰度评估。

## 工程内回归

**离线检查**　在 Windows 的 Unity 工程根目录执行 `./Tools/Test-Offline.ps1`。它串行检查 Python 建图、模拟相机、交互记录，以及独立 C# 的地图解码、算法参数、日志、手势、转向和静态上限。使用已有 Unity 编译器和 Mono，不启动编辑器或真实设备，不开启网络监听。预览切换测试会临时启动无界面的 Python 测试进程，只通过标准输入和输出交换模拟状态。GSP 纯内存检查可单独运行 `./Tools/Test-GaussianStream.ps1 -Offline`。

默认用 py.exe 的 Python 3.12。可传 `-Python "虚拟环境的 python.exe"` 和 `-EditorData "Unity 安装目录/Editor/Data"`。若本机配置可用，读取 Office0 前 50 帧做 CPU 里程计回归，使用 `UserSettings/CameraRuntime` 的 OpenCV。没有数据集、OpenCV、PyYAML 或 Unity.Mathematics 编译缓存时，相应可选测试会跳过。模拟写入失败和队列拥塞是故障测试的一部分。

**其他检查**　下面的网络和 GPU 测试与离线检查分开运行。服务压缩包不含测试、数据集和 Unity 工程。重新打包请在仓库根执行 `py -3.12 -B Tools/GaussianStream/package_server.py`。生成的压缩包和 SHA-256 文件都在 Builds 目录。解压后的 VERSION.txt 首行是打包时的提交号。显示 `+ local edits` 时说明打包的脚本或文档与该提交有差异。

```powershell
$env:PYTHONPATH = "$PWD/UserSettings/CameraRuntime"
$env:OFFICE0_INPUT = (Get-Content UserSettings/Office0Rgbd.txt -Raw -Encoding UTF8).Trim()
py -3.12 -B -X utf8 -m unittest discover -s Tools/GaussianStream
py -3.12 -B -X utf8 Tools/GaussianStream/measure_transport.py
py -3.12 -B -X utf8 Tools/GaussianStream/measure_transport.py --mbps 48 --jitter-ms 8
./Tools/Test-GaussianStream.ps1
./Tools/Test-OfficeLoopback.ps1
./Tools/GaussianStream/Test-StaticLimit.ps1
./Tools/Test-PicoMonitor.ps1
./Tools/Test-PreviewPolicy.ps1
./Tools/Test-RoomTurn.ps1
./Tools/Test-UsbGaze.ps1
```

Unity 的 **3DGS → 验证本机收发与渲染（不启动头显）** 会用独立预览场景检查 Office0 前 48 帧、TCP 收发、实际渲染、像素回读、中心射线命中、恢复静态输入与静态上限。建议至少保留 10 GiB 提交余量和 6 GiB 可用 RAM。目录中的 check.txt 和 PNG 可供复核。历史画质记录见工程内的 `Docs/Office0Quality.md`。

**USB 验证**　选择 **3DGS → 验证 RealSense 收发与渲染（不保存画面）**。关闭其他占用相机的预览程序，保持相机稳定，约 48 帧自动结束。此入口只在内存做 GPU 回读。中心深度可能为洞，所以会报告中心射线命中状态。静态输入会在隔离场景内恢复。

**外部 TCP 验证**　从独立服务端发一段带可用位姿和有效深度的有限 GSP2 序列，例如上面的中继命令加 `--frames 48`。指定建图机的位置时用进程环境变量 `ROOMXR_CHECK_HOST`、`ROOMXR_CHECK_PORT`、`ROOMXR_CHECK_VIDEO_PORT`，默认本机 47652 和 47653。对已关闭且可单独测试的工程副本，用 Unity 编辑器 `-batchmode -force-d3d11 -executeMethod RoomXR.StreamRenderCheck.RunTcp`，不要加 `-quit` 或 `-nographics`。Unity 需实际从显卡回读像素。需要工程副本含完整的 `Tools/GaussianStream/` 目录 和可用的 Python 3.12、NumPy、Pillow、Tk。测试要求至少绘制两版，末图源帧和最后预览帧一致。若跟踪丢失、地图末版没有变化或试播晚于服务端完成，可能不满足这一验收条件。正式连接仍可以浏览最后一个有效地图。

**GPS-SLAM 短测**　安装 GPU 依赖后运行 `./Tools/Test-OfficeLoopback.ps1 -GpsSlam`，它启动 38 帧训练并用 C# 核对接收和双缓冲内容，不开 Unity。Unity 的 **3DGS → GPS-SLAM 验证** 中分别选择 Office0 或 RealSense，运行 48 帧的独立场景 GPU 验证。两项逐个运行，避免与其他训练任务争抢资源。低内存时会告警，实际分配仍可能失败。建议在打开 Unity 前预留约 16 GiB 以上提交余量。

**训练器快照回归**　若有旧训练器保留的原始 LIVE_MAP 载荷，可设置 `TRAINER_PACKET` 指向原始载荷文件，`TRAINER_INPUT` 指向同轮输入目录，`TRAINER_COUNT` 和 `TRAINER_STEP` 使用对应的点数和从 1 开始的帧号，然后运行上面的 unittest。缺少文件时该项会跳过。测试用载荷、模型和相机图像均不随服务包发放。

**日志诊断**　在 Unity 根目录的 PowerShell 查最近一次会话。独立服务端将日志输出到控制台，可自行重定向。相机显示数、地图接收数和绘制数是不同指标。

```powershell
$run = Get-ChildItem Logs/GaussianStreams -Directory -Filter '20*' | Sort-Object Name -Descending | Select-Object -First 1
Get-ChildItem $run.FullName -Filter '*.log' | Select-String 'warmupPairs|tracking lost|finished frames|gps_|trainer session=|GSP complete|end=|CLOSED|error='
```
