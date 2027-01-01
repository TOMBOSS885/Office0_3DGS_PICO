using System.IO;
using RoomXR;
using UnityEditor;
using UnityEngine;

#if UNITY_EDITOR_WIN
[CustomEditor(typeof(LiveGaussianSource))]
internal sealed class LiveSourceInspector : Editor
{
    public override bool RequiresConstantRepaint() => Application.isPlaying;
    public override void OnInspectorGUI()
    {
        var input = (LiveGaussianSource)target;
        EditorGUILayout.LabelField("实时高斯地图", EditorStyles.boldLabel);
        if (input.enabled) DrawSource(input);
    }

    static readonly string[] Modes = { "本机建图 · Office0 RGB-D", "连接发送端 · TCP", "本机建图 · RealSense USB" };
    static readonly string[] Presets = { "快速 · 14 次迭代", "均衡 · 36 次迭代", "精细 · 50 次迭代" };
    static readonly string[] Keyframes = { "RGB8 · 节省内存", "Float32" };
    static double nextMemoryRead;
    static string memoryNote;
    static MessageType memoryLevel;

    static void DrawMemory()
    {
        double now = EditorApplication.timeSinceStartup;
        if (memoryNote == null || now >= nextMemoryRead)
        {
            nextMemoryRead = now + 1;
            memoryLevel = MessageType.Warning;
            if (!PreviewMemory.Read(out var commit, out var ram))
                memoryNote = "无法读取 Windows 内存状态。仍可启动，建议手动确认余量。";
            else
            {
                const double GiB = 1L << 30;
                memoryNote = $"可用提交 {commit/GiB:F1} GiB　可用 RAM {ram/GiB:F1} GiB";
                if (PreviewMemory.MappingRecommended(commit,ram)) memoryLevel = MessageType.None;
                else memoryNote += "\n低于建议的 10 / 6 GiB。仍可启动，实际分配失败会中断任务。";
            }
        }
        EditorGUILayout.HelpBox(memoryNote, memoryLevel);
    }

    static void DrawGps(SerializedObject settings)
    {
        var preset = settings.FindProperty("gpsPreset");
        preset.enumValueIndex = EditorGUILayout.Popup("优化预设", preset.enumValueIndex, Presets);
        string root = LiveGaussianSource.GpsRoot;
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUILayout.SelectableLabel(root, EditorStyles.textField, GUILayout.Height(19));
            if (GUILayout.Button("选择 GPS-SLAM", GUILayout.Width(124)))
            {
                string path = EditorUtility.OpenFolderPanel("选择 GPS-SLAM 仓库根目录", root, "");
                if (!string.IsNullOrEmpty(path)) LiveGaussianSource.GpsRoot = path;
            }
        }
        string exe = System.Environment.GetEnvironmentVariable("GPS_SLAM_TRAINER") ??
                     Path.Combine(root, "build", "windows", "slam_trainer.exe");
        if (string.IsNullOrEmpty(root) || !File.Exists(exe) ||
            !File.Exists(Path.Combine(root, "configs", "release", "replica", "office0.yaml")))
            EditorGUILayout.HelpBox("请选择包含统一版 slam_trainer.exe 和配置模板的 GPS-SLAM 仓库。不会切换到轻量算法。", MessageType.Warning);

