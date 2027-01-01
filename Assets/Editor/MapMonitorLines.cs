#if UNITY_EDITOR_WIN
using System;

// The detailed per-packet records stay in sender.log / receiver.log / video.log.
// Translate selected records to short human-readable dashboard updates.
internal static class MapMonitorLines
{
    internal static string Value(string line, string key)
    {
        int start = line.IndexOf(" " + key + "=", StringComparison.Ordinal);
        if (start < 0) return "-";
        start += key.Length + 2;
        int end = line.IndexOf(' ', start);
        return end < 0 ? line.Substring(start) : line.Substring(start, end - start);
    }

    static string Size(string line) =>
        long.TryParse(Value(line,"bytes"), out long n) ? $"{n/1048576d:N2} MiB" : "—";

    static string Count(string line, string key) =>
        int.TryParse(Value(line,key), out int n) ? n.ToString("N0") : "—";

    static string ActionName(string tag) => tag switch
    {
        "1" or "EXTEND" => "扩图",
        "2" or "RESCAN" => "补扫",
        "3" or "CORRECT" => "修正",
        _ => "更新"
    };

    internal static (string level, string text) Format(string line)
    {
        string V(string key) => Value(line, key);
        if (line.StartsWith("LIVE_VIDEO "))
        {
            string body = line.Substring(11);
            if (body.StartsWith("FRAME "))
                return ("OK", $"[原始画面] 帧 {Count(line,"id")}   {V("size")}   {V("fps")} FPS   已收 {Size(line)}");
            if (body.StartsWith("STATE ")) return (body.Contains("连接") || body.Contains("断开") || body.Contains("失败") ||
                body.Contains("无效") || body.Contains("不匹配") || body.Contains("未发现") || body.Contains("停更") ? "WAIT" : "INFO",
                "[原始画面] " + body.Substring(6));
            if (body.StartsWith("WAIT ")) return ("WAIT", "[原始画面] " + body.Substring(5));
            if (body.StartsWith("CLOSED "))
            {
                bool timedOut = V("result") == "timeout";
                string last = V("last") == "-1" ? "无" : V("last");
                return (timedOut ? "WAIT" : "INFO",
                    $"[原始画面] {(timedOut ? "等待超时" : "已关闭")}   收到 {Count(line,"received")}   显示 {Count(line,"shown")}   末帧 {last}");
            }
            return default;
        }
        if (line.StartsWith("LIVE_TX "))
        {
            if (line.Contains(" INFO listen ")) return ("OK", $"[地图发送] 监听 {V("bind")}:{V("port")}");
            if (line.Contains(" INFO gps_start ")) return ("INFO", $"[地图] GPS-SLAM   GPU {V("gpu")}   {V("preset")}   每 {V("interval")} 帧优化 {V("iters")} 次");
            if (line.Contains(" INFO gps_progress ")) return ("OK", $"[地图] GPS-SLAM   输入 {V("done")}/{V("total")}   已优化至 {V("mapped")}   跳号 {V("inputGaps")}   {V("fps")} FPS");
            if (line.Contains(" INFO gps_finished status=partial")) return ("WAIT", $"[地图] 跟踪中断，保留至第 {V("mapped")} 帧的有效地图");
            if (line.Contains(" INFO fusion ")) return (V("tracking")=="lost"?"WAIT":"OK", $"[地图] 输入 {V("done")}/{V("total")}   融合 {V("integrated")}   跳号 {V("inputGaps")}   未跟踪 {V("lost")}   无深度 {V("noDepth")}   {V("fps")} FPS");
            if (line.Contains(" INFO send peer="))
            {
                if (V("kind") == "HEARTBEAT") return default;
                if (V("kind") == "COMPLETE" && V("tag") == "PARTIAL") return ("WAIT", $"[地图发送] 建图中断，保留 v{V("rev")}");
                if (V("kind") == "COMPLETE") return ("OK", $"[地图发送] 发送完成   v{V("rev")}");
                string update = V("kind") == "SNAPSHOT" ? "全图" : ActionName(V("tag"));
                return ("OK", $"[地图发送] {update} v{V("rev")}   {V("blocks")} 块   {Size(line)}   {V("ms")} ms");
            }
            if (line.Contains(" ERROR ") || line.Contains(" WARNING ") || line.Contains("ValueError:"))
                return ("WAIT", "[地图发送] " + line.Substring(8));
            return default;
        }
        if (!line.StartsWith("LIVE_RX ")) return default;
        string rx = line.Substring(8);
        if (rx.StartsWith("连接 ")) return ("INFO", $"[地图接收] {rx.Split(' ')[1]}   上限 {Count(line,"limit")}");
        if (rx.StartsWith("GSP connected ")) return ("OK", "[地图接收] 已连接，等待初始地图");
        if (rx.StartsWith("GSP receive "))
            return ("OK", $"[地图接收] v{V("revision")}   {Size(line)}   读 {V("payloadReadMs")} ms   解码 {V("decodeMs")} ms");
        if (rx.StartsWith("GSP retry=")) return ("WAIT", $"[地图接收] 连接中断   第 {V("retry")} 次重连");
        if (rx.StartsWith("drawn="))
            return ("OK", $"[绘制] v{V("drawn")}   纳入至帧 {V("input")}   就绪至绘制 {V("readyToDrawMs")} ms");
        if (rx.StartsWith("end="))
            return (V("end") is "error" or "partial" ? "WAIT" : "INFO",
                $"[汇总] {(V("end") == "partial" ? "提前中断   " : "")}接收 {V("received")}   应用 {V("applied")}   绘制 {V("rendered")}   合并 {V("merged")}   替换 {V("superseded")}   {Size(line)}");
        if (rx.StartsWith("error=") || rx.StartsWith("safety=")) return ("WAIT", "[异常] " + rx.Substring(rx.IndexOf('=')+1));
        if (rx.StartsWith("waitingForDraw=")) return ("WAIT", "[绘制] 等待视野内出现地图，可按 A 或 R 复位");
        if (rx.StartsWith("resumeMs=")) return ("EVENT", $"[恢复] 重新绘制耗时 {V("resumeMs")} ms");
        if (rx.StartsWith("暂停") || rx.StartsWith("恢复")) return ("EVENT", "[地图] " + rx);
        return default;
    }
}
#endif
