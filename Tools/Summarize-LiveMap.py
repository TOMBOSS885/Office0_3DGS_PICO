"""Read-only audit of a completed Office0 VR replay. JSON null means unknown.

py -3.12 -B Tools/Summarize-LiveMap.py --run PATH --log PATH [--driver PATH] [--editor PATH]
py -3.12 -B Tools/Summarize-LiveMap.py --self-test
"""
import argparse
import json
import math
import re
import sys
from collections import Counter
from datetime import datetime, time, timedelta
from pathlib import Path, PureWindowsPath
from statistics import mean


def require(ok, message):
    if not ok:
        raise ValueError(message)


def fields(line):
    return dict(re.findall(r"(?:^|\s)(\w+)=(\S+)", line))


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def lines(path):
    with path.open(encoding="utf-8-sig", errors="replace") as f:
        yield from f


def stats(values):
    v = sorted(values)
    if not v:
        return None
    result = dict(n=len(v), min=v[0], mean=round(mean(v), 4), max=v[-1])
    for p in (50, 95, 99):
        result[f"p{p}"] = v[math.ceil(len(v)*p/100)-1]
    return result


def rate(ms):
    if len(ms) >= 2 and ms[-1] > ms[0]:
        return round((len(ms)-1)*1000/(ms[-1]-ms[0]), 6)


def stamp(t):
    return t.isoformat(timespec="milliseconds")


def clock_after(clock, previous):
    t = datetime.combine(previous.date(), time.fromisoformat(clock))
    if previous - t > timedelta(hours=12):
        t += timedelta(days=1)
    require(t >= previous, f"Local time went backwards at {clock}")
    return t


def read_events(source, origin, host=False):
    pattern = re.compile(r"^(\d\d:\d\d:\d\d\.\d{3}) \w+ (.+)" if host
                         else r"^\[(\d\d:\d\d:\d\d)\] (.+)")
    previous = origin if host else origin.replace(microsecond=0)
    rows = []
    for line in source:
        m = pattern.match(line)
        if m:
            previous = clock_after(m[1], previous)
            rows.append((previous, m[2].strip()))
    return rows


MAP = "[实时建图] "


def section(rows, task_id):
    def find(key):
        return [i for i, (_, s) in enumerate(rows) if s.startswith(MAP + key + "=")]
    start, done, end = find("start"), find("done"), find("checkEnd")
    require(len(start) == len(done) == 1 and len(end) <= 1, "Missing or ambiguous Unity session")
    a, b = start[0], (end or done)[0]
    require(a < done[0] <= b and fields(rows[done[0]][1]).get("id") == task_id,
            "Unity done.id or event order does not match the replay")
    # Ordinary Play can stay open for exploration after mapping completes.
    # The audit window ends at done unless an automatic checkEnd is present.
    return rows[a:b+1]


def session_window(log, task_id):
    m = re.fullmatch(r"(\d{8}-\d{6}-\d{3})-(\d+)\.log", log.name)
    require(m, "Expected a LiveSessions yyyyMMdd-HHmmss-fff-PID.log")
    origin = datetime.strptime(m[1], "%Y%m%d-%H%M%S-%f")
    rows = read_events(lines(log), origin)
    for _, s in rows:
        if s.startswith("日志 "):
            require(PureWindowsPath(s[2:].strip()).name == log.name, "Wrong log filename/PID")
    merged = section(rows, task_id)
    host = log.with_suffix(".host")
    events = merged
    if host.is_file():
        events = section(read_events(lines(host), origin, True), task_id)
        # PicoMonitor mirrors these lines, sometimes seconds after Unity wrote them.
        def core(seq):
            return [(t, s) for t, s in seq if s.startswith((MAP, "[选中]", "[选点]", "[主机渲染]", "[内存]"))]
        original, copy = core(events), core(merged)
        require(len(original) == len(copy) and all(s == text and t.replace(microsecond=0) <= received
                for (t, s), (received, text) in zip(original, copy)), "Sibling .host disagrees with .log")
    start, end = events[0][0], events[-1][0]
    if events is merged:  # Whole PC receipt seconds, including the final second.
        start = max(start, origin)
        end += timedelta(milliseconds=999)
    require(origin <= start < end and end-origin < timedelta(days=1), "Invalid Unity time window")
    counts = [int(x[1]) for t, s in rows if t >= merged[-1][0] and (x := re.search(r"^\[结束\].*本轮确认 (\d+) 次", s))]
    require(len(counts) <= 1, "Ambiguous confirmation total")
    checked = merged[-1][1].startswith(MAP + "checkEnd=")
    return events, merged, (start, end), int(m[2]), counts[0] if checked and counts else None


