# Office0 实时建图与 PICO 串流验收

更新于 2026-12-29。两仓库沿用 `feature/office0-live-vr`。GPS-SLAM 本轮提交 `dd2a4e8`，Unity 核心提交 `e89c82c`，基于 `313db55` 的静态 PLY 出生点功能。使用同一份 Windows 训练器，地图更新不会修改静态 PLY、校准变换或保存场景。当前输入是按时间回放的 Replica Office0，未接机器狗、云端或真实 RGB-D 采集。

## 有人在场时如何复测

打开现有 Unity 工程的 Map 场景，等待脚本编译完成。保持一个编辑器和一项建图任务。使用 PDC 连接 PICO 4 Pro，按 [USB 眼动说明](PicoUsbGaze.md) 启动采集，唤醒手柄。打开 **3DGS → 串流日志 → 播放时自动打开命令行**，让 `.host` 和包含头显双路统计的 `.log` 都保留下来。万一日志没有自动打开，先核对 `Logs/LiveSessions` 下的文件。

在工程根目录用 PowerShell 预检。建议本机有至少 10 GiB 提交余量、6 GiB 可用内存和 4 GiB 空闲独显显存再开始。资源不足时先搁置测试。Unity 仍在运行中检查内存，启动建图进程需要 8704 MiB 提交余量，运行中保留 4 GiB 提交额度、2 GiB 物理内存及额外分配余量。不要调低保护线或同时打开其他大模型。

```powershell
Set-Location 'D:\unity_projects\Office0_3DGS_PICO'
$gps = 'E:\桌面\论文\项目复现\GPS-SLAM'
$m = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
[pscustomobject]@{CommitFreeMiB=[int](($m.CommitLimit-$m.CommittedBytes)/1MB); RamFreeMiB=$m.AvailableMBytes}
nvidia-smi --query-gpu=name,memory.free,temperature.gpu,utilization.gpu --format=csv
git -C $gps log -1 --oneline
git log -1 --oneline
```

1. 在 **Gaussian Scene → 实时建图** 选 100 帧、10 FPS、快速、98304 块、uint8。使用「本机环境与验证 → 运行所选序列 · 完成后自动停止」。确认房间可见，按 P 暂停，等收到暂停确认后按 Unity 暂停再恢复，输入应仍暂停。再按 P 继续。换回静态 PLY 核对原模型和 Scene 出生点按钮，确认 A 可复位。短测也用于确认相机回调在本机双眼渲染路径有效。
2. 资源正常后，执行 Unity 菜单命令 **3DGS → 场景来源 → 完整验证并自动停止**。这个入口选用 2000 帧，并沿用已选速度和预设。保持 Game 前台，正常佩戴，转头、平移、平滑转向，看向已建表面按 B/Y，再分别按左右扳机，最后按 A 面向房间。避免在这轮无干预的基准测试中故意失焦。正常完成后保留约 8 秒再退出。另用短测单独验证失焦恢复，避免混淆正常运行和人为中断。
3. 建图子进程由 Unity 启动。对应命令为 `py -3.12 -B -u -X utf8 studio/vr_replay.py --set office0_2000 --fps 10 --preset quick --voxel-blocks 98304 --keyframe-rgb uint8`，工作目录为 GPS-SLAM。该命令要求二进制管道客户端，单独运行不会产生头显画面。不要与 Unity 重复启动。
4. 停止后在 Unity 工程执行下方命令。优先核对 `done` 中的任务 ID，再分析本轮。脚本会拒绝不同任务、时间范围、配置或帧号冲突的日志。若 Editor.log 或驱动日志已轮换，可省略对应参数，缺失项保留为空。旧基线可用下一节给出的固定路径复核。

```powershell
$log = Get-ChildItem Logs/LiveSessions -Filter '*.log' | Sort-Object Name | Select-Object -Last 1
$run = Get-ChildItem "$gps/build/vr_runs" -Directory | Sort-Object Name | Select-Object -Last 1
py -3.12 -B -X utf8 Tools/Summarize-LiveMap.py --run $run.FullName --log $log.FullName --driver ps_driver_sdk.log --editor "$env:LOCALAPPDATA\Unity\Editor\Editor.log"
```

### 验收标准

