# 实时高斯地图接入与本机验证

## 在 Unity 中使用

打开 [Office0Stream](../Assets/Scenes/Office0Stream.unity)，选中 **Gaussian Scene**。这是原 Unity 工程中的一个已配好组件的示例场景。旧场景可以在编辑状态下通过 **3DGS → 添加独立的静态和实时组件** 添加，原有模型引用、坐标变换和出生点会保留。保存场景才会持久化新增组件。

| 勾选哪个组件 | 负责的内容 |
|---|---|
| [Static Gaussian Source](../Assets/Office0/Runtime/StaticGaussianSource.cs) | 选择静态 PLY、设置对齐、自动取景和一键出生点。可直接在 Scene 查看。 |
| [Live Gaussian Source](../Assets/Office0/Runtime/LiveGaussianSource.cs) | 启动网络接收、更新地图、暂停显示、收发日志。播放前 Scene 里可能只有天空，按播放后在 Game 查看。 |

在编辑状态下勾选其中一个，另一组件自动取消。两者各有独立的 Inspector。**Gaussian Viewer** 保持启用，负责共用的渲染、画质、PICO 输入和选点。切换前停止播放。静态场景的旧序列化字段保留用于迁移和原有构建工具。

1. **本机模拟 · Office0** 使用工程内的 [office0.ply](../Assets/Office0/Data/office0.ply) 和 [ExamplePose.json](../Tools/ExamplePose.json)。点击 **仅电脑试播 40 秒**，Unity 会启动本机模拟发送进程和 TCP 接收器。临时关闭该次播放的 XR 初始化，退出时还原，不写项目设置。此前已连接 PICO 的工程直接点击顶部 **▶** 会沿用原 XR 配置，普通播放无时限。
2. 默认每 600 毫秒更新一次，间隔可调。**P** 或组件中的暂停按钮仅冻结地图显示。网络线程继续合入有效增量，恢复后追到最新完整地图。鼠标拖动、WASD、Q/E、R 复位仍由原导航组件负责。PICO 复位用 A，眼动确认用 B/Y，射线确认用对应的扳机。
3. **连接发送端 · TCP** 只需要发送端地址和端口。Unity 不会启动 Python 或读取模拟文件。接收上限默认 100 万点，可按内存情况修改。此版本实现 Windows Unity Editor 接收，保留 Android 静态路径。

点击 **收发日志** 定位本轮目录。自动模拟时，`Logs/GaussianStreams/<时间-编号>/sender.log` 和 `receiver.log` 分别记录两端。独立启动时，发送日志输出在发送端终端。原有命令行按「地图发送」「地图接收」分行显示，合并日志在 `Logs/LiveSessions`。日志包含本地路径、地址、端口、模型名称和会话号，外发前注意脱敏。

## 单独启动发送端

下面的命令在项目根目录执行。需要 Python 3.12 和 NumPy。模拟器默认只在本机监听，第一位客户端连接后才开始播放。结束后保留末版供重新连接，按 Ctrl+C 停止。

```powershell
py -3.12 -B -u Tools/GaussianStream/office_sender.py --bind 127.0.0.1 --port 47652 --interval-ms 600
```

双机测试时，在建图电脑上把 `--bind` 改为该机可达的内网或 VPN 地址，渲染电脑的 Live Gaussian Source 填同一地址和端口。真实发送端只需 [gaussian_stream.py](../Tools/GaussianStream/gaussian_stream.py) 与 NumPy。模拟端还需要 [office_sender.py](../Tools/GaussianStream/office_sender.py)、PLY 和标定 JSON，可通过 `--ply`、`--pose` 指定。当前 GSP1 是项目自定义的明文 TCP 格式，无应用层认证或加密，仅用于回环或可信私网。云上部署应使用受控的加密隧道，不直接暴露公网。

## 替换为自己的建图器

让建图器在导出线程生成完整的变更块。若算法只有全量点集，可先按全局固定网格分桶，比较上次导出的内容，只重发变动的桶。不要用随优化重排的点数组下标作为块 ID。跨桶移动要在同一版同时替换旧桶和新桶，空桶使用删除。重定位后若世界基准整体变化，创建新的会话并重新发布快照。