def driver_stats(source, pid, bounds):
    # One line per submit, regardless of eye count. Exclude 'streaming not started'.
    pattern = re.compile(r"^\[([0-9-]{10} \d\d:\d\d:\d\d\.\d{3})\] \[PSS\] "
                         r"\[(\w+)\] \[(\d+)\|\d+\].*?\bSubmitViewFrames: (.*)")
    times, other = [], 0
    for line in source:
        if "SubmitViewFrames:" not in line:
            continue
        m = pattern.match(line)
        if not m or int(m[3]) != pid:
            continue
        t = datetime.fromisoformat(m[1])
        if bounds[0] <= t <= bounds[1]:
            if m[2] == "info" and re.match(r"submit view frames\b", m[4]):
                times.append(t)
            else:
                other += 1
    ms = [round((t-times[0]).total_seconds()*1000) for t in times]
    gaps = [b-a for a, b in zip(ms, ms[1:])]
    require(all(g >= 0 for g in gaps), "Out-of-order driver timestamps")
    return dict(submits=len(times), other_submit_messages=other,
                first=stamp(times[0]) if times else None, last=stamp(times[-1]) if times else None,
                span_ms=ms[-1] if gaps else None, hz_including_stalls=rate(ms),
                interval_ms=stats(gaps), over_21ms=sum(g > 21 for g in gaps) if gaps else None,
                gaps_ge_100ms=[dict(start=stamp(times[i]), end=stamp(times[i+1]), ms=g)
                               for i, g in enumerate(gaps) if g >= 100] if gaps else None,
                precision="1 ms PC log timestamps. All adjacent submits, including stalls and ties. "
                          "Only first-to-last coverage is measured. No display acknowledgement.")


def replay_stats(stream, pairs, train, n, first, session):
    frames = stream["frames"]
    poses, maps, progress = [], [], []
    for line in train:
        if "vr_runs" in line:
            path = line.replace("\\", "/")
            require(f"vr_runs/{session}/" in path, "Trainer log belongs to another run")
        if line.startswith("LIVE_POSE "):
            poses.append(int(line.split()[1]))
        elif line.startswith("LIVE_MAP "):
            _, frame, count = line.split()
            maps.append((int(frame), int(count)))
        elif line.startswith("PROGRESS "):
            progress.append(fields(line))
    require(n > 0 and len(frames) == len(pairs) == n and
            all(stream[k] == n for k in ("sent", "captured", "step", "mapped")) and
            stream["partial_frames"] == 0 and stream.get("gaps") in (None, 0),
            "Incomplete input, counters or source gaps in stream.json/pairs.json")
    require(poses == list(range(1, n+1)), "Non-contiguous LIVE_POSE sequence")
    stages = ("read_ms", "queued_ms", "dequeued_ms", "tracked_ms")
    snapshots = []
    for i, (row, pair) in enumerate(zip(frames, pairs)):
        k = first+i
        require(row["frame"] == i+1 and pair == [f"frame{k:06d}.jpg", f"depth{k:06d}.png"]
                and row["source"] == pair[0], f"RGB-D sequence mismatch at frame {i+1}")
        ts = [row[key] for key in stages]
        require(all(math.isfinite(x) and x >= 0 for x in ts) and ts == sorted(ts) and
                (not i or all(row[key] >= frames[i-1][key] for key in stages)),
                f"Invalid replay timestamps at frame {i+1}")
        if "snapshot_ms" in row:
            v = row["snapshot_ms"]
            require(math.isfinite(v) and v >= ts[-1] and (not snapshots or v >= snapshots[-1]["snapshot_ms"]),
                    f"Invalid snapshot timestamp at frame {i+1}")
            snapshots.append(row)
    require(maps and maps[-1][0] == n and len(maps) == stream["updates"] and
            [f for f, _ in maps] == [r["frame"] for r in snapshots],
            "LIVE_MAP frames disagree with stream snapshots or final frame")
    def duration(key):
        return stats(round(r["snapshot_ms"]-r[key], 3) for r in snapshots)
    def samples(key):
        # NVML failure is logged as ULLONG_MAX.
        return stats(v for p in progress if key in p and 0 <= (v := int(p[key])) < 2**64-1)
    result = dict(mode=stream.get("mode"), continuous=True, source_first=first, source_last=first+n-1,
                  pairs=len(pairs), poses=len(poses), **{k: stream.get(k) for k in
                  ("captured", "sent", "step", "mapped", "gaps", "partial_frames",
                   "peak_queue", "capacity", "pressure_events", "pressure_ms")},
                  fps={key[:-3]: rate([r[key] for r in frames]) for key in stages},
                  snapshot_hz=rate([r["snapshot_ms"] for r in snapshots]),
                  tracked_to_snapshot_ms=duration("tracked_ms"), read_to_snapshot_ms=duration("read_ms"),
                  clock=stream.get("clock"))
    counts = dict(maps)
    require(all(counts.get(int(p["frame"])) == int(p["gs"]) for p in progress), "Invalid PROGRESS frame")
    gpu = dict(progress_gpu_MiB=samples("gpu_MB"), blocks_free=samples("blocks_free"),
               keyframes=samples("keyframes"), progress_samples=len(progress))
    return result, maps, gpu


