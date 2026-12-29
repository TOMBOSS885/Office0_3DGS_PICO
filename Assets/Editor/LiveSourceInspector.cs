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

    static readonly string[] Modes = { "本机模拟 · Office0", "连接发送端 · TCP" };
    static void DrawSource(LiveGaussianSource input)
    {
        if (Application.isPlaying)
        {
            EditorGUILayout.HelpBox(input.Status, MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!input.CanPause))
                    if (GUILayout.Button(input.Paused ? "恢复显示  P" : "暂停显示  P")) input.TogglePause();
                if (GUILayout.Button("收发日志") && Directory.Exists(input.Folder))
                    EditorUtility.RevealInFinder(input.Folder);
            }
            return;
        }
        using var settings = new SerializedObject(input);
        var mode = settings.FindProperty("source");
        mode.enumValueIndex = EditorGUILayout.Popup("数据源", mode.enumValueIndex, Modes);
        void Field(string name, string label) =>
            EditorGUILayout.PropertyField(settings.FindProperty(name), new GUIContent(label));

        if (mode.enumValueIndex == 0)
        {
            Field("intervalMs", "更新间隔 (ms)");
            EditorGUILayout.LabelField("按 ▶ 自动启动发送和接收，模拟扩图、补扫和修正。", EditorStyles.wordWrappedMiniLabel);
            var file = settings.FindProperty("simulationPly");
            file.isExpanded = EditorGUILayout.Foldout(file.isExpanded, "模拟文件与 Python", true);
            if (file.isExpanded)
            {
                Field("simulationPly", "模拟 PLY");
                Field("simulationPose", "对齐与出生点 JSON");
                string current = LiveGaussianSource.Python;
                string python = EditorGUILayout.DelayedTextField("Python 路径", current);
                if (current != python) LiveGaussianSource.Python = python;
                EditorGUILayout.LabelField("留空使用 py.exe -3.12，需 NumPy。", EditorStyles.miniLabel);
            }
        }
        else
        {
            Field("host", "发送端主机");
            var port = settings.FindProperty("port");
            port.intValue = Mathf.Clamp(EditorGUILayout.DelayedIntField("TCP 端口", port.intValue), 1, 65535);
            EditorGUILayout.LabelField("直接接收 GSP1，仅用于可信网络。不会启动模拟器。", EditorStyles.wordWrappedMiniLabel);
        }
        Field("maxPoints", "接收高斯上限");
        settings.ApplyModifiedProperties();
        using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
        {
            if (GUILayout.Button("仅电脑试播 40 秒 · 不启动头显", GUILayout.Height(26)))
                DesktopStreamPreview.StartPreview();
        }
    }
}
#endif
