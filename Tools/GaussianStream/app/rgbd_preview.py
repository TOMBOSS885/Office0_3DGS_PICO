"""Display GSV1 pairs off the Unity render thread. No frames saved to disk."""
from __future__ import annotations

import argparse
import io
import os
import queue
import socket
import sys
import threading
import time
import uuid

import numpy as np
from PIL import Image

if __package__:
    from .rgbd_stream import read_frame
else:
    from rgbd_stream import read_frame


def depth_palette():
    # Fixed 0–6 m scale. Zero depth is invalid, and has its own dark swatch.
    stops = np.array([[255,181,88], [252,226,145], [54,211,182],
                      [32,150,178], [58,90,160], [51,45,103]], dtype=float)
    return np.array([np.interp(np.linspace(0, 5, 256), np.arange(6), ch)
                     for ch in stops.T], dtype=np.uint8).T


PALETTE = depth_palette()


def decode_pair(frame, size):
    with Image.open(io.BytesIO(frame.rgb_jpeg), formats=["JPEG"]) as rgb, \
            Image.open(io.BytesIO(frame.depth_png), formats=["PNG"]) as depth:
        if rgb.size != depth.size or depth.mode not in ("I;16", "I;16B", "I"):
            raise ValueError("RGB 与深度格式或尺寸不匹配")
        if rgb.width * rgb.height > 4096 * 2160 or max(rgb.size) > 4096:
            raise ValueError("图像过大")
        if not (0 < frame.units_per_metre < float("inf")):
            raise ValueError("深度单位无效")
        original = rgb.size
        scale = min(size[0] / rgb.width, size[1] / rgb.height, 1)
        dst = tuple(max(1, round(d * scale)) for d in original)
        rgb.draft("RGB", dst)
        color = rgb.convert("RGB").resize(dst, Image.Resampling.BILINEAR)
        center = depth.getpixel((depth.width // 2, depth.height // 2)) / frame.units_per_metre
        raw = np.asarray(depth.resize(dst, Image.Resampling.NEAREST))
        metres = raw.astype(np.float32) / frame.units_per_metre
        index = np.clip(metres * (255 / 6), 0, 255).astype(np.uint8)
        colors = PALETTE[index]
        colors[raw == 0] = (13, 20, 29)
        return color, Image.fromarray(colors), original, center


def replace_latest(q, item):
    try:
        q.get_nowait()
        replaced = True
    except queue.Empty:
        replaced = False
    q.put_nowait(item)
    return replaced


class PreviewFeed:
    """A single pending pair. Network, JPEG and 16-bit PNG work stay off the UI."""
    def __init__(self, host, port, session, fps):
        self.address = (host, port)
        self.session = session
        self.period = 1 / fps
        self.stop = threading.Event()
        self.complete = threading.Event()
        self.target = None
        self.deadline = 0.
        self.pending = queue.Queue(maxsize=1)
        self.frames = queue.Queue(maxsize=1)
        self.status = "正在连接"
        self.size = (420, 238)
        self.received = 0
        self.discarded = 0
        self.skipped_display = 0
        self.decode_errors = 0
        self.last_id = self.last_stamp = -1
        self.clock_errors = 0
        self.bytes = 0

    def finish(self, target=None):
        """Only the Tk consumer acknowledges a normal end. Stop/EOF still cancel."""
        if not self.complete.is_set():
            self.target = target
            self.deadline = time.monotonic() + 2.5
            self.complete.set()

    def result(self, shown_id, now):
        if not self.complete.is_set():
            return None
        if shown_id >= 0 and shown_id == self.last_id:
            if self.target is None or shown_id >= self.target:
                return "drained"
        return "timeout" if now >= self.deadline else None

    def receive(self):
        previous = ""
        while not self.stop.is_set():
            try:
                with socket.create_connection(self.address, timeout=2) as sock:
                    sock.settimeout(4)
                    self.status = "等待首帧"
                    while not self.stop.is_set():
                        frame = read_frame(sock)
                        self.bytes += len(frame.rgb_jpeg) + len(frame.depth_png)
                        if frame.session != self.session:
                            raise ValueError("地图与图像会话不匹配")
                        now = time.monotonic()
                        if frame.frame_id <= self.last_id:
                            self.discarded += 1
                            continue
                        if frame.timestamp_us <= self.last_stamp:
                            self.clock_errors += 1
                            self.discarded += 1
                            if self.clock_errors == 1:
                                print(f"WAIT RGB-D 时间戳未递增，忽略帧 {frame.frame_id}", flush=True)
                            self.status = "相机时间戳异常"
                            continue
                        self.last_id, self.last_stamp = frame.frame_id, frame.timestamp_us
                        self.received += 1
                        if replace_latest(self.pending, (frame, now)):
                            self.discarded += 1
                        self.status = "正在接收"
                        previous = ""
            except (OSError, EOFError, ValueError, Image.DecompressionBombError, SyntaxError) as exc:
                if self.stop.is_set():
                    break
                if isinstance(exc, ValueError):
                    self.status = "会话不匹配，等待重连" if "会话" in str(exc) else "图像无效，等待重连"
                else:
                    self.status = "视频断开，正在重连"
                if self.status != previous:
                    print(f"WAIT {self.status} ({type(exc).__name__})", flush=True)
                    previous = self.status
                self.stop.wait(1)

    def decode(self):
        while not self.stop.is_set():
            try:
                frame, now = self.pending.get(timeout=.25)
            except queue.Empty:
                continue
            start = time.monotonic()
            try:
                pair = decode_pair(frame, self.size)
            except (OSError, ValueError, Image.DecompressionBombError, SyntaxError):
                self.decode_errors += 1
                self.status = "图像解码失败"
                continue
            if replace_latest(self.frames, (frame.frame_id, frame.revision, frame.timestamp_us, now, pair)):
                self.skipped_display += 1
            # Wake the decoder early for the last pending pair, even at 1 Hz.
            if not self.complete.is_set():
                self.complete.wait(max(0, self.period - (time.monotonic() - start)))


def monitor_stdin(feed):
    # Closing Unity, exiting Play or reloading assemblies closes this pipe.
    try:
        while line := sys.stdin.buffer.raw.readline(128):
            command = line.strip()
            if command == b"complete":
                feed.finish()
            elif command.startswith(b"complete ") and command[9:].isdigit():
                feed.finish(int(command[9:]))
            elif command == b"stop":
                break
    except OSError:
        pass
    finally:
        feed.stop.set()


BG, PANEL, INK, SOFT, ACCENT, AMBER = "#10181f", "#19242f", "#f0f5f8", "#a4b7c8", "#50dec3", "#f7b76b"


def windows_focus_guard(editor_pid):
    """Return focus only when this preview displaced the foreground editor."""
    if not editor_pid or sys.platform != "win32":
        return lambda: None
    import ctypes
    from ctypes import wintypes
    user = ctypes.windll.user32
    user.GetForegroundWindow.restype = wintypes.HWND

    def owner(hwnd):
        pid = wintypes.DWORD()
        user.GetWindowThreadProcessId(wintypes.HWND(hwnd), ctypes.byref(pid))
        return pid.value

    before = user.GetForegroundWindow()
    if not before or owner(before) != editor_pid:
        return lambda: None

    def restore():
        current = user.GetForegroundWindow()
        if current and owner(current) == os.getpid() and owner(before) == editor_pid:
            user.SetForegroundWindow(wintypes.HWND(before))
    return restore


def show(args, feed):
    restore = windows_focus_guard(args.editor_pid)
    import tkinter as tk
    from PIL import ImageTk

    root = tk.Tk()
    root.withdraw()
    root.title("RGB-D  |  原始相机画面")
    root.configure(background=BG)
    sw, sh = root.winfo_screenwidth(), root.winfo_screenheight()
    w = min(830, max(600, int(sw * .43)))
    h = round((w-44)*.283) + 157
    root.geometry(f"{w}x{h}+{max(0, sw-w-30)}+{max(0, sh-h-98)}")
    root.minsize(580,310)
    root.columnconfigure(0, weight=1)
    root.rowconfigure(2, weight=1)

    def label(parent, text="", color=INK, size=10, bold=False, bg=BG):
        return tk.Label(parent, text=text, fg=color, bg=bg, anchor="w", borderwidth=0,
                        font=("Microsoft YaHei UI", size, "bold" if bold else "normal"))

    header = tk.Frame(root, bg=BG)
    header.grid(row=0, column=0, sticky="ew", padx=16, pady=(12,7))
    title = "Office0   /   建图输入 RGB-D" if args.office else "外部输入   /   原始 RGB-D 画面"
    label(header, title, size=12, bold=True).pack(side="left")
    status = label(header, "正在连接", AMBER, bold=True)
    status.pack(side="right")
    captions = tk.Frame(root, bg=BG)
    captions.grid(row=1, column=0, sticky="ew", padx=16, pady=(0,5))
    captions.columnconfigure((0,1), weight=1, uniform="captions")
    label(captions,"RGB    彩色相机", SOFT, 9, True).grid(row=0,column=0,sticky="w")
    label(captions,"DEPTH    深度 · 伪彩色", SOFT, 9, True).grid(row=0,column=1,sticky="w",padx=5)

    panes = tk.Frame(root, bg=BG)
    panes.grid(row=2, column=0, sticky="nsew", padx=16)
    panes.columnconfigure((0,1), weight=1, uniform="frames")
    panes.rowconfigure(0, weight=1)
    views = []
    for i in range(2):
        view = tk.Canvas(panes, bg=PANEL, width=1, height=1, highlightthickness=0)
        view.grid(row=0, column=i, sticky="nsew", padx=(0,5) if not i else (5,0))
        view.create_text(0, 0, text="等待配对图像", fill=SOFT, tags="waiting",font=("Microsoft YaHei UI",10))
        view.create_image(0, 0, tags="pixels")
        views.append(view)

    meta = tk.Frame(root, bg=BG)
    meta.grid(row=3, column=0, sticky="ew", padx=16, pady=(8,0))
    detail = label(meta,"等待视频通道", size=9)
    detail.pack(side="left")
    center = label(meta,"", SOFT, 9)
    center.pack(side="right")
    footer = tk.Frame(root, bg=BG)
    footer.grid(row=4, column=0, sticky="ew", padx=16,pady=(5,12))
    message = "与建图共用输入 · 独立于头显视角"
    label(footer, message, SOFT, 9).pack(side="left")
    label(footer, "6 m+   黑色无效", SOFT, 8).pack(side="right", padx=(6,0))
    bar = tk.Canvas(footer, bg=BG, width=106, height=8, highlightthickness=0)
    bar.pack(side="right")
    for x, c in enumerate(PALETTE[np.linspace(0,255,106).astype(int)]):
        bar.create_line(x,0,x,8,fill="#%02x%02x%02x" % tuple(c))
    label(footer, "近   0 m", SOFT, 8).pack(side="right", padx=(0,6))

    def layout(event):
        feed.size = (max(12, event.width), max(12, event.height))
        for view in views:
            for tag in ("waiting","pixels"):
                view.coords(tag, event.width//2, event.height//2)
    views[0].bind("<Configure>", layout)
    root.protocol("WM_DELETE_WINDOW", feed.stop.set)
    root.update_idletasks()
    if sys.platform == "win32":
        # Make only this preview nonactivating. Never take focus from Game/XR.
        import ctypes
        from ctypes import wintypes
        user = ctypes.windll.user32
        user.GetParent.restype = wintypes.HWND
        hwnd = wintypes.HWND(user.GetParent(wintypes.HWND(root.winfo_id())))
        style = user.GetWindowLongW(hwnd,-20)
        user.SetWindowLongW(hwnd,-20,style | 0x08000000)  # WS_EX_NOACTIVATE
        # deiconify() raises and activates Tk's window on Windows. Map
        # the wrapper with SW_SHOWNOACTIVATE instead, then keep it visible.
        user.SetWindowPos(hwnd, wintypes.HWND(-1),0,0,0,0,0x0053)
        restore()
        root.after(100, restore)
    else:
        root.deiconify()

    shown = 0
    last = report = 0
    previous_shown = 0
    reported_rev = last_reported_id = -1
    display_fps = 0.
    current = None
    size = None
    result = "cancelled"

    def tick():
        nonlocal shown, last, report, previous_shown, display_fps, current, size, reported_rev, last_reported_id, result
        if feed.stop.is_set():
            root.destroy()
            return
        now = time.monotonic()
        try:
            current = feed.frames.get_nowait()
            last = current[3]
            shown += 1
            size = None
        except queue.Empty:
            pass
        # Completion is independent of map revision. The camera may have
        # advanced during tracking loss or while no geometry changed.
        final_report = current and feed.complete.is_set() and current[0] != last_reported_id
        if current and (size != feed.size or final_report):
            frame_id, rev, stamp, _, (color, depth, wh, distance) = current
            size = feed.size
            for view, img in zip(views,(color,depth)):
                view.itemconfigure("waiting",state="hidden")
                view.photo = ImageTk.PhotoImage(img)
                view.itemconfigure("pixels",image=view.photo)
            sample_fps = not report or now-report >= 1
            if sample_fps:
                if report: display_fps = (shown - previous_shown) / max(.001,now-report)
                previous_shown, report = shown, now
            if sample_fps or rev != reported_rev or final_report:
                reported_rev = rev
                last_reported_id = frame_id
                print(f"FRAME id={frame_id} rev={rev} timestampUs={stamp} session={feed.session.hex} shown={shown} received={feed.received} "
                      f"fps={display_fps:.1f} size={wh[0]}x{wh[1]} bytes={feed.bytes}",flush=True)
            version = f"v{rev}" if rev else "未关联版本"
            detail.configure(text=f"帧 {frame_id:,}    {wh[0]} × {wh[1]}    {display_fps:.1f} FPS    {version}")
            center.configure(text=f"中心深度  {distance:.2f} m" if distance > 0 else "中心深度无效")
        outcome = feed.result(current[0] if current else -1, now)
        if outcome:
            result = outcome
            feed.stop.set()
            root.after_idle(root.destroy)
            return
        if feed.complete.is_set():
            state, color = "正在等待最后一帧", SOFT
        elif shown and now-last < 1.6 and feed.status == "正在接收":
            state, color = "●   视频在线", ACCENT
        else:
            state, color = ("画面已停更" if feed.status == "正在接收" else feed.status), AMBER
        if status.cget("text") != state:
            status.configure(text=state, fg=color)
            print(f"STATE {state}",flush=True)
        root.after(32,tick)

    threading.Thread(target=feed.decode, name="GSV1 decode", daemon=True).start()
    threading.Thread(target=feed.receive, name="GSV1", daemon=True).start()
    tick()
    root.mainloop()
    print(f"CLOSED shown={shown} last={current[0] if current else -1} received={feed.received} "
          f"discarded={feed.discarded + feed.decode_errors + feed.skipped_display} bytes={feed.bytes} "
          f"session={feed.session.hex} timestampUs={current[2] if current else -1} "
          f"result={result} decodeErrors={feed.decode_errors} skippedDisplay={feed.skipped_display} "
          f"clockErrors={feed.clock_errors}", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=47653)
    parser.add_argument("--session", required=True, type=uuid.UUID)
    parser.add_argument("--fps", type=int, default=12, choices=range(1,31))
    parser.add_argument("--managed", action="store_true")
    parser.add_argument("--editor-pid", type=int)
    parser.add_argument("--office", action="store_true")
    args = parser.parse_args()
    feed = PreviewFeed(args.host, args.port, args.session, args.fps)
    if args.managed:
        threading.Thread(target=monitor_stdin, args=(feed,), daemon=True).start()
    try:
        show(args,feed)
    finally:
        feed.stop.set()


if __name__ == "__main__":
    main()
