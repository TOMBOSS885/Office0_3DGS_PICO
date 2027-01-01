# RGB-D 建图服务快速启动

解压后在本目录操作。版本见 `VERSION.txt`，包内说明见 GaussianStream.md，源码仓库说明见 Docs/GaussianStream.md。默认轻量级模式无需 Unity、Studio、GPU 或 PLY。选择 `--mapper gpsslam` 才需要另装原生训练器和 GPU 运行库。使用可信内网或 VPN，协议没有内置身份验证和加密。示例 IP 均需换成本机实际专网地址。

## 目录结构

- `app/` 保存建图服务、相机适配、协议和算法适配代码
- `app/fusion_mapper.py` 和 `app/gpsslam_mapper.py` 分别实现轻量融合和 GPS-SLAM。相机及地图服务由 `app/map_server.py` 管理
- 根目录的 `map_server.py`、`camera_relay.py` 和 `rgbd_preview.py` 是稳定启动入口，它们转发到 `app/`
- 测试、打包工具与 Unity 代码仅在源码仓库中提供

## 已有建图算法

直接用 `app.trainer_bridge.TrainerBridge`。采集时 `on_input(step, frame)`，优化后 `publish(step, centers, packed)` 或 `publish_blocks(step, blocks)`。用 `app.gaussian_stream.pack_gaussians` 接原始训练参数，`app.gaussian_stream.pack_covariance` 接已激活透明度与米制协方差。GPS-SLAM 的特殊二进制格式放在 `app/gpsslam_adapter.py`。只用通用发布接口需要 NumPy 和 Pillow。下面的安装与启动命令用于自带 CPU 建图示例。

## Windows 建图机

```powershell
py -3.12 -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
.\.venv\Scripts\python.exe map_server.py --help
```

下文的 `python` 可替换为 `.\.venv\Scripts\python.exe`。

## Linux 建图机

```bash
python3.12 -m venv .venv
source .venv/bin/activate
python -m pip install -r requirements.txt
python map_server.py --help
```

## 选择算法

`--mapper fusion` 为默认轻量级算法。三个数据源均可改用 `--mapper gpsslam --gps-root "GPS-SLAM仓库路径" --gps-preset quick`。建图机需另装 `python -m pip install -r requirements-gpsslam.txt`，并准备支持 LIVE_READY、LIVE_MAP、PROGRESS 的统一训练器。Windows 示例见 GaussianStream.md 的“启动 GPS-SLAM”。包里只有接口和服务源码，不含训练器、GPU 库、Unity、相机数据或模型。

运行 `python map_server.py --mapper fusion --help` 或 `python map_server.py --mapper gpsslam --help` 查看对应参数。两种算法的专用参数不能混用。新后端在 `app.map_server.MAPPERS` 注册，Unity 本机模式可选择“其他 · 已注册算法”并填写注册名。自定义参数较多时可独立启动服务再用 TCP 接收。

## 只选一种输入方式

1. **Office0**　准备含 camera 和 depth 的 input 目录。运行 `python -u map_server.py --source office0 --rgbd-dir "input" --bind 127.0.0.1 --frames 24 --fps 8 --batch 4`。去掉 `--frames 24` 回放全序列。默认读数据集位姿，加 `--tracking odometry` 可用相机里程计。异机连接时把 127.0.0.1 换成建图机专网地址。
2. **相机直接连建图机**　USB 主机还需 pyrealsense2。支持对应 wheel 时运行 `python -m pip install pyrealsense2`。执行 `python -u map_server.py --source realsense --bind 10.42.0.20`。
3. **相机安装在机器狗**　机载电脑安装匹配架构的 RealSense SDK Python 绑定、NumPy 和 Pillow。运行 `python -u camera_relay.py --bind 10.42.0.10 --port 47651 --fps 15`。在建图电脑运行 `python -u map_server.py --source upstream --camera-host 10.42.0.10 --camera-port 47651 --bind 10.42.0.20 --fps 24 --batch 8 --preview-fps 20`。没有 USB 相机时，中继加 `--rgbd-dir "input"` 可使用真实记录的 RGB-D 图像对，建图端加 `--frames 24` 做短测。

相机默认用约 0.8 秒稳定曝光。若需自定义，可在 USB 采集进程用 `--warmup-seconds`。日志出现 system_time 表示使用系统时间配对。需要设备时间时可用 `--device-clock-only`。有限任务结束时建图服务释放相机或中继连接，继续提供末图，机载中继须单独停止。若服务与 Unity 同机，Unity 的「本机建图 · RealSense USB」也能自动启动建图服务，请勿同时手动运行。

## Unity

选中 Gaussian Scene，勾选 Live Gaussian Source，选择「连接发送端 · TCP」。地址填建图电脑 IP，本机回环填 127.0.0.1。地图 47652，视频 47653，勾选「电脑显示原始 RGB-D」。先点电脑演示，再按需连接 PICO 并点击顶部播放。有限序列等待地图客户端连接，完成后保留末图，服务用 Ctrl+C 退出。

默认 GSP2。旧接收器在服务端加 `--protocol gsp1`。READY 只说明端口就绪。检查 VIDEO_READY、轻量级的 fusion 和 map rev，或 GPU 的 gps_ready、gps_update、trainer，再核对 Unity 绘制版本。训练器需要直接发布地图时，用 `app.trainer_bridge.TrainerBridge` 在输入和导出回调之间匹配帧号。若已有空间块，直接使用 `MapState` 和 `RgbdServer`。其他程序请勿按 GPS-SLAM 的平方厘米格式解释米制协方差。
