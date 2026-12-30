"""Launch the unified native GPS-SLAM trainer in a private, disposable workspace."""
from __future__ import annotations

from contextlib import contextmanager, ExitStack
import logging
import os
from pathlib import Path
import subprocess
import tempfile
import threading
import time
import uuid

log = logging.getLogger("gpsslam")
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
MIB = 1 << 20
_last_memory_warning = 0.0


def memory_mib():
    if os.name == "nt":
        import win32api
        info = win32api.GlobalMemoryStatusEx()
        return info["AvailPageFile"] // MIB, info["AvailPhys"] // MIB
    stats = {k: int(v.split()[0]) // 1024 for k, v in
             (line.split(":", 1) for line in Path("/proc/meminfo").read_text().splitlines())}
    return stats["CommitLimit"] - stats["Committed_AS"], stats["MemAvailable"]


def check_memory(start=False, extra_bytes=0):
    global _last_memory_warning
    commit, ram = memory_mib()
    budget = (extra_bytes + MIB - 1) // MIB
    minimum = (10240 + budget, 6144 + budget)
    if commit < minimum[0] or ram < minimum[1]:
        now = time.monotonic()
        if now - _last_memory_warning >= 5.0:
            _last_memory_warning = now
            log.warning("GPS-SLAM memory warning: commit=%d MiB RAM=%d MiB, recommended=%d/%d MiB",
                        commit, ram, minimum[0], minimum[1])
    return commit, ram


def preflight(device):
    commit, ram = check_memory(True)
    try:
        result = subprocess.check_output(
            ["nvidia-smi", "-i", str(device), "--query-gpu=memory.free,memory.total",
             "--format=csv,noheader,nounits"], timeout=4, creationflags=NO_WINDOW)
        free, total = map(int, result.split(b","))
    except (OSError, ValueError, subprocess.SubprocessError) as exc:
        raise RuntimeError(f"无法读取 NVIDIA GPU {device} 可用显存，请检查设备编号和驱动") from exc
    log.info("gps_preflight commitMiB=%d ramMiB=%d gpu=%d freeGpuMiB=%d totalGpuMiB=%d",
             commit, ram, device, free, total)
    if free < 4096:
        log.warning("GPS-SLAM GPU memory warning: freeGpuMiB=%d, recommended=4096", free)
    return total


@contextmanager
def _exclusive_gpu(device):
    """Do not let two copies of this service race through the same GPU preflight."""
    path = Path(tempfile.gettempdir()) / f"roomxr-gpsslam-{device}.lock"
    with path.open("a+b") as lock:
        try:
            if os.name == "nt":
                import msvcrt
                lock.seek(0)
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(lock, fcntl.LOCK_NB | fcntl.LOCK_EX)
        except OSError as exc:
            raise RuntimeError(f"GPU {device} 已有 GPS-SLAM 建图任务") from exc
        yield


def _own_child(proc):
    # If Unity forcibly stops its Python child, Windows also reaps the trainer.
    import win32job
    job = win32job.CreateJobObject(None, "RoomXR_GPS_" + uuid.uuid4().hex)
    kind = win32job.JobObjectExtendedLimitInformation
    info = win32job.QueryInformationJobObject(job, kind)
    info["BasicLimitInformation"]["LimitFlags"] |= win32job.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    win32job.SetInformationJobObject(job, kind, info)
    win32job.AssignProcessToJobObject(job, int(proc._handle))
    return job


class TrainerRuntime:
    """One trainer. Stop and memory protections also run during blocked pipe I/O."""
    def __init__(self, args):
        if not args.gps_root:
            raise ValueError("请选择 GPS-SLAM 仓库目录或设置 GPS_SLAM_ROOT")
        try:
            import yaml
            if os.name == "nt":
                import win32api, win32job
        except ImportError as exc:
            raise RuntimeError("缺少 GPS-SLAM 依赖，请在建图 Python 环境安装 requirements-gpsslam.txt") from exc
        root = Path(args.gps_root).expanduser().resolve()
        default = root / ("build/windows/slam_trainer.exe" if os.name == "nt" else "build/slam_trainer")
        self.exe = Path(os.environ.get("GPS_SLAM_TRAINER", default)).resolve()
        self.template = root / "configs/release/replica/office0.yaml"
        self.device = args.gps_device
        self.env = os.environ.copy()
        for path in (self.exe, self.template):
            if not path.is_file():
                raise FileNotFoundError(f"缺少 GPS-SLAM 文件 {path}")
        if os.name == "nt":
            home = Path(os.environ.get("GPS_SLAM_RUNTIME", root.parent / "runtime/win")).resolve()
            bins = [home / p for p in ("cuda/bin", "libtorch/lib", "opencv/build/x64/vc16/bin")]
            self.env["PATH"] = os.pathsep.join([str(p) for p in bins if p.is_dir()] + [self.env["PATH"]])
        self.touched = time.monotonic()
        self.failure = None

    def _watch(self, proc, stop, done):
        try:
            while not done.wait(.2) and proc.poll() is None:
                if stop.is_set():
                    proc.kill()
                    return
                check_memory()
                if time.monotonic() - self.touched > 60:
                    raise TimeoutError("GPS-SLAM 60 秒无输入或训练进展")
        except Exception as exc:
            self.failure = exc
            if proc.poll() is None:
                proc.kill()

    @contextmanager
    def launch(self, config, stop):
        import yaml
        with ExitStack() as stack:
            stack.enter_context(_exclusive_gpu(self.device))
            self.total_gpu = preflight(self.device)
            if stop.is_set():
                raise InterruptedError()
            work = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="roomxr-gps-")))
            # The trainer recreates its output directory. Never point it at user data.
            (work / "input/depth").mkdir(parents=True)
            (work / "train.yaml").write_text(yaml.safe_dump(config, sort_keys=False), encoding="utf-8")
            proc = subprocess.Popen([str(self.exe), "train.yaml"], cwd=work, env=self.env,
                                    stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, creationflags=NO_WINDOW)
            try:
                if os.name == "nt":
                    stack.callback(_own_child(proc).Close)
                self.touched = time.monotonic()
                done = threading.Event()
                guard = threading.Thread(target=self._watch, args=(proc, stop, done),
                                         name="gps-memory", daemon=True)
                guard.start()
                try:
                    yield proc
                except Exception:
                    if not stop.is_set() and proc.poll() is not None:
                        log.warning("gps_exit code=0x%08x", proc.returncode & 0xffffffff)
                    raise
                finally:
                    done.set()
                    guard.join()
                    if self.failure:
                        raise self.failure
                    if stop.is_set():
                        raise InterruptedError()
            finally:
                if proc.poll() is None:
                    proc.kill()
                proc.wait(timeout=5)
                proc.stdout.close()
                try:
                    proc.stdin.close()
                except OSError:
                    pass
