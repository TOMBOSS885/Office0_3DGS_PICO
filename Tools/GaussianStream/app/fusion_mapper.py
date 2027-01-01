"""Lightweight online fusion backend. The service owns the source and listeners."""
import logging
import time

if __package__:
    from .frame_source import validate_input
    from .gaussian_fusion import GaussianFusion
    from .gaussian_stream import Tag
    from .odometry import RgbdOdometry
else:
    from frame_source import validate_input
    from gaussian_fusion import GaussianFusion
    from gaussian_stream import Tag
    from odometry import RgbdOdometry

log = logging.getLogger("mapping")


class MappingPipeline:
    """One calibrated stream, one pose provider, one map. No per-source fusion path."""
    @staticmethod
    def options(parser):
        parser.add_argument("--tracking", choices=("dataset", "odometry"),
                            help="Fusion only: dataset poses on Office0, otherwise RGB-D odometry")
        parser.add_argument("--stride", type=int, default=7)
        parser.add_argument("--voxel-mm", type=int, default=16)

    @staticmethod
    def configure(args):
        if not (2 <= args.stride <= 40 and 5 <= args.voxel_mm <= 100):
            raise ValueError("无效的表面融合参数")
        args.tracking = args.tracking or ("dataset" if args.source == "office0" else "odometry")
        if args.source != "office0" and args.tracking == "dataset":
            raise ValueError("dataset poses only exist in Office0")

    def __init__(self, source, state, video, args):
        log.info("fusion_config stride=%d voxel_mm=%d", args.stride, args.voxel_mm)
        self.state, self.video = state, video
        self.calibration = source.calibration
        self.mapper = GaussianFusion(intrinsics=self.calibration.intrinsics, voxel_size=args.voxel_mm/1000,
                                     stride=args.stride, max_points=args.max_points)
        self.tracker = None
        if args.tracking == "odometry":
            self.tracker = RgbdOdometry(intrinsics=self.calibration.intrinsics)
        self.batch = args.batch
        self.total = getattr(source, "total", args.frames)
        self.read = self.integrated = self.lost = self.published_points = 0
        self.input_gaps = self.no_depth = 0
        self.previous_id = self.previous_stamp = -1
        self.last_good = -1
        self.last_stamp = 0
        self.tracking = True

    def publish(self):
        begin = time.perf_counter()
        blocks = self.mapper.flush()
        if not blocks:
            return
        source = self.last_good, self.last_stamp
        if self.state.revision == 0:
            revision = self.state.publish_snapshot(blocks, source=source)
        else:
            tag = Tag.EXTEND if self.mapper.count > self.published_points else Tag.RESCAN
            revision = self.state.publish_delta(blocks, tag, source=source)
        self.published_points = self.mapper.count
        log.info("map rev=%d input=%d integrated=%d points=%d changed=%d blocks=%d "
                 "session=%s timestampUs=%d publishMs=%.2f", revision, self.last_good,
                 self.integrated, self.mapper.count, sum(b.count for b in blocks), len(blocks),
                 self.state.session.hex, self.last_stamp, (time.perf_counter()-begin)*1000)

    def process(self, frame, final):
        number, stamp = validate_input(frame, self.calibration, self.previous_id, self.previous_stamp)
        if self.previous_id >= 0:
            self.input_gaps += number - self.previous_id - 1
        self.previous_id, self.previous_stamp = number, stamp
        self.read += 1
        units = self.calibration.units
        pose = self.tracker.track(frame.rgb, frame.depth, units) if self.tracker else frame.pose
        if pose is None:
            self.lost += 1
            if self.tracking:
                log.warning("tracking lost input=%d reason=%s, fusion paused", frame.frame_id,
                            self.tracker.status if self.tracker else "missing pose")
            self.tracking = False
        else:
            if not self.tracking:
                log.info("tracking recovered input=%d", frame.frame_id)
            self.tracking = True
            if self.mapper.integrate(frame.rgb, frame.depth, pose, units):
                self.integrated += 1
                self.last_good, self.last_stamp = number, stamp
            else:
                self.no_depth += 1
        if final or self.state.revision == 0 or self.read % self.batch == 0:
            self.publish()
        # A dropped pose never freezes the operator's camera view.
        if self.video is not None:
            try:
                self.video.publish_input(frame, units, self.state.revision)
            except (ValueError, RuntimeError, OSError) as exc:
                log.warning("preview input=%d %s", frame.frame_id, exc)

    def run(self, source, fps, stop):
        start = time.perf_counter()
        next_log = start + 1
        while not stop.is_set():
            tick = time.perf_counter()
            try:
                frame = source.read()
            except InterruptedError:
                if stop.is_set():
                    return
                raise
            if stop.is_set():
                return
            final = self.total > 0 and self.read + 1 == self.total
            self.process(frame, final)
            now = time.perf_counter()
            if now >= next_log or final:
                elapsed = max(.001, now - start)
                log.info("fusion done=%d total=%s input=%d rev=%d points=%d fps=%.2f integrated=%d "
                         "lost=%d noDepth=%d inputGaps=%d tracking=%s",
                         self.read, self.total or "live", frame.frame_id, self.state.revision, self.mapper.count,
                         self.read / elapsed, self.integrated, self.lost, self.no_depth, self.input_gaps,
                         "ok" if self.tracking else "lost")
                next_log = now + 1
            if final:
                if not self.state.revision:
                    raise ValueError("未生成有效高斯，请检查深度和位姿")
                log.info("finished frames=%d rev=%d points=%d integrated=%d lost=%d noDepth=%d inputGaps=%d seconds=%.2f",
                         self.read, self.state.finish(), self.mapper.count, self.integrated, self.lost,
                         self.no_depth, self.input_gaps, now-start)
                if self.video is not None:
                    self.video.flush(.5)
                return
            stop.wait(max(0, 1/fps - (now-tick)))
