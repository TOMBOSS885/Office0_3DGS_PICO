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
    static void DrawSource(LiveGaussianSource input)
    {
        if (Application.isPlaying)
        {
            EditorGUILayout.HelpBox(input.Status, MessageType.Info);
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
                if (input.showRgbd && input.CanPause && GUILayout.Button("重开原始画面"))
                    input.ReopenPreview();
            }
            return;
        }
        using var settings = new SerializedObject(input);
        var mode = settings.FindProperty("source");
        mode.enumValueIndex = EditorGUILayout.Popup("数据源", mode.enumValueIndex, Modes);
        void Field(string name, string label) =>
            EditorGUILayout.PropertyField(settings.FindProperty(name), new GUIContent(label));
        var maxPoints = settings.FindProperty("maxPoints");
        maxPoints.intValue = Mathf.Clamp(EditorGUILayout.DelayedIntField("接收高斯上限", maxPoints.intValue), 1, 4000000);
        EditorGUILayout.LabelField($"整图最多 {maxPoints.intValue:N0} 个高斯。超限保留上个有效版本。", EditorStyles.wordWrappedMiniLabel);

        if (mode.enumValueIndex == 0)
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
            Field("estimatePose", "用 RGB-D 估计位姿");
        }
        if (mode.enumValueIndex != (int)LiveGaussianSource.Source.TcpServer)
        {
            bool usb = mode.enumValueIndex == (int)LiveGaussianSource.Source.RealSense;
            if (usb) Field("cameraSerial", "设备序列号（可选）");
            Field("captureFps", "输入帧率上限");
            Field("publishEvery", "每隔多少帧发布");
            Field("frameLimit", "输入帧数（0 为全部）");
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
        else
        {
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
        if (mode.enumValueIndex != (int)LiveGaussianSource.Source.TcpServer || settings.FindProperty("showRgbd").boolValue)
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