def unity_stats(events, maps, confirmed):
    n = maps[-1][0]
    applied, points, decoded, skipped = {}, [], [], []
    done, check, last_draw, drawn = {}, {}, None, None
    previous = misses = clears = selected = 0
    for t, s in events:
        if s.startswith("[选中]"):
            m = re.fullmatch(r"\[选中\]\s+(\S+)\s+第 (\d+) 次\s+所属地图帧 (\d+)", s)
            require(m and int(m[2]) == len(points)+1 and int(m[3]) in applied,
                    f"Unverified point at {stamp(t)}")
            selected = int(m[3])
            points.append((m[1], selected))
        elif s.startswith("[选点]"):
            if "已清除" in s:
                clears += 1
                selected = 0
            else:
                misses += 1
        if not s.startswith(MAP):
            continue
        r = fields(s)
        require(int(r.get("total", n)) == n, "Wrong Unity frame total")
        if s.startswith(MAP+"apply="):
            frame, index = int(r["apply"]), int(r["updates"])
            require(int(r.get("selected", selected)) == selected, f"Selected point mismatch at apply={frame}")
            require(previous < index <= len(maps) and maps[index-1] == (frame, int(r["count"])),
                    f"Invalid or out-of-order apply={frame}, updates={index}")
            if index > previous+1:
                skipped.append(dict(first_update=previous+1, last_update=index-1,
                                    frames=[f for f, _ in maps[previous:index-1]], next_apply_at=stamp(t)))
            applied[frame] = t
            previous = index
            if "decodedMs" in r:
                decoded.append(float(r["decodedMs"]))
        if "drawn" in r:
            frame = int(r["drawn"])
            require(frame >= (drawn or 0) and (not frame or frame in applied), "Invalid drawn frame")
            drawn = frame
            if s.startswith(MAP + "drawn="):
                last_draw = dict(at=stamp(t), frame=drawn, visible=int(r["visible"]))
        if s.startswith(MAP+"done="):
            done = r
            require(int(r["done"]) == int(r["tracked"]) == n and int(r["produced"]) == len(maps)
                    and int(r["applied"]) == len(applied) and n in applied, "Unity done totals disagree")
        if s.startswith(MAP+"checkEnd="):
            check = r
            require(int(r["applied"]) == len(applied) and int(r["displayed"]) == n, "checkEnd disagrees")
    require(done and int(done["applied"]) == len(applied), "Missing done or apply after done")
    require(confirmed is None or confirmed == len(points), "Point total disagrees with [结束]")
    point_stats = dict(confirmed=len(points), by_source=dict(Counter(k for k, _ in points)),
                       map_frames=[f for _, f in points], skipped=misses, cleared=clears)
    modern = fields(events[0][1]).get("drawProof") == "postRender"
    return dict(produced=len(maps), applied=len(applied), skipped=len(maps)-len(applied),
                skipped_updates=skipped, first_apply=next(iter(applied)), last_apply=n,
                last_apply_at=stamp(applied[n]), decoded_ms=stats(decoded),
                last_draw_event=last_draw, final_draw_marker=drawn == n,
                final_draw_confirmed=(drawn == n and last_draw is not None and
                                      last_draw["frame"] == n and last_draw["visible"] > 0) if modern else None,
                check_end=check["checkEnd"] == "True" if check else None,
                check_displayed=int(check["displayed"]) if check else None,
                check_drawn=int(check["drawn"]) if check else None,
                headset_displayed_frame=None), point_stats