- **输入完整**。2000 对 RGB-D 文件编号 0–1999 逐一匹配，`captured=sent=step=mapped=2000`，2000 个连续位姿，`partial_frames=0`。快速预设预计发布 167 次。队列峰值、背压事件和时长单列。没有压力事件也不能证明所有快照都在 Unity 显示过。
- **末帧可信**。服务端 `transport.json` 记录 `finalWritten=true`，汇总中 `unity.flow.transport.confirmed=true`，Unity 出现 `drawn=2000 visible=正数 stereo=True`、`done=2000` 和 `checkEnd=True`。只有同一个目标相机、同一 Unity 帧在提交非空绘制后进入 post-render，才计一次地图绘制。两个眼睛的回调不会重复计数。末帧在视野外时，转向房间或按 A。自动验证在导出成功但末版连续 30 秒没有绘制证据时失败，也保留原有整轮超时。普通播放继续保留地图。再核对头显双路采样和佩戴者观察。Unity 回调不能证明 GPU 已执行完毕，也没有镜片显示某个地图版本的逐帧回执。
- **没有无法解释的版本缺口**。成功时 `produced = upstream + received`，`received = decoded = overwritten + superseded + applied`，`applied = rendered + undrawn`。要求 `failed=cancelled=0`。断流、数据损坏或低内存退出时核对 `error`、`safety`、服务端 `incomplete` 和 `unwrittenTail`。失败轮没有完整的 done 记录，汇总工具会拒绝将其当成完整实验。
- **流畅度和恢复**。比较主机提交间隔 P50/P95/P99、超过 21 ms 次数、最大间隙、头显双路有效窗口及缺口。记录恢复到目标版本的耗时、失焦时点和可见点数。区分主动暂停、无可见内容和未知停顿。保持眼动及手柄选点随地图更新有效，核对每次选点的 `MapFrame`。出现未解释的停顿时先保留原始日志。

## 旧版真机基线复核

本轮只重读 2026-12-28 的一次完整实验，未发现第二份完成的 2000 帧记录。该次环境记录为 GPS-SLAM `10c444b` 加未提交改动，随后统一版提交为 `1bb01bb`，Unity 现场功能随后提交为 `df75f91`。现有训练器 SHA-256 与原始记录一致，值为 `ed741e9c9a1b9d99e7fc404f725441add2aff7f9fa1ac57a99811eb2be5a4587`。

Unity 6000.3.24f1、DX11、RTX 4060 Laptop、驱动 616.56、Python 3.12.4。1200×680，焦距 600/600，主点 599.5/339.5，深度单位 6553.5/m。使用估计位姿、7 mm 体素、快速预设和 10 FPS 模拟输入，首帧参考位姿仅提供上方向。

```powershell
$run = "$gps/build/vr_runs/20261228_221513_84bef6d33947"
$log = 'Logs/LiveSessions/20261228-221508-903-38188.log'
py -3.12 -B -X utf8 Tools/Summarize-LiveMap.py --run $run --log $log --driver ps_driver_sdk.log --editor "$env:LOCALAPPDATA\Unity\Editor\Editor.log"
```

| 量 | 旧版实测及限制 |
|---|---|
| 采集、发送、跟踪 | 各 2000 帧，连续，输入队列最高 4/6，背压 0 次。跟踪首尾间隔折算 9.655 FPS，含导出共 214.41 秒 |
| 更新 | 167 版，约 0.806 Hz。Unity 应用 154 版。第 2000 帧显示旧版绘制标记，111001 个可见高斯。旧版在提交绘制前写标记，没有逐版 post-render 证据 |
| 延迟 P50/P95/P99 | 对 167 个触发更新的输入帧，开始读到 Python 收齐快照为 285.689/457.104/516.332 ms。已应用版本的 C# 解码为 46.5/55.2/64.3 ms。均未包含完整的头显显示路径 |
| 驱动提交 | 18270 次，首末跨度 223.354 秒，含停顿 81.794 Hz。相邻时间戳间隔 11/12/13 ms，精度 1 ms，12 次超过 21 ms。两个停顿区间中分别有 13444 ms 和连续 5079、1614 ms 的提交间隙 |
| 头显与交互 | 39 组双路有效采样，1920×1920/眼，末次 90/90 FPS，最长采样间隔 18 秒。全程头显平均帧率未知。眼动选中 7 次、右射线 3 次、左射线 2 次，清除 1 次 |
| 内存 | 22 次系统采样最低剩余提交 14737 MiB、最低可用 RAM 13981 MiB。167 次 NVML 整卡采样最高 3112 MiB。旧记录缺少进程独占峰值和连续系统峰值 |

任务 `20261228_221514_9b95ba` 的模型和记录保存在上述目录的 `out/20261228_221514_9b95ba_office0_2000/`。优先看 `record/stream.json`、`record/train.log`、`record/pairs.json` 和 `record/environment.json`。Unity 的同名 `.host` 保留主机毫秒时间，`.log` 补充双路接收采样。当前本机汇总留在 `Logs/LiveMapChecks/baseline.json`。

