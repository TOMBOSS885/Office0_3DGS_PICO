using RoomXR;
using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(StaticGaussianSource))]
internal sealed class StaticSourceInspector : Editor
{
    [System.NonSerialized] string rejected;

    public override void OnInspectorGUI()
    {
        var input = (StaticGaussianSource)target;
        var viewer = input.GetComponent<GaussianViewer>();
        EditorGUILayout.LabelField("静态 PLY 加载", EditorStyles.boldLabel);
        if (!input.enabled) return;
        serializedObject.Update();
        var limit = serializedObject.FindProperty("maxPoints");
        using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
        {
            EditorGUI.BeginChangeCheck();
            int entered = EditorGUILayout.DelayedIntField("静态加载上限", limit.intValue);
            if (EditorGUI.EndChangeCheck())
            {
                limit.intValue = Mathf.Clamp(entered, 1, StaticGaussianSource.MaxPoints);
                rejected = null;
            }
        }
        EditorGUILayout.LabelField("超限时拒绝整份模型。新 PLY 的 Importer 另有 Vertex Limit，默认 300 万。", EditorStyles.wordWrappedMiniLabel);
        var model = serializedObject.FindProperty("model");
        EditorGUI.BeginChangeCheck();
        EditorGUILayout.PropertyField(model, new GUIContent("静态模型"));
        bool changed = EditorGUI.EndChangeCheck();
        if (changed)
        {
            rejected = null;
            if (model.objectReferenceValue is GaussianCloud candidate &&
                !StaticGaussianSource.CheckCount(candidate.Count, limit.intValue, out rejected))
            {
                // Reject the drop before it can replace the authored reference.
                model.objectReferenceValue = input.model;
                changed = false;
            }
        }
        EditorGUILayout.PropertyField(serializedObject.FindProperty("axis"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("drawInSceneView"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("autoLoadSingleImport"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("autoFrameNewFiles"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("stagedCloud"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("exampleAlignment"));
        if (serializedObject.ApplyModifiedProperties())
        {
            if (changed && input.model) RoomSetup.Use(viewer, input.model);
            else
            {
                if (!Application.isPlaying) Undo.RecordObject(viewer, "Static Gaussian Settings");
                input.ApplySettings();
                EditorApplication.QueuePlayerLoopUpdate();
                SceneView.RepaintAll();
            }
        }
        if (GUILayout.Button("选择 PLY 文件…", GUILayout.Height(28)))
        {
            rejected = null;
            RoomSetup.ChooseFile(viewer);
        }
        SceneSpawn.DrawInspector(viewer);
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("完整取景  F")) RoomSetup.Focus(viewer);
            if (GUILayout.Button("回到出生点  R")) RoomSetup.Home(viewer);
        }
        var current = viewer.mobilePass ? viewer.cloud : input.model;
        if (current)
            EditorGUILayout.LabelField($"静态模型 {current.Count:N0} / {input.maxPoints:N0} 个高斯 · SH {current.Degree} 阶");
        if (!string.IsNullOrEmpty(rejected)) EditorGUILayout.HelpBox("未切换模型。" + rejected, MessageType.Warning);
        if (!StaticGaussianSource.CheckPlayLimit(viewer, out var reason))
            EditorGUILayout.HelpBox(reason, MessageType.Warning);
#if UNITY_EDITOR_WIN
        bool ready = !Application.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling &&
            input.isActiveAndEnabled && viewer.isActiveAndEnabled && !viewer.mobilePass &&
            StaticGaussianSource.Selected(viewer) && viewer.cloud && viewer.cloud == input.model &&
            StaticGaussianSource.CanLoad(viewer, viewer.cloud.Count, out _);
        using (new EditorGUI.DisabledScope(!ready))
        {
            if (GUILayout.Button("仅电脑试播 40 秒 · 不启动头显", GUILayout.Height(26)))
            {
                if (Object.FindFirstObjectByType<GaussianViewer>() == viewer) DesktopStreamPreview.StartPreview();
                else Debug.LogWarning("电脑试播只支持当前场景的主 Gaussian Viewer。", viewer);
            }
        }
        if (GUILayout.Button("查看日志")) PreviewMonitor.ShowFolder();
#endif
    }
}