以下函数可放在与 `gaussian_stream.py` 相同的导出端目录中。每个数据块提供稳定整数 ID、米制 XYZ、透明度 logit、对数尺度、wxyz 四元数和按系数排列的 SH。若算法输出已是激活值，先转换或直接提供满足规范的 centers、packed 数组。只在最终结束时调用 finish。

```python
import logging
from gaussian_stream import Block, MapState, Pose, StreamServer, Tag, pack_gaussians

def encode(cell):
    c, p = pack_gaussians(cell.xyz, cell.opacity_logits, cell.log_scales,
                          cell.rotations_wxyz, cell.sh)
    return Block(cell.id, c, p)

def serve_map(bind_ip, pose, initial_cells, changes, shutdown):
    logging.basicConfig(level=logging.INFO)
    state = MapState(pose, max_points=1_000_000)
    state.publish_snapshot([encode(c) for c in initial_cells])
    with StreamServer(state, bind=bind_ip, port=47652):
        for tag, cells, removed_ids in changes:
            blocks = [encode(c) for c in cells]
            blocks.extend(Block.delete(i) for i in removed_ids)
            if blocks:
                state.publish_delta(blocks, tag)
        state.finish()
        shutdown.wait()  # 保留最终地图直到应用请求关闭

# 单位基准示例。真实设备请换成当前地图的标定与安全出生点。
pose = Pose((0, 0, 0), (0, 0, 1), (0, 1, 0), (0, 1.6, 0), (0, 0, 1))
```

网络写入与发布分线程。每客户端只有一个正在发送的数据包，发送端维护最新快照和最近一次增量。慢客户端缺少增量基准时收到全量重同步快照。默认最多 4 个客户端、心跳 1 秒、单包发送时限 10 秒。接收器读超时 15 秒，连续无进展最多重试 5 次。断线保留屏幕上的完整地图。开始新一轮任务请重新创建 MapState 和监听器。完成包终结当前播放的输入，末版仍可浏览。

## GSP1 线格式

按 TCP 字节流连续读取。固定头为小端 `<4sHH16sIIII`，共 40 字节，无额外填充。UUID 采用 Python `uuid.bytes` 的 16 字节顺序。

| 字段 | 说明 |
|---|---|
| magic | ASCII `GSP1` |
| kind | 1 快照、2 增量、3 完成、4 心跳 |
| tag | 0 普通、1 扩图、2 补扫、3 修正。标签只用于统计 |
| session | 16 字节非零 UUID。每次新建图重新生成 |
| revision / baseRevision | 正整数版本，最大 2,147,483,647。快照基准为 0。增量必须从当前版本加 1。完成和心跳两字段都等于当前版本 |
| blockCount / payloadBytes | 不含固定头。单版最多 65,536 块。完成、心跳都为零块和零字节 |

快照先带 15 个 float32，顺序为 translation、forward、up、eye、look，各 3 个数。原始地图坐标为右、下、前，单位米。先翻转 Y，再按 Unity 世界坐标中的 forward 和 up 定向并加 translation。eye 和 look 给出世界坐标出生位置及朝向，look 要有非零水平投影。会话内保持对齐固定，禁止按每批包围盒重定位。

快照和增量主体均按块依次发送。每块是 uint32 ID、uint32 点数 N、连续的 N×4 个 float32 和 N×36 个 float16。每点共 88 字节。前者为 XYZ 和 [0,1] 范围的 alpha。后者为归一化协方差 xx、xy、xz、yy、yz、zz，9 组 RGB 球谐系数，再加 0、尺度、0。尺度等于最大协方差对角元的平方根，归一化时除以其平方。SH0/1 补零，SH3 在传输时截断到 SH2。静态 PLY 路径仍支持 SH3。

同一版每个 ID 只能出现一次。N 为零仅允许在增量中删除已有块。非零块整块替换或新增。整版校验成功后才生效，不能删成空图。缺少基准会重新连接，重复版本不覆盖当前状态。网络不回传视线、头部姿态或选点。选点仍经原有 IScenePointSink 对外提供 MapId、MapFrame 和世界、模型坐标，MapFrame 表示当前显示的地图版本。

## 性能边界和复测

