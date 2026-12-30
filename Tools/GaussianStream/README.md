# RGB-D 建图服务快速启动

解压后在本目录操作。版本见 `VERSION.txt`，详见 [部署与协议](GaussianStream.md)。建图服务不需要 Unity、Studio、GPS-SLAM、CUDA 或 PLY。使用可信内网或 VPN，协议没有内置身份验证和加密。示例 IP 均需换成本机实际专网地址。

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

## 只选一种输入方式

1. **Office0**　准备含 camera 和 depth 的 input 目录。运行 `python -u map_server.py --source office0 --rgbd-dir "input" --bind 127.0.0.1 --frames 24 --fps 8 --batch 4`。去掉 `--frames 24` 回放全序列。默认读数据集位姿，加 `--tracking odometry` 可用相机里程计。异机连接时把 127.0.0.1 换成建图机专网地址。
2. **相机直接连建图机**　USB 主机还需 pyrealsense2。支持对应 wheel 时运行 `python -m pip install pyrealsense2`。执行 `python -u map_server.py --source realsense --bind 10.42.0.20`。
3. **相机安装在机器狗**　机载电脑安装匹配架构的 RealSense SDK Python 绑定、NumPy 和 Pillow。运行 `python -u camera_relay.py --bind 10.42.0.10 --port 47651 --fps 15`。在建图电脑运行 `python -u map_server.py --source upstream --camera-host 10.42.0.10 --camera-port 47651 --bind 10.42.0.20 --fps 15 --batch 12`。没有 USB 相机时，中继加 `--rgbd-dir "input"` 可使用真实记录的 RGB-D 图像对，建图端加 `--frames 24` 做短测。

## Unity

选中 Gaussian Scene，勾选 Live Gaussian Source，选择「连接发送端 · TCP」。地址填建图电脑 IP，本机回环填 127.0.0.1。地图 47652，视频 47653，勾选「电脑显示原始 RGB-D」。先点电脑演示，再按需连接 PICO 并点击顶部播放。有限序列等待地图客户端连接，完成后保留末图，服务用 Ctrl+C 退出。

默认 GSP2。旧接收器在服务端加 `--protocol gsp1`。看到 READY 只说明端口就绪，检查 VIDEO_READY、fusion、map rev 和 Unity 绘制版本。需要更换建图算法时，接入 `MapState` 或 `FullMapPublisher` 并共用 `RgbdServer`。