def pipeline_stats(events, job, maps, transport=None):
    """Reconcile the publication ordinal with the two bounded consumer stages."""
    data = [fields(s) for _, s in events if s.startswith(MAP)]
    modern = data[0].get("drawProof") == "postRender"
    records = [r for r in data if r.get("flow") == "complete"]
    result = dict(post_render_proof=modern, counts=None, transport=None, recovery=None)
    if not modern:
        return result
    require(len(records) == 1 and records[0]["id"] == job, "Missing or foreign flow metrics")
    row = records[0]
    keys = ("produced", "received", "decoded", "upstream", "overwritten", "superseded",
            "applied", "rendered", "undrawn", "cancelled", "failed", "bytes")
    c = {k: int(row[k]) for k in keys}
    applies = [r for r in data if "apply" in r]
    draws = [r for r in data if "renderMs" in r]
    visible = [int(r["drawn"]) for r in draws]
    versions = {int(r["apply"]) for r in applies}
    require(min(c.values()) >= 0 and not c["failed"] and not c["cancelled"]
            and len(maps) == c["produced"] == c["upstream"] + c["received"]
            and c["received"] == c["decoded"] == c["overwritten"] + c["superseded"] + c["applied"]
            and len(applies) == c["applied"] == c["rendered"] + c["undrawn"]
            and c["rendered"] == len(draws) and visible == sorted(set(visible))
            and visible and visible[-1] == maps[-1][0] and set(visible) <= versions
            and all(int(r["visible"]) > 0 and (data[0].get("pico") != "True" or r["stereo"] == "True")
                    for r in draws), "Inconsistent flow or no visible final post-render")
    result.update(counts=c, undrawn_frames=sorted(versions-set(visible)),
                  recovery=[dict(reason=r["recovery"], version=int(r["version"]), ms=float(r["recoveryMs"]))
                            for r in data if "recovery" in r],
                  update_gaps_ms=[float(r["gapMs"]) for r in data if "gapMs" in r],
                  applied_ms={k: stats(float(r[k]) for r in applies if float(r[k]) >= 0)
                              for k in ("ageMs", "receiveMs", "decodedMs", "queueMs", "uploadMs")},
                  drawn_ms={k: stats(float(r[k]) for r in draws) for k in ("renderMs", "readyToDrawMs")},
                  sampled_system_MiB={k: int(row[k]) for k in ("minCommitMiB", "minRamMiB", "peakCommitMiB", "peakRamMiB")})
    if transport is not None:
        tr = transport["summary"]
        packets = transport["packets"]
        require(transport["id"] == job and transport["state"] == "done" and
                transport["published"] == [f for f, _ in maps] and tr["finalWritten"] and
                tr["upstreamSkipped"] == c["upstream"] and tr["bytes"] == c["bytes"] and
                tr["uniquePackets"] == len(packets) == c["received"] and
                sum(p["bytes"] for p in packets) == c["bytes"] and
                all(a["mapped"] < b["mapped"] for a, b in zip(packets, packets[1:])) and
                not any(tr[k] for k in ("issues", "errors", "repeats", "incomplete", "unwrittenTail", "trimmedPackets"))
                and all(p["id"] == job and p["complete"] and 1 <= p["updates"] <= len(maps)
                        and maps[p["updates"]-1] == (p["mapped"], p["count"]) for p in packets)
                and versions <= {p["mapped"] for p in packets},
                "Transport and Unity receipts do not reconcile")
        result["transport"] = dict(confirmed=True, controls=tr["controls"],
                                   write_ms=stats(p["writeMs"] for p in packets))
    return result


