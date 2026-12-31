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
        if (pointer && pointer.ExperimentStatus != null)
        {
            EditorGUILayout.HelpBox("实验记录中　"+pointer.ExperimentStatus,MessageType.Info);
            if (GUILayout.Button("停止实验记录与回传")) pointer.StopExperiment();
        }
        expanded=EditorGUILayout.Foldout(expanded,"实验记录与回传"+(InteractionExperiment.Armed?"（下一次串流已启用）":""),true);
        if (!expanded) return;
        using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
        {
            EditorGUILayout.HelpBox("经参与者同意后开启。每次仅记录一轮头姿、视线、手柄、手势和地图坐标。停止播放后自动关闭。",MessageType.Info);
            InteractionExperiment.Rate=EditorGUILayout.IntSlider("采样目标 Hz",InteractionExperiment.Rate,1,90);
            InteractionExperiment.Mirror=EditorGUILayout.ToggleLeft("同时用 UDP 发送到实验接收端",InteractionExperiment.Mirror);
            if (InteractionExperiment.Mirror)
            {
                InteractionExperiment.Address=EditorGUILayout.TextField("接收端 IPv4",InteractionExperiment.Address).Trim();
                InteractionExperiment.Port=EditorGUILayout.IntField("端口",InteractionExperiment.Port);
                EditorGUILayout.HelpBox("明文单向发送，仅用于本机或可信专网。发送成功不代表对端已收到。",MessageType.Warning);
            }
            bool valid=viewer.pointInteraction && (!InteractionExperiment.Mirror || InteractionExperiment.ValidAddress);
            if (!valid) EditorGUILayout.HelpBox("请开启 Point Interaction 并核对接收端地址。",MessageType.Warning);
            using (new EditorGUI.DisabledScope(!valid && !InteractionExperiment.Armed))
                InteractionExperiment.Armed=EditorGUILayout.ToggleLeft("仅下一次 PICO 串流采集实验数据",InteractionExperiment.Armed);
        }
        using (new EditorGUI.DisabledScope(!Directory.Exists(InteractionExperiment.Folder)))
            if (GUILayout.Button("打开实验记录目录")) EditorUtility.RevealInFinder(InteractionExperiment.Folder);
    }
}
#endif
