"""GPS-SLAM RGB-D backend. Only this module knows the native trainer's live protocol."""
from __future__ import annotations

from collections import deque
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from io import BytesIO
import logging
import math
import os
import struct
import threading
import time

from PIL import Image

if __package__:
    from .gpsslam_adapter import LIVE_MAP_LAYOUT, live_map_bytes, unpack_live_map
    from .gpsslam_runtime import TrainerRuntime, check_memory
    from .trainer_bridge import TrainerBridge
else:
    from gpsslam_adapter import LIVE_MAP_LAYOUT, live_map_bytes, unpack_live_map
    from gpsslam_runtime import TrainerRuntime, check_memory
    from trainer_bridge import TrainerBridge

log = logging.getLogger("gpsslam")

# Same local solve settings as the existing unified trainer runs.
# The publication/optimization interval is a separate, shared UI option.
PRESETS = {"quick": (14, 10000, .019), "balanced": (36, 16200, .014),
           "detail": (50, 21500, .009)}
LOOKAHEAD = 4


def training_config(template, cal, args):
    import yaml  # Optional for the CPU mapper and camera relay.
    config = yaml.safe_load(template.read_text(encoding="utf-8"))
    iters, cap, threshold = PRESETS[args.gps_preset]
    if (len(cal.intrinsics) != 4 or min(*cal.intrinsics[:2], cal.units) <= 0
            or not all(math.isfinite(v) for v in (*cal.intrinsics, cal.units))):
        raise ValueError("GPS-SLAM 需要有效的相机内参和深度单位")
    config.update(workspace_dir="map", work_mode="train", dev_id=args.gps_device)
    config["READER"].update(stream_frames=True, input_dir="input", depth_path="depth",
                            pcd_name="none", start_frame=0, downscale_factor=1, test_split_interval=-1,
                            intrinsics=list(cal.intrinsics), image_shape=[cal.width, cal.height],
                            depth_scale=cal.units)
    pipe = config["PIPE"]
    # C++ creates these directories with overwrite enabled; keep every path
    # inside the launcher's temporary workspace even for a customized template.
    pipe.update(model_path="/gs_model", log_path="/log", eval_path="/val",
                live_rgbd=True, stream_depth_scale=cal.units, voxel_blocks=args.gps_blocks,
                keyframe_rgb=args.gps_rgb, offload_keyframes=True, log_slam_state=False,
                save_after_train=False, eval_after_train=False, enable_densify=False,
                max_new_gaussians=cap, color_error_thres=threshold, new_gs_sample_ratio=.04,
                local_opt_iters=iters, local_opt_interval=args.batch,
                localframe_cam_window_interval=args.batch // 2 if args.batch % 2 == 0 else args.batch,
                keyframe_select_max=5, keyframe_theta_thres=22, keyframe_trans_thres=.26,
                preserve_on_loss=True, max_pose_step_m=.30, max_pose_turn_deg=25)
    pipe.pop("stream_last_id", None)
    pipe["TSDF"].update(use_gt_pose=False, voxel_size=.007, trunc_dist=.026,
                        saved_mesh="", saved_engine="", saved_images="raycasted")
    pipe["remove_configs"].update(small_scale_thres=.0008, large_scale_thres=.075)
    pipe["vis_configs"].update(alpha_vis_max=.98)
    config["MODEL"].update(render_method="raw", sh_degree=2, default_opacities=.68, max_init_scale=.026)
    return config


def encode_input(frame):
    # Reuse encoded Office0/relay pairs. For direct USB, keep RGB8 and Z16
    # lossless on the local training pipe. GSV1 has its own JPEG preview.
    def png(array):
        out = BytesIO()
        Image.fromarray(array).save(out, "PNG", compress_level=1)
        return out.getvalue()

    return frame.jpeg or png(frame.rgb), frame.png or png(frame.depth)


def write_input(pipe, pair, step, final):
    color, depth = pair
    pipe.write(struct.pack("<4I", step - 1, final, len(color), len(depth)))
    pipe.write(color)
    pipe.write(depth)
    pipe.flush()