def windows(events, merged):
    host, memory, video = [], [], []
    for t, s in events:
        if s.startswith("[主机渲染]"):
            m = re.fullmatch(r"\[主机渲染\] ([\d.]+) FPS\s+P95 ([\d.]+) ms\s+超过 21 ms (\d+)/(\d+)\s+目标 (\d+) Hz", s)
            require(m and int(m[3]) <= int(m[4]), f"Invalid host sample at {stamp(t)}")
            host.append((t, float(m[1]), float(m[2]), int(m[3]), int(m[4]), int(m[5])))
        if m := re.match(r"\[内存\] 剩余提交 (\d+) MiB\s+可用 RAM (\d+) MiB", s):
            memory.append((int(m[1]), int(m[2])))
    for t, s in merged:
        if s.startswith("[头显双路]"):
            m = re.fullmatch(r"\[头显双路\] (\d+) FPS \((\d+ x \d+)\)\s+/\s+(\d+) FPS \((\d+ x \d+)\)", s)
            require(m, f"Invalid video sample at {stamp(t)}")
            video.append((t, int(m[1]), m[2], int(m[3]), m[4]))
    render = headset = None
    if host:
        render = dict(windows=len(host), target_hz=sorted({h[5] for h in host}),
                      xr_window_fps=stats(h[1] for h in host), render_window_p95_ms=stats(h[2] for h in host),
                      render_intervals=sum(h[4] for h in host), render_over_21ms=sum(h[3] for h in host),
                      below_60_fps=[dict(at=stamp(t), fps=fps) for t, fps, *_ in host if fps < 60])
    if video:
        headset = dict(windows=len(video), stream1_fps=stats(v[1] for v in video),
                       stream2_fps=stats(v[3] for v in video), resolutions=sorted({s for v in video for s in v[2::2]}),
                       longest_sample_gap_s=max(((b[0]-a[0]).total_seconds() for a, b in zip(video, video[1:])), default=None),
                       note="Sparse paired video stats at PC receipt time, no per-frame or map ID evidence.")
    return render, headset, dict(commit_headroom_MiB=stats(m[0] for m in memory),
                                 available_RAM_MiB=stats(m[1] for m in memory))


def editor_stats(source, host_name, events, bounds):
    # Do not combine other Play sessions in the same Editor.log, even for the same PID.
    selected, found, block = False, 0, []
    for line in source:
        if line.startswith("LIVE_LOG "):
            selected = PureWindowsPath(line[9:].strip()).name == host_name
            found += selected
        elif selected and line.startswith(("LIVE_MAPVR ", "LIVE_XR ", "LIVE_TIMING ", "LIVE_RENDER ")):
            block.append(line.strip())
    require(found == 1, "Missing or ambiguous LIVE_LOG for the exact Unity session")
    end_line = "LIVE_MAPVR " + events[-1][1][len(MAP):]
    require(end_line in block, "Missing end event in Editor log")
    block = block[:block.index(end_line)+1]
    require([s[11:] for s in block if s.startswith("LIVE_MAPVR ")] ==
            [s[len(MAP):] for _, s in events if s.startswith(MAP)], "Editor LIVE_MAPVR session mismatch")
    xr, timing, render = [], [], []
    previous = bounds[0]
    active = False
    for s in block:
        if s.startswith("LIVE_MAPVR start="):
            active = True
        if s == "LIVE_MAPVR " + events[-1][1][len(MAP):]:
            break
        if not active:
            continue
        if s.startswith("LIVE_XR "):
            xr.append(fields(s))
        elif s.startswith("LIVE_TIMING "):
            previous = clock_after(s.split()[1], previous)
            require(previous <= bounds[1], "Editor timing outside session")
            timing.append((previous, float(fields(s)["max"])))
        elif s.startswith("LIVE_RENDER "):
            render.append(fields(s))
    def totals(rows):
        counts = [list(map(int, r["late"].split("/"))) for r in rows]
        if counts:
            return dict(windows=len(rows), over_21ms=sum(x for x, _ in counts), intervals=sum(y for _, y in counts))
    return dict(xr=totals(xr), render=totals(render),
                stereo_windows=sum(r.get("stereo")=="True" and r.get("twoEyeViews")=="True" for r in xr),
                timing_window_max_ms=stats(ms for _, ms in timing),
                large_window_maxima=[dict(at=stamp(t), ms=ms) for t, ms in timing if ms >= 100],
                render_window_p99_ms=stats(float(r["p99"]) for r in render))


