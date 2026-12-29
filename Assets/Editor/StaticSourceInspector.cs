using RoomXR;
using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(StaticGaussianSource))]
internal sealed class StaticSourceInspector : Editor
{
    public override void OnInspectorGUI()
    {
        var input = (StaticGaussianSource)target;
        var viewer = input.GetComponent<GaussianViewer>();
        EditorGUILayout.LabelField("静态 PLY 加载", EditorStyles.boldLabel);
        if (!input.enabled) return;
        serializedObject.Update();
        var model = serializedObject.FindProperty("model");
        EditorGUI.BeginChangeCheck();
        EditorGUILayout.PropertyField(model, new GUIContent("静态模型"));
        bool changed = EditorGUI.EndChangeCheck();
        EditorGUILayout.PropertyField(serializedObject.FindProperty("axis"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("drawInSceneView"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("autoLoadSingleImport"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("autoFrameNewFiles"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("stagedCloud"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("exampleAlignment"));
        if (serializedObject.ApplyModifiedProperties())
        {
            if (changed && input.model) RoomSetup.Use(input.model);
            else input.ApplySettings();
        }
        if (GUILayout.Button("选择 PLY 文件…", GUILayout.Height(28))) RoomSetup.ChooseFile();
        SceneSpawn.DrawInspector(viewer);
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("完整取景  F")) RoomSetup.Focus(viewer);
            if (GUILayout.Button("回到出生点  R")) RoomSetup.Home(viewer);
        }
        if (viewer.cloud)
            EditorGUILayout.LabelField($"{viewer.cloud.Count:N0} 个高斯 · SH {viewer.cloud.Degree} 阶");
    }
}