@contextmanager
def capture_ahead(source, bridge, fps, total, stop):
    """Keep reading during local solves, never queue an unbounded camera history."""
    closing = threading.Event()
    next_at = 0.

    def read(step):
        nonlocal next_at
        closing.wait(max(0., next_at - time.monotonic()))
        if closing.is_set() or stop.is_set():
            raise InterruptedError()
        next_at = time.monotonic() + 1 / fps
        frame = source.read()
        if closing.is_set() or stop.is_set():
            raise InterruptedError()
        bridge.on_input(step, frame)
        return step, frame.frame_id, frame.timestamp_us, encode_input(frame)

    with ThreadPoolExecutor(1, thread_name_prefix="gps-camera") as worker:
        def pairs():
            queue = deque()
            step = 0
            while not stop.is_set():
                while len(queue) < LOOKAHEAD and (not total or step < total):
                    step += 1
                    queue.append(worker.submit(read, step))
                if not queue:
                    return
                yield queue.popleft().result()
        try:
            yield pairs()
        finally:
            closing.set()
            cancel = getattr(source, "cancel", None)
            if callable(cancel):
                try:
                    cancel()
                except Exception as exc:
                    log.debug("camera cancel failed: %s", exc)


def read_event(pipe):
    """Stop only at protocol boundaries, never scan a binary payload for text."""
    while True:
        line = pipe.readline(8192)
        if not line:
            raise EOFError("GPS-SLAM 意外退出，请检查训练器版本、运行库和显存")
        if not line.endswith(b"\n"):
            # indicators prints a padded progress bar on redirected Windows
            # stdout. Drain it in bounded chunks, never relax the map parser.
            if line.startswith(b"\r[") and b"Convert camera:" in line:
                while len(line) == 8192 and not line.endswith(b"\n"):
                    line = pipe.readline(8192)
                if line.endswith(b"\n"):
                    continue
            raise ValueError("GPS-SLAM 控制行不完整")
        if line.startswith((b"LIVE_", b"PROGRESS ")):
            return line.decode("ascii").split()
        if line.startswith((b"STORAGE ", b"TRACK_JUMP", b"GPU memory usage:", b"train finish")):
            log.info("native %s", line.decode("utf-8", "replace").strip())
        if line.startswith(b"GPS-SLAM failed:"):
            raise RuntimeError(line.decode("utf-8", "replace").strip())