def summarize(run, log, driver=None, editor=None):
    cfg, task = load(run/"session.json"), load(run/"cache/last-task.json")
    job, dataset = task["id"], cfg["set"]
    require(re.fullmatch(r"\d{8}_\d{6}_[0-9a-f]{12}", run.name) and
            re.fullmatch(r"\d{8}_\d{6}_[0-9a-f]{6}", job) and re.fullmatch(r"office0_\d+", dataset),
            "Expected an Office0 vr_runs session and task ID")
    out = run/"out"/f"{job}_{dataset}"
    meta = load(out/"run.json")
    rec = out/"record"
    events, merged, bounds, pid, confirmed = session_window(log, job)
    start, end = bounds
    launch = fields(events[0][1])
    done_at = next(t for t, s in events if s.startswith(MAP+"done="))
    created, started = [datetime.strptime(s[:15], "%Y%m%d_%H%M%S") for s in (run.name, job)]
    saved = datetime.fromisoformat(meta["date"])
    require(start.replace(microsecond=0) <= created <= started <= saved <= done_at <= end,
            "Run, task or save timestamp outside Unity session")
    require(task["state"] == meta["state"] == "done" and
            dataset == task["name"] == meta["name"] == launch["start"] and
            task["source_id"] == meta["source_id"] and task["params"] == meta["params"],
            "Incomplete session, dataset or parameter mismatch")
    params, n = meta["params"], meta["frames"]
    require(n == task["frames"] == int(dataset.split("_")[1]) == params["end"]-params["start"]+1,
            "Inconsistent frame totals")
    for key, label in (("fps", "target"), ("preset", "preset"), ("voxel_blocks", "voxelBlocks"),
                       ("keyframe_rgb", "keyframeRgb")):
        require(cfg.get(key) == params.get(key) and str(cfg.get(key)) == str(launch.get(label)),
                f"Replay/Unity setting mismatch for {key}")
    stream = load(rec/"stream.json")
    require(all(stream[k] == task[k] for k in ("captured", "step", "mapped", "updates")),
            "Task and stream counters disagree")
    replay, maps, memory = replay_stats(stream, load(rec/"pairs.json"), lines(rec/"train.log"),
                                       n, params["start"], f"{run.name}/staging/{job}")
    require(maps[-1][1] == task["count"] == meta["count"], "Final model count mismatch")
    replay.update(run_seconds=meta.get("seconds"), pipeline_fps=None)
    memory.update(final_gpu_MiB=None, note="Sampled device-wide GPU usage, not a process peak. "
                  "Trainer gpu_MB and time_log MB are in 1024^2 bytes.")
    if (rec/"time_log.txt").is_file():
        for line in lines(rec/"time_log.txt"):
            if m := re.search(r"\bFPS: ([\d.]+)", line):
                replay["pipeline_fps"] = float(m[1])
            if m := re.match(r"GPU memory usage: (\d+) MB", line):
                memory["final_gpu_MiB"] = int(m[1])
    unity, points = unity_stats(events, maps, confirmed)
    transport = run/"transport.json"
    unity["flow"] = pipeline_stats(events, job, maps, load(transport) if transport.is_file() else None)
    if unity["flow"]["post_render_proof"]:
        require(unity["final_draw_confirmed"] and (launch.get("check") != "True" or unity["check_end"]),
                "Missing final camera evidence or failed timed validation")
    host, video, ram = windows(events, merged)
    memory.update(ram)
    sidecar = log.with_suffix(".host")
    session = dict(run=str(run), job=job, log=str(log), pid=pid, config=cfg,
                   host_log=str(sidecar) if events is not merged else None,
                   start=stamp(start), done=stamp(done_at), end=stamp(end),
                   window="Unity start through checkEnd (or done), inclusive, PC local time",
                   time_source="sibling .host, 1 ms" if events is not merged else
                   ".log receipt, whole seconds, may lag Unity",
                   driver=str(driver) if driver else None, editor=str(editor) if editor else None)
    return dict(session=session, replay=replay, unity=unity, points=points, host=host, headset=video,
                memory=memory, driver=driver_stats(lines(driver), pid, bounds) if driver else None,
                editor=editor_stats(lines(editor), sidecar.name, events, bounds) if editor else None,
                method="null = unknown. Calculated rates use (n-1)/(last-first) in seconds. "
                       "pipeline_fps is from time_log.txt. Nearest-rank percentiles. "
                       "Window stats weight each sample equally. No pooled frame percentiles.")


