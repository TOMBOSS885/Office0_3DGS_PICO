#if UNITY_EDITOR_WIN
using System;

namespace RoomXR
{
    // One interpretation of sender progress for the Inspector and the console.
    // These optional diagnostics do not control GSP completion or map versions.
    public readonly struct MapperProgress
    {
        public readonly string Text, Level;
        public readonly bool Partial;

        MapperProgress(string text, string level = "OK", bool partial = false)
        {
            Text = text;
            Level = level;
            Partial = partial;
        }

        public static string Field(string line, string key)
        {
            int start = line.IndexOf(" " + key + "=", StringComparison.Ordinal);
            if (start < 0) return "-";
            start += key.Length + 2;
            int end = line.IndexOf(' ', start);
            return end < 0 ? line.Substring(start) : line.Substring(start, end - start);
        }

        public static MapperProgress Parse(string line)
        {
            string V(string key) => Field(line, key);
            if (line.Contains(" INFO gps_start "))
                return new MapperProgress($"GPS-SLAM 初始化   GPU {V("gpu")}   {V("preset")}   每 {V("interval")} 帧优化 {V("iters")} 次", "INFO");
            if (line.Contains(" WARNING GPS-SLAM ") && V("partial") != "-" && V("failed") != "-")
                return new MapperProgress($"第 {V("failed")} 帧跟踪中断，保留前 {V("partial")} 帧的地图。请保持视野重叠后重新开始。", "WAIT", true);
            if (line.Contains(" INFO gps_finished status=partial"))
                return new MapperProgress($"跟踪中断，保留至第 {V("mapped")} 帧的有效地图", "WAIT", true);

            bool fusion = line.Contains(" INFO fusion ");
            bool gps = line.Contains(" INFO gps_progress ");
            if (!fusion && !gps && !line.Contains(" INFO mapper_progress ")) return default;
            string input = $"输入 {V("done")}/{V("total")}";
            string gaps = $"跳号 {V("inputGaps")}";
            string rate = $"{V("fps")} FPS";
            string level = V("tracking") == "lost" ? "WAIT" : "OK";
            if (fusion)
                return new MapperProgress($"{input}   融合 {V("integrated")}   {gaps}   未跟踪 {V("lost")}   无深度 {V("noDepth")}   {rate}", level);
            if (gps)
                return new MapperProgress($"GPS-SLAM   {input}   已优化至 {V("mapped")}   {gaps}   {rate}", level);
            return new MapperProgress($"{input}   地图 v{V("rev")}   {gaps}   {rate}", level);
        }
    }
}
#endif
