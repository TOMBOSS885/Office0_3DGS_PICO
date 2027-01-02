"""Shared online mapping service. Inputs: Replica, USB RealSense or a camera relay."""
from __future__ import annotations

import argparse
from contextlib import ExitStack, contextmanager
import ipaddress
import logging
import math
from pathlib import Path
import signal
import sys
import threading

if __package__:
    from .frame_source import Calibration, ReplicaSource, IDENTITY
    from .fusion_mapper import MappingPipeline
    from .gaussian_stream import MapState, StreamServer
    from .gpsslam_mapper import GpsSlamMapper
    from .rgbd_stream import RgbdServer
else:
    from frame_source import Calibration, ReplicaSource, IDENTITY
    from fusion_mapper import MappingPipeline
    from gaussian_stream import MapState, StreamServer
    from gpsslam_mapper import GpsSlamMapper
    from rgbd_stream import RgbdServer

log = logging.getLogger("mapping")


def _is_loopback_bind(bind):
    value = str(bind).strip().lower()
    if value in ("localhost", "ip6-localhost"):
        return True
    try:
        return ipaddress.ip_address(value.split("%", 1)[0]).is_loopback
    except ValueError:
        return False


@contextmanager
def source_stop_scope(source, stop):
    """Wake a physical or remote source when the managed service stops."""
    cancel = getattr(source, "cancel", None)
    if not callable(cancel):
        yield source
        return

    # A finite capture can end long before the TCP service stops. Do not
    # retain the device in a thread waiting for the server to shut down.
    done = threading.Event()

    def watch():
        while not stop.is_set():
            if done.wait(.05):
                return
        try:
            cancel()
        except Exception as exc:
            log.debug("source cancel failed: %s", exc)

    watcher = threading.Thread(target=watch, name="source-cancel", daemon=True)
    watcher.start()
    try:
        yield source
    finally:
        done.set()
        watcher.join(timeout=.5)
        # Normal device teardown belongs to the source context manager.


def open_camera(args, stack):
    if args.source == "realsense":
        if __package__:
            from .realsense_source import RealSenseSource
        else:
            from realsense_source import RealSenseSource
        width, height = args.shape or (640, 480)
        return stack.enter_context(RealSenseSource(width=width, height=height, fps=args.sensor_fps,
                                                  serial=args.serial, require_device_clock=args.device_clock_only,
                                                  warmup_seconds=args.warmup_seconds))
    if args.source == "upstream":
        if __package__:
            from .camera_relay import RemoteCamera
        else:
            from camera_relay import RemoteCamera
        if not args.camera_host:
            raise ValueError("upstream mode requires --camera-host")
        camera = RemoteCamera(args.camera_host, args.camera_port, getattr(args, "stop_event", None))
        # During the initial GSC1 handshake no backend is running yet. Let the
        # service interrupt that read as well as later reads from the mapper.
        if camera.stop_event is None:
            return stack.enter_context(camera)
        with source_stop_scope(camera, camera.stop_event):
            return stack.enter_context(camera)
    if not args.rgbd_dir:
        raise ValueError("Office0 requires --rgbd-dir pointing to the input directory")
    calibration = Calibration(tuple(args.intrinsics), args.depth_units, *(args.shape or (1200, 680)))
    return ReplicaSource(args.rgbd_dir, calibration, args.start, args.frames,
                         args.tracking == "dataset", level_first=args.tracking == "internal")


# Each backend owns its options and run loop, never the camera or TCP listeners.
# New algorithms can publish full arrays or block edits via TrainerBridge.
MAPPERS = {"fusion": MappingPipeline, "gpsslam": GpsSlamMapper}