class GpsSlamMapper:
    @staticmethod
    def options(parser):
        parser.add_argument("--gps-root", default=os.environ.get("GPS_SLAM_ROOT"),
                            help="Unified GPS-SLAM repository with the live trainer")
        parser.add_argument("--gps-device", type=int, default=0, help="NVIDIA GPU index")
        parser.add_argument("--gps-preset", choices=PRESETS, default="quick")
        parser.add_argument("--gps-blocks", type=int, default=98304)
        parser.add_argument("--gps-rgb", choices=("uint8", "float32"), default="uint8")

    @staticmethod
    def configure(args):
        if getattr(args, "tracking", None) not in (None, "internal"):
            raise ValueError("GPS-SLAM 自行跟踪位姿，请移除 --tracking")
        if args.gps_device < 0 or not 16384 <= args.gps_blocks <= 262144 or args.gps_blocks % 16:
            raise ValueError("GPU 编号应非负，TSDF 块数为 16384–262144 内 16 的倍数")
        if args.frames == 1:
            raise ValueError("GPS-SLAM 至少需要两帧")
        args.tracking = "internal"

    def __init__(self, source, state, video, args):
        self.total = getattr(source, "total", args.frames)
        if self.total == 1:
            raise ValueError("GPS-SLAM 至少需要两帧")
        self.runtime = TrainerRuntime(args)
        self.config = training_config(self.runtime.template, source.calibration, args)
        self.bridge = TrainerBridge(state, video, source.calibration, history=LOOKAHEAD + 1)
        self.interval = args.batch
        self.mapped = self.gaps = 0
        self.last_id = -1
        log.info("gps_start trainer=%s preset=%s interval=%d iters=%d blocks=%d rgb=%s gpu=%d",
                 self.runtime.exe, args.gps_preset, self.interval, PRESETS[args.gps_preset][0],
                 args.gps_blocks, args.gps_rgb, args.gps_device)

    def _receive_step(self, pipe, step, final):
        # The unified trainer emits POSE for each tracked frame. At a local
        # solve (including the final frame), MAP + binary precede PROGRESS.
        event = read_event(pipe)
        if event[0] == "LIVE_PARTIAL":
            if list(map(int, event[1:])) != [self.mapped, step] or not self.mapped:
                raise ValueError("GPS-SLAM 截断帧号不匹配")
            log.warning("GPS-SLAM 跟踪中断，保留最后有效地图 partial=%d failed=%d input=%d",
                        self.mapped, step, self.last_id)
            return False
        if (len(event) != 14 or event[0] != "LIVE_POSE" or int(event[1]) != step
                or not all(math.isfinite(float(x)) for x in event[2:])):
            raise ValueError(f"GPS-SLAM 第 {step} 帧跟踪异常或位姿乱序")
        if step == 1 or ((step - 1) % self.interval and not final):
            return True

        event = read_event(pipe)
        count = 0
        if event[0] == "LIVE_MAP":
            _, source, size = event
            if int(source) != step:
                raise ValueError(f"LIVE_MAP step={source} expected={step}")
            count = int(size)
            limit = self.bridge.state.max_points
            size = live_map_bytes(count, limit)
            # Budget the native packet, converted rows, spatial sort and new
            # immutable blocks before reading a multi-million-Gaussian export.
            check_memory(extra_bytes=5 * size)
            data = pipe.read(size)
            if len(data) != size:
                raise EOFError(f"LIVE_MAP truncated: {len(data)}/{size}")
            centers, packed = unpack_live_map(count, data, limit, layout=LIVE_MAP_LAYOUT,
                                              covariance_unit="cm2")
            event = read_event(pipe)
        if event[0] != "PROGRESS":
            raise ValueError(f"GPS-SLAM 未确认第 {step} 帧优化结果")
        info = dict(item.split("=", 1) for item in event[1:])
        if int(info["frame"]) != step or int(info["gs"]) != count:
            raise ValueError("GPS-SLAM 进度与高斯导出不一致")
        blocks, gpu = int(info["blocks_free"]), int(info["gpu_MB"])
        log.info("gps_update step=%d input=%d points=%d keyframes=%s blocksFree=%d gpuMiB=%d",
                 step, self.last_id, count, info["keyframes"], blocks, gpu)
        if blocks <= 1:
            raise MemoryError("GPS-SLAM TSDF 块池已满，请分段建图")
        if gpu + 1024 > self.runtime.total_gpu:
            log.warning("GPS-SLAM GPU memory warning: usedMiB=%d totalMiB=%d", gpu, self.runtime.total_gpu)
        # Only commit a fully received export after the trainer confirms it.
        if count:
            self.bridge.publish(step, centers, packed)
            self.mapped = step
        return True

    def run(self, source, fps, stop):
        state = self.bridge.state
        with self.runtime.launch(self.config, stop) as proc:
            try:
                ready = read_event(proc.stdout)
            except EOFError as exc:
                raise RuntimeError("GPS-SLAM 启动失败，请检查支持 LIVE_READY 的训练器及 CUDA、LibTorch 和 OpenCV 运行库") from exc
            if ready != ["LIVE_READY"]:
                raise RuntimeError("需要支持 LIVE_READY 的统一版 GPS-SLAM 训练器")
            log.info("gps_ready session=%s", state.session.hex)
            start = report = time.monotonic()
            last_stamp = max_gap = 0
            with capture_ahead(source, self.bridge, fps, self.total, stop) as pairs:
                for step, frame_id, stamp, pair in pairs:
                    if stop.is_set():
                        return
                    final = step == self.total
                    if self.last_id >= 0:
                        self.gaps += frame_id - self.last_id - 1
                        max_gap = max(max_gap, stamp - last_stamp)
                    self.last_id, last_stamp = frame_id, stamp
                    write_input(proc.stdin, pair, step, final)
                    ok = self._receive_step(proc.stdout, step, final)
                    now = self.runtime.touched = time.monotonic()
                    if now >= report or final or not ok:
                        log.info("gps_progress done=%d total=%s mapped=%d input=%d inputGaps=%d "
                                 "rev=%d fps=%.2f maxSourceGapMs=%.1f", step, self.total or "live",
                                 self.mapped, self.last_id, self.gaps, state.revision,
                                 step / max(.001, now - start), max_gap / 1000)
                        report = now + 1
                    if final or not ok:
                        break
            if stop.is_set():
                return
            proc.stdin.close()
            # Drain the small native epilogue before checking the exit code.
            for line in proc.stdout:
                if line.startswith((b"GPS-SLAM failed:", b"LIVE_")):
                    raise RuntimeError(line[:256].decode("utf-8", "replace"))
            if proc.wait(timeout=5) or not self.mapped or (ok and self.mapped != step):
                raise RuntimeError("GPS-SLAM 未导出有效末图，请检查相机深度、跟踪和训练日志")
        log.info("gps_finished status=%s steps=%d mapped=%d rev=%d",
                 "complete" if ok else "partial", step, self.mapped, state.finish(partial=not ok))
        if self.bridge.video:
            self.bridge.video.flush(.5)