跳过发布序号 121–130 和 139–141，分别对应帧 1453–1561 和 1669–1693，步长 12。第一段前出现 Game 失焦，用户反馈当时曾摘下头显或操作电脑。第二段没有同样的失焦证据。GPS-SLAM 继续发布，Unity 主循环与驱动同时出现长间隙。Python 在轮询之间只保留最新完整快照，Unity 接收线程也只有一个等待槽。旧版缺少逐包收发记录，无法给两个位置各自分配跳过次数，也不能断定停顿的唯一根因。

## 本轮实现与独立测试

- **暂停与恢复**。P 控制输入，编辑器暂停另占一个暂停状态。两者都解除后才恢复采集。管道有在途帧，确认前后允许有限推进。普通失焦保持建图。恢复焦点或主循环间隔达到 250 ms 时优先取新版本，允许用最新完整包替换过期上传一次。稳定过载时优先完成当前上传，末版始终可抢先。绘制和选点只使用同一前台版本。
- **逐段核对**。`upstream` 统计按发布序号在请求之间跳过的完整快照，`overwritten` 是已解码的等待包被替代，`superseded` 是上传中的旧包被替代，`undrawn` 是切入后未获得对应渲染回调的版本。每次 Play 使用独立进程与会话 ID，暂停确认不能推进客户端已读帧号。Python 在正常退出或断流时写 `transport.json`，强制终止可能没有归档。
- **计时**。`ageMs` 为 Python 取快照时距发布的时间，`receiveMs` 含分配和读取正文，`decodedMs` 为原位校验和变换，`queueMs` 为等待主线程，`uploadMs` 为分批上传到排序和索引就绪，`readyToDrawMs` 从解码结束到目标渲染回调。收发时间部分重叠。恢复指标 `recoveryMs` 从恢复焦点或发现长间隙的第一帧算到该时刻最新地图的回调。输入恢复从发出继续请求算到更新地图的回调。每半秒保留系统提交和 RAM 使用量的采样峰值。
- **内存与稳定性**。去掉额外整包暂存，几何数据分块读，属性直接填充独占的后台包。旧末版 325571 点按布局计算原临时分配为 28 MiB，新暂存 64 KiB，省去一次 23441112 字节的属性拷贝。分批上传仍为每次最多 24576 点，旧末帧需 14 批，实际 GPU 时间待测。结束时释放备用缓冲，仅保留探索所需的当前地图。大地图 LOD 分发阶段按当前点数遍历，避免使用扩容后未分类的尾部。旧版 Office0 未触发 50 万点的 LOD 门槛。

本轮没有启动 Unity 播放、驱动头显或重新训练。独立 Roslyn 使用本机 Unity 引用分别编译运行时和 Editor 程序集，只有原有两个手势字段未使用警告。GPS-SLAM 38 项 CPU 测试通过。C# 合成慢消费者发布 8 版，轮询跳过 3，接收解码 5，等待槽替换 4，取到末版。跨仓库 CPU 管道实测 3 份、573440 字节、2 条控制响应，末版在继续确认期间完成，正文随后正确读出。静态引用与开关恢复、暂停叠加、半包、NaN、取消重启、低内存、乱序、不同会话、空视野、双眼重复回调和错帧均有独立测试。渲染回调用合成事件验证，真实恢复耗时、PICO 显示与实际峰值仍需复测。

保存的 100 帧末包含 61500 点，新旧接收路径解码结果逐字节一致，与最终 PLY 比较中心坐标差异数为 0。65536 点的内存流微测采用同进程交替 18 次，旧版与新版接收加解码中位数为 4.446 和 4.071 ms，预热后托管分配均为 0。结果仅说明本机该次内存流测试，无法外推真实串流增益。

```powershell
# 以下命令只运行 CPU 测试。不要给管道测试传 -GpsRoot，该参数会启动 CUDA。
./Tools/Test-LiveMapPipe.ps1
./Tools/Test-LiveMapPipe.ps1 -ProtocolRoot $gps
$short = "$gps/build/vr_runs/20261228_220528_b976d6032f39"
./Tools/Test-LiveMapPacket.ps1 -Packet "$short/last.bin" -Count 61500 -Ply "$short/out/20261228_220528_cb0cce_office0_100/model/point_cloud/point_cloud.ply"
./Tools/Test-PreviewPolicy.ps1
./Tools/Test-RoomTurn.ps1
./Tools/Test-UsbGaze.ps1
./Tools/Test-PicoMonitor.ps1
py -3.12 -B Tools/Summarize-LiveMap.py --self-test
Set-Location "$gps/studio"
py -3.12 -B -X utf8 -m unittest test_vr_replay test_stream test_replay.MapProtocol test_library
```