def serve(args, stop):
    if not (1 <= args.max_points <= 4_000_000 and 1 <= args.fps <= 60 and
            1 <= args.batch <= 120 and
            args.start >= 0 and args.frames >= 0 and math.isfinite(args.depth_units) and args.depth_units > 0):
        raise ValueError("无效的点数、采集、标定或建图参数")
    if args.shape and (min(args.shape) < 3 or max(args.shape) > 4096):
        raise ValueError("unsupported resolution")
    name = getattr(args, "mapper", "fusion")
    backend = MAPPERS[name]
    backend.configure(args)
    if getattr(args, "tracking", None) not in ("dataset", "odometry", "internal"):
        raise ValueError(f"{name}.configure must set tracking to dataset, odometry or internal")
    args.stop_event = stop
    if not _is_loopback_bind(args.bind):
        log.warning("plaintext TCP bind=%s. Use a trusted private network or VPN, not the public internet", args.bind)
    with ExitStack() as stack:
        # Start finite playback only after a viewer has connected. A real device
        # can keep mapping across viewer disconnects. Rejoin gets a full snapshot.
        source = open_camera(args, stack) if args.source == "office0" else None
        state = MapState(source.placement if source else IDENTITY, max_points=args.max_points)
        server = stack.enter_context(StreamServer(state, args.bind, args.port, protocol=args.protocol,
                                                  send_timeout=args.send_timeout,
                                                  announce_camera=not args.no_preview or args.tracking == "internal"))
        print(f"READY {server.port}", flush=True)
        video = None
        if not args.no_preview:
            try:
                video = stack.enter_context(RgbdServer(state.session, args.bind, args.preview_port, fps=args.preview_fps))
                print(f"VIDEO_READY {video.port} {state.session.hex}", flush=True)
            except (OSError,ValueError) as exc:
                log.warning("RGB-D preview disabled: %s", exc)
        log.info("listen bind=%s port=%d session=%s protocol=%s", args.bind, server.port, state.session.hex, args.protocol)
        log.info("source=%s pose=%s fps=%d batch=%d mapper=%s max_points=%d",
                 args.source, args.tracking, args.fps, args.batch, name, args.max_points)
        if source is not None or args.frames:
            while not server.connected.wait(.1):
                if stop.is_set(): return
        # A finite job keeps serving the last snapshot for late viewers. It
        # must not keep the USB device or upstream camera connection open.
        with ExitStack() as capture:
            if stop.is_set():
                return
            if source is None:
                source = open_camera(args, capture)
            if stop.is_set():
                return
            log.info("calibration=%s", source.calibration)
            with source_stop_scope(source, stop):
                backend(source, state, video, args).run(source, args.fps, stop)
        if stop.is_set(): return
        log.info("source released session=%s lastRevision=%d", state.session.hex, state.revision)
        while not stop.wait(.25):
            pass


def monitor(stop):
    try:
        while line := sys.stdin.buffer.raw.readline(128):
            if line.strip() == b"stop":
                break
    except OSError:
        pass
    finally:
        stop.set()


def arguments(argv=None):
    # Select the backend before registering options. Third-party CLI flags
    # cannot collide with or silently configure a different algorithm.
    choice = argparse.ArgumentParser(add_help=False, allow_abbrev=False)
    choice.add_argument("--mapper", choices=MAPPERS, default="fusion",
                        help="Algorithm (default: fusion). Use --mapper NAME --help for its options.")
    selected, _ = choice.parse_known_args(argv)
    parser = argparse.ArgumentParser(description=__doc__, parents=[choice], allow_abbrev=False)
    MAPPERS[selected.mapper].options(parser.add_argument_group(selected.mapper))
    parser.add_argument("--source", choices=("office0", "realsense", "upstream"), default="office0")
    parser.add_argument("--rgbd-dir", type=Path)
    parser.add_argument("--serial", help="optional RealSense serial")
    parser.add_argument("--device-clock-only", action="store_true", help="USB: reject SDK system_time pairs")
    parser.add_argument("--sensor-fps", type=int, default=30)
    parser.add_argument("--warmup-seconds", type=float, default=.8, help="USB exposure settling time before frame 0")
    parser.add_argument("--camera-host", help="camera_relay.py host for upstream mode")
    parser.add_argument("--camera-port", type=int, default=47651)
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=47652)
    parser.add_argument("--protocol", choices=("gsp1","gsp2"), default="gsp2",
                        help="GSP2 lossless blocks and frame IDs, or GSP1 for legacy receivers")
    parser.add_argument("--send-timeout", type=float, default=10.0,
                        help="Maximum seconds per map packet, including initial snapshots")
    parser.add_argument("--preview-port", type=int, default=47653)
    parser.add_argument("--no-preview", action="store_true")
    parser.add_argument("--preview-fps", type=int, default=12)
    parser.add_argument("--fps", type=int, default=12)
    parser.add_argument("--batch", type=int, default=12)
    parser.add_argument("--frames", type=int, default=0, help="0 processes the whole sequence")
    parser.add_argument("--start", type=int, default=0)
    parser.add_argument("--max-points", type=int, default=1_000_000)
    parser.add_argument("--intrinsics", nargs=4, type=float, default=Calibration.intrinsics)
    parser.add_argument("--shape", nargs=2, type=int, help="width height, default Office0 1200 680 or RealSense 640 480")
    parser.add_argument("--depth-units", type=float, default=6553.5)
    parser.add_argument("--managed", action="store_true")
    return parser.parse_args(argv)


def main(argv=None):
    args = arguments(argv)
    logging.basicConfig(stream=sys.stdout, level=logging.INFO,
                        format="%(asctime)s.%(msecs)03d %(levelname)s %(message)s",
                        datefmt="%Y-%m-%dT%H:%M:%S")
    stop = threading.Event()
    if args.managed:
        threading.Thread(target=monitor, args=(stop,), daemon=True).start()
    signal.signal(signal.SIGTERM, lambda *_: stop.set())
    try:
        serve(args, stop)
    except (KeyboardInterrupt, InterruptedError):
        log.info("cancelled")
    except Exception as exc:
        log.error("mapping failed: %s", exc, exc_info=True)
        return 1
    finally:
        log.info("stopped")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