        var blocks = settings.FindProperty("gpsBlocks");
        blocks.isExpanded = EditorGUILayout.Foldout(blocks.isExpanded,
            $"GPU 与内存 · {blocks.intValue:N0} 个 TSDF 块", true);
        if (blocks.isExpanded)
        {
            EditorGUILayout.PropertyField(settings.FindProperty("gpsDevice"), new GUIContent("NVIDIA GPU 编号"));
            int n = EditorGUILayout.DelayedIntField("TSDF 块数", blocks.intValue);
            blocks.intValue = Mathf.Clamp(n, 16384, 262144) / 16 * 16;
            var rgb = settings.FindProperty("gpsFloatRgb");
            rgb.boolValue = EditorGUILayout.Popup("关键帧颜色", rgb.boolValue ? 1 : 0, Keyframes) == 1;
            EditorGUILayout.LabelField($"仅体素池约 {blocks.intValue/256f:N1} MiB，关键帧存入内存。块数过小会限制扩图。", EditorStyles.wordWrappedMiniLabel);
        }
        int interval = settings.FindProperty("publishEvery").intValue;
        EditorGUILayout.HelpBox($"由 GPS-SLAM 估计位姿，首轮优化在第 {interval+1} 帧，有限序列末帧也会优化。失跟时保留上次有效地图。", MessageType.Info);
        if (settings.FindProperty("frameLimit").intValue == 1)
            EditorGUILayout.HelpBox("GPS-SLAM 至少需要两帧。建议先用 48 帧短测。", MessageType.Warning);
        if (settings.FindProperty("maxPoints").intValue > 3000000)
            EditorGUILayout.HelpBox("当前 GPS-SLAM 训练器最多导出 300 万个高斯。", MessageType.Warning);
        DrawMemory();
    }

    static void DrawSource(LiveGaussianSource input)
    {
        if (Application.isPlaying)
        {
            EditorGUILayout.LabelField(input.ModeName, EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(input.Status, input.Partial || input.Failed ? MessageType.Warning : MessageType.Info);
            if (!string.IsNullOrEmpty(input.InputProgress))
                EditorGUILayout.LabelField(input.InputProgress, EditorStyles.boldLabel);
            var viewer = input.GetComponent<GaussianViewer>();
            int points = viewer.IsLive && viewer.cloud ? viewer.cloud.Count : 0;
            EditorGUI.ProgressBar(EditorGUILayout.GetControlRect(false, 20),
                Mathf.Clamp01(points / (float)Mathf.Max(1, input.maxPoints)),
                $"地图  {points:N0} / {input.maxPoints:N0}     可见  {viewer.VisibleCount:N0}");
            EditorGUILayout.LabelField(input.StreamSummary, EditorStyles.wordWrappedMiniLabel);
            if (input.showRgbd)
                EditorGUILayout.LabelField("RGB-D", input.CameraStatus, EditorStyles.wordWrappedLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!input.CanPause))
                    if (GUILayout.Button(input.Paused ? "恢复显示  P" : "暂停显示  P")) input.TogglePause();
                if (GUILayout.Button("收发日志") && Directory.Exists(input.Folder))
                    EditorUtility.RevealInFinder(input.Folder);
                if (input.showRgbd && input.CanReopenPreview && GUILayout.Button("重开原始画面"))
                    input.ReopenPreview();
            }
            return;
        }
        using var settings = new SerializedObject(input);
        var mode = settings.FindProperty("source");
        mode.enumValueIndex = EditorGUILayout.Popup("数据源", mode.enumValueIndex, Modes);
        bool local = mode.enumValueIndex != (int)LiveGaussianSource.Source.TcpServer;
        var algorithm = settings.FindProperty("mapper");
        if (local)
            EditorGUILayout.PropertyField(algorithm, new GUIContent("建图算法"));
        var selected = (LiveGaussianSource.Mapper)algorithm.intValue;
        bool gps = selected == LiveGaussianSource.Mapper.GpsSlam;
        void Field(string name, string label) =>
            EditorGUILayout.PropertyField(settings.FindProperty(name), new GUIContent(label));
        var maxPoints = settings.FindProperty("maxPoints");
        maxPoints.intValue = Mathf.Clamp(EditorGUILayout.DelayedIntField("接收高斯上限", maxPoints.intValue), 1, 4000000);
        EditorGUILayout.LabelField($"整图最多 {maxPoints.intValue:N0} 个高斯。超限保留上个有效版本。", EditorStyles.wordWrappedMiniLabel);

        if (mode.enumValueIndex == (int)LiveGaussianSource.Source.Office0)
        {
            string dir = LiveGaussianSource.RgbdDirectory;
            EditorGUILayout.LabelField("RGB-D 输入目录", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.SelectableLabel(dir, EditorStyles.textField, GUILayout.Height(19));
                if (GUILayout.Button("选择目录", GUILayout.Width(78)))
                {
                    string path = EditorUtility.OpenFolderPanel("选择包含 camera 和 depth 的目录", dir, "");
                    if (!string.IsNullOrEmpty(path)) LiveGaussianSource.RgbdDirectory = path;
                }
            }
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(Path.Combine(dir,"camera")) ||
                !Directory.Exists(Path.Combine(dir,"depth")))
                EditorGUILayout.HelpBox("缺少 RGB-D 输入目录，无法建图。", MessageType.Warning);
            if (selected == LiveGaussianSource.Mapper.Fusion) Field("estimatePose", "用 RGB-D 估计位姿");
        }
        if (local)
        {
            bool usb = mode.enumValueIndex == (int)LiveGaussianSource.Source.RealSense;
            if (usb) Field("cameraSerial", "设备序列号（可选）");
            Field("captureFps", "输入帧率上限");
            Field("publishEvery", gps ? "优化间隔（帧）" : "每隔多少帧发布");
            Field("frameLimit", usb ? "输入帧数（0 为连续）" : "输入帧数（0 为全部）");
            switch (selected)
            {
                case LiveGaussianSource.Mapper.Fusion: DrawFusion(usb); break;
                case LiveGaussianSource.Mapper.GpsSlam: DrawGps(settings); break;
                case LiveGaussianSource.Mapper.Registered:
                    var key = settings.FindProperty("registeredMapper");
                    key.stringValue = EditorGUILayout.DelayedTextField("算法注册名", key.stringValue).Trim();
                    bool valid = LocalMapper.ValidName(key.stringValue);
                    EditorGUILayout.HelpBox(valid
                        ? "本机服务按 MAPPERS 注册名加载，使用算法自己的默认参数。外部服务器请选择 TCP 数据源。"
                        : "内置算法请直接在下拉框选择。其他注册名用英文字母开头，可含数字、下划线和短横线。",
                        valid ? MessageType.Info : MessageType.Warning);
                    break;
            }
        }
        void DrawFusion(bool usb)
        {
            var stride = settings.FindProperty("sampleStride");
            var voxel = settings.FindProperty("voxelMm");
            stride.isExpanded = EditorGUILayout.Foldout(stride.isExpanded,
                $"在线表面融合 · 间距 {stride.intValue} px / 体素 {voxel.intValue} mm", true);
            if (stride.isExpanded)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("轻量")) { stride.intValue = 9; voxel.intValue = 20; }
                    if (GUILayout.Button("均衡")) { stride.intValue = 7; voxel.intValue = 16; }
                    if (GUILayout.Button("精细")) { stride.intValue = 6; voxel.intValue = 12; }
                }
                Field("sampleStride", "像素采样间距");
                Field("voxelMm", "体素边长 (mm)");
                EditorGUILayout.LabelField("融合颜色、位置和表面方向，不做迭代训练。体素越小，细节、内存和带宽需求越高。", EditorStyles.wordWrappedMiniLabel);
            }
            EditorGUILayout.HelpBox(usb || settings.FindProperty("estimatePose").boolValue ?
                "相机运动由 RGB-D 里程计估计。跟踪失败时跳过融合，预览仍继续。无全局回环校正。" :
                "从空地图开始，逐帧融合 RGB、深度和数据集位姿。勾选上方估计位姿可改用相机里程计。",MessageType.Info);
        }
        if (!local)
        {
            EditorGUILayout.HelpBox("建图算法由发送端选择。这里接收高斯地图与 RGB-D，不启动本机建图。", MessageType.Info);
            Field("host", "发送端主机");
            var port = settings.FindProperty("port");
            port.intValue = Mathf.Clamp(EditorGUILayout.DelayedIntField("TCP 端口", port.intValue), 1, 65535);
            EditorGUILayout.LabelField("自动识别 GSP2 / GSP1。仅使用可信内网或 VPN。", EditorStyles.wordWrappedMiniLabel);
        }
        EditorGUILayout.Space(4);
        Field("showRgbd", "电脑显示原始 RGB-D");
        if (settings.FindProperty("showRgbd").boolValue)
        {
            Field("previewFps", "预览帧率上限");
            if (mode.enumValueIndex == (int)LiveGaussianSource.Source.TcpServer)
            {
                Field("previewHost", "视频主机（默认同上）");
                var port = settings.FindProperty("previewPort");
                port.intValue = Mathf.Clamp(EditorGUILayout.DelayedIntField("视频 TCP 端口", port.intValue),1,65535);
                EditorGUILayout.LabelField("设备需另发 GSV1 图像对。视频断开不影响地图。", EditorStyles.wordWrappedMiniLabel);
            }
        }
        if (local || settings.FindProperty("showRgbd").boolValue)
        {
            string current = LiveGaussianSource.Python;
            string python = EditorGUILayout.DelayedTextField("Python 路径（可选）", current);
            if (current != python) LiveGaussianSource.Python = python;
            EditorGUILayout.LabelField("默认 py.exe -3.12。图像窗口使用 NumPy、Pillow 和 Tk。", EditorStyles.wordWrappedMiniLabel);
        }
        settings.ApplyModifiedProperties();
        using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
        {
            if (GUILayout.Button("电脑演示 · 不启动头显", GUILayout.Height(26)))
                DesktopStreamPreview.StartPreview();
        }
    }
}
#endif
