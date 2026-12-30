"""Build a portable source-only server archive without models or user settings."""
import hashlib
from pathlib import Path
import subprocess
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
FILES = ("camera_relay.py", "frame_source.py", "full_map.py", "gaussian_fusion.py",
         "gaussian_stream.py", "map_server.py", "odometry.py", "realsense_source.py",
         "rgbd_stream.py", "trainer_bridge.py", "gpsslam_adapter.py", "gpsslam_mapper.py",
         "gpsslam_runtime.py", "requirements.txt", "requirements-gpsslam.txt", "README.md")


def build():
    output = ROOT / "Builds" / "GaussianStream-Server.zip"
    output.parent.mkdir(exist_ok=True)
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    sources = [HERE / name for name in FILES]
    sources.append(ROOT / "Docs" / "GaussianStream.md")
    tracked = [str(p.relative_to(ROOT)) for p in (*sources, Path(__file__).resolve())]
    dirty = subprocess.check_output(["git", "status", "--porcelain", "--", *tracked], cwd=ROOT)
    stamp = commit + (" + local edits" if dirty else "")
    temporary = output.with_suffix(".tmp")
    files = {path.name: path.read_bytes().replace(b"\r\n", b"\n") for path in sources}
    files["VERSION.txt"] = f"{stamp}\nGSP2 / GSP1 / GSV1 / GSC1\n".encode()
    with ZipFile(temporary, "w") as archive:
        for name, data in files.items():
            entry = ZipInfo(name)
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, data, compress_type=ZIP_DEFLATED)
    with ZipFile(temporary) as archive:
        if archive.testzip() or any(archive.read(name) != data for name, data in files.items()):
            raise OSError("archive verification failed")
    temporary.replace(output)
    digest = hashlib.sha256(output.read_bytes()).hexdigest()
    output.with_suffix(".zip.sha256").write_text(f"{digest}  {output.name}\n", encoding="ascii", newline="\n")
    print(f"{output}  {output.stat().st_size} bytes  {stamp}")
    print(digest)


if __name__ == "__main__":
    build()
