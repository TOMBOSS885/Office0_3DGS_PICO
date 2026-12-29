using RoomXR;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

// One-time migration for older scenes. Never save a scene on import.
internal static class GaussianSources
{
    const string Install = "3DGS/添加独立的静态和实时组件";
    [MenuItem(Install,true)]
    static bool Ready() => !EditorApplication.isPlayingOrWillChangePlaymode &&
        Object.FindFirstObjectByType<GaussianViewer>();

    [MenuItem(Install)]
    static void Add() => InstallOn(Object.FindFirstObjectByType<GaussianViewer>());

    public static void InstallOn(GaussianViewer viewer)
    {
        if (!viewer || EditorApplication.isPlayingOrWillChangePlaymode) return;
        var file = viewer.GetComponent<StaticGaussianSource>();
        var stream = viewer.GetComponent<LiveGaussianSource>();
        bool live = stream && stream.enabled;
        if (file && stream) return;
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName("添加独立的高斯输入组件");
        if (file) Undo.RecordObject(file, "静态 PLY");
        if (stream) Undo.RecordObject(stream, "实时高斯地图");
        if (!file) file = Undo.AddComponent<StaticGaussianSource>(viewer.gameObject);
        if (!stream) stream = Undo.AddComponent<LiveGaussianSource>(viewer.gameObject);
        stream.enabled = live;
        file.enabled = !live;
        if (PrefabUtility.IsPartOfPrefabInstance(viewer))
        {
            PrefabUtility.RecordPrefabInstancePropertyModifications(file);
            PrefabUtility.RecordPrefabInstancePropertyModifications(stream);
        }
        EditorSceneManager.MarkSceneDirty(viewer.gameObject.scene);
        Undo.CollapseUndoOperations(group);
        Selection.activeGameObject = viewer.gameObject;
        InternalEditorUtility.SetIsInspectorExpanded(viewer,false);
        InternalEditorUtility.SetIsInspectorExpanded(file,true);
        InternalEditorUtility.SetIsInspectorExpanded(stream,true);
        SceneView.RepaintAll();
    }

}
