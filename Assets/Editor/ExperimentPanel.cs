#if UNITY_EDITOR_WIN
using System.IO;
using RoomXR;
using UnityEditor;
using UnityEngine;

internal static class ExperimentPanel
{
    static bool expanded;

    public static void Draw(GaussianViewer viewer)
    {
        var pointer=Application.isPlaying && Camera.main ? Camera.main.GetComponent<PreviewPointing>() : null;
        if (pointer && pointer.ExperimentStatus is string status)
        {
            EditorGUILayout.HelpBox(status,pointer.ExperimentWarning?MessageType.Warning:MessageType.Info);
            if (GUILayout.Button("停止实验记录与回传")) pointer.StopExperiment();
        }
        expanded=EditorGUILayout.Foldout(expanded,"实验记录与回传"+(InteractionExperiment.Armed?"（下一次串流已启用）":""),true);
        if (!expanded) return;
        using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
        {
            EditorGUILayout.HelpBox("经参与者同意后开启。每次仅记录一轮头姿、视线、手柄、手势和地图坐标。停止播放后自动关闭。",MessageType.Info);
            var rate=EditorGUILayout.IntSlider("采样目标 Hz",InteractionExperiment.Rate,1,90);
            if (rate!=InteractionExperiment.Rate) InteractionExperiment.Rate=rate;
            bool mirror=EditorGUILayout.ToggleLeft("同时用 UDP 发送到实验接收端",InteractionExperiment.Mirror);
            if (mirror!=InteractionExperiment.Mirror) InteractionExperiment.Mirror=mirror;
            if (InteractionExperiment.Mirror)
            {
                var address=EditorGUILayout.TextField("接收端 IPv4",InteractionExperiment.Address).Trim();
                if (address!=InteractionExperiment.Address) InteractionExperiment.Address=address;
                int port=EditorGUILayout.IntField("端口",InteractionExperiment.Port);
                if (port!=InteractionExperiment.Port) InteractionExperiment.Port=port;
                EditorGUILayout.HelpBox("明文单向发送，仅用于本机或可信专网。发送成功不代表对端已收到。",MessageType.Warning);
            }
            bool valid=viewer.pointInteraction && (!InteractionExperiment.Mirror || InteractionExperiment.ValidAddress);
            if (!viewer.pointInteraction) EditorGUILayout.HelpBox("请先在渲染与画质中开启 Point Interaction。",MessageType.Warning);
            else if (!valid) EditorGUILayout.HelpBox("请填写接收端的 IPv4 地址和 1–65535 端口。",MessageType.Warning);
            using (new EditorGUI.DisabledScope(!valid && !InteractionExperiment.Armed))
            {
                var armed=EditorGUILayout.ToggleLeft("仅下一次 PICO 串流采集实验数据",InteractionExperiment.Armed);
                if (armed!=InteractionExperiment.Armed) InteractionExperiment.Armed=armed;
            }
        }
        if (!string.IsNullOrEmpty(InteractionExperiment.LastResult))
            EditorGUILayout.HelpBox("上次实验　"+InteractionExperiment.LastResult,MessageType.Info);
        var file=InteractionExperiment.LastFile;
        if (!string.IsNullOrEmpty(file) && GUILayout.Button("定位最近一次 JSONL"))
        {
            if (File.Exists(file)) EditorUtility.RevealInFinder(file);
            else Debug.LogWarning("未找到上次记录，请检查文件是否已移动或写入失败。");
        }
        using (new EditorGUI.DisabledScope(!Directory.Exists(InteractionExperiment.Folder)))
            if (GUILayout.Button("打开实验记录目录")) EditorUtility.RevealInFinder(InteractionExperiment.Folder);
    }
}
#endif
