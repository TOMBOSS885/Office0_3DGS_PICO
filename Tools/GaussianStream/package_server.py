"""Build a portable source-only server archive without models or user settings."""
import hashlib
from pathlib import Path
import subprocess
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
ENTRYPOINTS = ("camera_relay.py", "map_server.py", "rgbd_preview.py")
ROOT_FILES = (*ENTRYPOINTS, "requirements.txt", "requirements-gpsslam.txt", "README.md")


def build():
    output = ROOT / "Builds" / "GaussianStream-Server.zip"
    output.parent.mkdir(exist_ok=True)
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    # Keep package paths for nested backends. Only ship Git-managed source,
    # never scratch scripts or local configuration beside an adapter.
    sources = {name: HERE / name for name in ROOT_FILES}
    modules = subprocess.check_output(["git", "ls-files", "-z", "--", "app/*.py"], cwd=HERE)
    for name in modules.decode("utf-8").split("\0"):
        if name:
            sources[name] = HERE / name
    sources["GaussianStream.md"] = ROOT / "Docs" / "GaussianStream.md"
    tracked = [str(p.relative_to(ROOT)) for p in (*sources.values(), Path(__file__).resolve())]
    dirty = subprocess.check_output(["git", "status", "--porcelain", "--", *tracked], cwd=ROOT)
    stamp = commit + (" + local edits" if dirty else "")
    temporary = output.with_suffix(".tmp")
    files = {name: path.read_bytes().replace(b"\r\n", b"\n") for name, path in sources.items()}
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