def self_test():
    def reject(fn, *args):
        try:
            fn(*args)
        except ValueError:
            return
        raise AssertionError(f"{fn.__name__} accepted invalid data")

    start = datetime(2026, 12, 28, 23, 59, 59)
    rows = read_events([
        "[23:59:59] [实时建图] start=office0_3",
        "[23:59:59] [实时建图] apply=1 updates=1 count=2",
        "[23:59:59] [选中] Eyes   第 1 次   所属地图帧 1",
        "[00:00:00] [实时建图] apply=3 updates=3 count=4 selected=1",
        "[00:00:00] [实时建图] drawn=3 visible=2",
        "[00:00:01] [实时建图] done=3 tracked=3 produced=3 applied=2 id=test",
    ], start)
    section(rows, "test")
    reject(section, rows, "other")
    reject(section, rows+rows, "test")
    pairs = [[f"frame{i:06d}.jpg", f"depth{i:06d}.png"] for i in range(3)]
    frames = [dict(frame=i+1, source=p[0], read_ms=i*100, queued_ms=i*100+1, dequeued_ms=i*100+2,
                   tracked_ms=i*100+3, snapshot_ms=i*100+8) for i, p in enumerate(pairs)]
    stream = dict(captured=3, sent=3, step=3, mapped=3, updates=3, partial_frames=0, frames=frames)
    train = [s for i in range(1, 4) for s in (f"LIVE_POSE {i} ...", f"LIVE_MAP {i} {i+1}")]
    replay, maps, _ = replay_stats(stream, pairs, train, 3, 0, "test")
    require(replay["fps"]["tracked"] == 10 and replay["tracked_to_snapshot_ms"]["max"] == 5, "Replay timing")
    reject(replay_stats, stream, pairs, train[1:], 3, 0, "test")
    reject(replay_stats, stream, pairs[:1]+pairs[2:], train, 3, 0, "test")
    pairs[1][1] = pairs[0][1]
    reject(replay_stats, stream, pairs, train, 3, 0, "test")
    unity, points = unity_stats(rows, maps, 1)
    require(unity["skipped_updates"][0]["frames"] == [2] and points["map_frames"] == [1] and unity["final_draw_marker"]
            and unity["final_draw_confirmed"] is None
            and unity["headset_displayed_frame"] is None, "Map or point attribution")
    reject(unity_stats, rows, maps[::-1], 1)
    reject(unity_stats, rows[:2]+rows[3:], maps, 0)
    require(not pipeline_stats(rows, "test", maps)["post_render_proof"], "Invented legacy render proof")
    flow = [MAP + "start=office0_3 drawProof=postRender pico=True",
            MAP + "apply=1 ageMs=1 receiveMs=2 decodedMs=3 queueMs=4 uploadMs=5",
            MAP + "apply=3 ageMs=2 receiveMs=3 decodedMs=4 queueMs=5 uploadMs=6",
            MAP + "drawn=3 visible=4 stereo=True renderMs=7 readyToDrawMs=18",
            MAP + "recovery=focus recoveryMs=27 version=3",
            MAP + "flow=complete id=test produced=3 received=2 decoded=2 upstream=1 overwritten=0 "
                  "superseded=0 applied=2 rendered=1 undrawn=1 failed=0 cancelled=0 bytes=128 "
                  "minCommitMiB=10000 minRamMiB=8000 peakCommitMiB=20000 peakRamMiB=16000"]
    flow = [(start, s) for s in flow]
    tx = dict(id="test", state="done", published=[1, 2, 3],
              summary=dict(finalWritten=True, upstreamSkipped=1, uniquePackets=2, bytes=128,
                           controls=0, issues=0, errors=0, repeats=0, incomplete=0, unwrittenTail=0, trimmedPackets=0),
              packets=[dict(id="test", complete=True, updates=i, mapped=i, count=i+1, bytes=64, writeMs=2) for i in (1, 3)])
    proof = pipeline_stats(flow, "test", maps, tx)
    require(proof["undrawn_frames"] == [1] and proof["recovery"][0]["ms"] == 27 and
            proof["transport"]["confirmed"], "Wrong packet, render or recovery metrics")
    reject(pipeline_stats, flow, "test", maps, dict(tx, id="other"))
    reject(pipeline_stats, flow[:3]+flow[4:], "test", maps)
    reject(pipeline_stats, [(t,s.replace("stereo=True","stereo=False")) for t,s in flow], "test", maps)
    end = rows[-1][0]
    def submit(ms, pid=7, body="submit view frames {}"):
        t = stamp(start+timedelta(milliseconds=ms)).replace("T", " ")
        return f"[{t}] [PSS] [info] [{pid}|123]test:1 SubmitViewFrames: {body}"
    data = [submit(-1), submit(0), submit(10), submit(11, 77), submit(12, body="streaming not started"),
            submit(20), submit(2000), submit(2001)]
    d = driver_stats(data, 7, (start, end))
    require(d["submits"] == 4 and d["hz_including_stalls"] == 1.5 and d["interval_ms"]["p50"] == 10
            and d["gaps_ge_100ms"][0]["ms"] == 1980 and d["other_submit_messages"] == 1, "Driver filtering")
    require(driver_stats(data, 9, (start, end))["interval_ms"] is None, "Unknown driver data")
    reject(editor_stats, ["LIVE_LOG other.host"], "test.host", rows, (start, end))
    host, video, _ = windows([(start, "[主机渲染] 87.6 FPS   P95 12.03 ms   超过 21 ms 2/263   目标 90 Hz")],
                             [(end, "[头显双路] 83 FPS (1920 x 1920)  /  84 FPS (1920 x 1920)")])
    require(host["render_intervals"] == 263 and video["stream2_fps"]["min"] == 84, "Window separation")
    return {"self_test": "passed"}


class Parser(argparse.ArgumentParser):
    def error(self, message):
        raise ValueError(message)


def main():
    parser = Parser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter, allow_abbrev=False)
    parser.add_argument("--self-test", action="store_true")
    for arg in ("run", "log", "driver", "editor"):
        parser.add_argument("--"+arg, type=Path)
    try:
        args = parser.parse_args()
        if args.self_test:
            result = self_test()
        else:
            require(args.run and args.log, "Both --run and --log are required")
            result = summarize(args.run, args.log, args.driver, args.editor)
        print(json.dumps(result, indent=2, allow_nan=False))
        return 0
    except (OSError, ValueError, KeyError, TypeError, IndexError, AttributeError, AssertionError, OverflowError) as e:
        print(json.dumps({"error": str(e)}))
        return 1


if __name__ == "__main__":
    sys.exit(main())