接收线程先合并地图块，后台按需展平成连续数组。Unity 双缓冲分别记住每块的版本、偏移与长度。未变且位置相同的块复用 GPU 内容，其他块分帧上传。扩容、删除及块长度变化可能引发大段重传到显卡。排序和选点索引准备好后，地图、索引、坐标在同次切换生效。CPU 展平、空间索引和排序仍有整图开销。接收端协议上限 400 万点，模拟 PLY 读取上限 300 万点，实际运行还受内存保护约束。上限不代表已用相应规模实测。

在项目根目录依次运行以下测试。脚本的 EditorData 可指向本机 Unity 编辑器的 Data 目录。

```powershell
py -3.12 -B -m unittest discover -s Tools/GaussianStream -v
./Tools/Test-GaussianStream.ps1
./Tools/Test-OfficeLoopback.ps1
./Tools/Test-PreviewPolicy.ps1
./Tools/Test-RoomTurn.ps1
./Tools/Test-UsbGaze.ps1
./Tools/Test-PicoMonitor.ps1
```

Unity 的 **3DGS → 验证本机收发与渲染（不启动头显）** 会将示例场景作为独立预览打开，使用同一接收器、GPU 上传、相机和着色器，读取实时与静态像素，检查中心射线命中，结束时释放预览。要求可用提交额度至少 10 GiB、可用 RAM 至少 6 GiB。结果保存在本轮目录的 check.txt 和 PNG 中。

### 2026-12-29 本机测量

Unity 6000.3.24f1、DX11、RTX 4060 Laptop GPU、Python 3.12.4、NumPy 2.3.2。输入为已有 Office0 SH2 模型，按 0.5 米网格分 394 块。首版 22,858 点，之后扩图 21 次、补扫 6 次、修正 5 次，最终 327,508 点。模拟在局部稀疏采样后补齐，并恢复人为加入的小幅位置偏移。Python 测试逐块对比末版和原始模型转换后的数据。

| 验证路径 | 接收 / 绘制 | 观察结果 |
|---|---:|---|
| Office0Stream 示例，960×540 离屏 | 33 / 33 | 首次至末次绘制 19.5 秒，中心射线命中，同机位静态对照 RGB 平均绝对差 0.01058，通道范围 0–255。最低采样提交余量 12,005 MiB，最低可用 RAM 11,586 MiB |
| Map 桌面试播，手动暂停 | 33 / 27 | 第 26 版冻结，合并 6 版，恢复后 211.4 ms 绘制第 33 版 |
| Map 桌面试播，独立发送进程 | 33 / 32 | 连接本机 47652 端口，启动时合并首版，最终绘制第 33 版 |
| 独立 Mono 回环 | 33 / 28 次缓冲切换 | 模拟停止取图 950 ms，合并 5 版，每次切换逐字节比对完整数组，未启动 GPU |

离屏测试发送和接收均为 31,031,284 字节（含完成包）。按相同版本、块数和编码逐版发送全量快照的计算值为 528,573,660 字节，本样本节省约 94.1%。GPU 实际上传 1,687,973 个高斯，相比逐版全量的 6,005,905 个少约 71.9%。前者统计 GSP1 消息字节，不含网络协议开销。后者只计中心与属性上传，不包括排序索引。

离屏测试的 readyToDrawMs 从后台完成展平计至目标相机第一次提交可见高斯并收到该帧的 onPostRender。33 次更新按线性插值统计，P50 / P95 / P99 为 32.1 / 121.6 / 167.1 ms。它衡量地图更新延迟，不能据此推算显示帧率、真实相机到屏幕时延或头显解码效果。

复核时查找本机 `Logs/GaussianStreams` 下的 `20261229-175201-235-f7ab3e`（示例）、`20261229-164533-933-61fbef`（暂停）、`20261229-174505-287-88020c`（独立接收）及 `independent-20261229-174433`（独立发送）。日志保留在本机，不随 Git 提交。

尚未验证真实 RGB-D 建图器、两台实体电脑、云网络、百万点持续更新和这版 PICO 双目串流。下轮先用内网两机重放同一 Office0，核对 session、字节数和末版，再接入真实建图器，最后单独测量头显双路帧率、自由移动和选点。
