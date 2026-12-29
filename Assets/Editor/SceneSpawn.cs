using RoomXR;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

// The Scene camera is the eye pose. SceneView.pivot is the orbit target.
[InitializeOnLoad]
internal static class SceneSpawn
{
    const string Label="用当前 Scene 视角设置出生点";
    const string MenuPath="3DGS/"+Label;
    static readonly GUIContent Button=new GUIContent(Label,
        "保存当前 Scene 相机的位置和朝向。头显沿用水平朝向，俯仰跟随头部。Ctrl+Z 撤销，Ctrl+S 保存场景。");

    static SceneSpawn(){
        if(!Application.isBatchMode)SceneView.duringSceneGui+=DrawScene;
    }

    static bool EditingStatic {
        get {
            if(EditorApplication.isPlayingOrWillChangePlaymode || PrefabStageUtility.GetCurrentPrefabStage()!=null)return false;
#if UNITY_EDITOR_WIN
            if(!StaticGaussianSource.Selected(ActiveViewer()))return false;
#endif
            return true;
        }
    }

    internal static RoomNavigation Navigation(GaussianViewer viewer){
        if(!viewer)return null;
        foreach(var nav in Object.FindObjectsByType<RoomNavigation>(FindObjectsSortMode.None))
            if(nav.viewer==viewer && nav.gameObject.scene==viewer.gameObject.scene)return nav;
        return null;
    }

    static GaussianViewer ActiveViewer(){
        var camera=Camera.main;
        var nav=camera?camera.GetComponentInParent<RoomNavigation>():null;
        return nav && nav.head==camera && nav.gameObject.scene==SceneManager.GetActiveScene()?nav.viewer:null;
    }

    static bool Perspective(SceneView scene)=>scene && scene.camera && !scene.in2DMode && !scene.orthographic;

    static void DrawScene(SceneView scene){
        if(!EditingStatic || !Perspective(scene))return;
        var viewer=ActiveViewer();
        if(!viewer || !viewer.cloud || !viewer.drawInSceneView)return;
        Handles.BeginGUI();
        try{
            var rect=new Rect((scene.position.width-208f)*.5f,10f,208f,26f);
            if(GUI.Button(rect,Button))Capture(viewer,scene);
        }finally{Handles.EndGUI();}
    }

    internal static void DrawInspector(GaussianViewer viewer){
        if(!EditingStatic)return;
        var scene=SceneView.lastActiveSceneView;
        using(new EditorGUI.DisabledScope(!viewer.cloud || !Perspective(scene))){
            if(GUILayout.Button(Button,GUILayout.Height(28)))Capture(viewer,scene);
        }
        if(!viewer.cloud)EditorGUILayout.HelpBox("请先选择静态 PLY。",MessageType.Info);
        else if(!Perspective(scene))EditorGUILayout.HelpBox("打开 Scene 并切换到透视视图（Persp）。",MessageType.Info);
    }

    [MenuItem(MenuPath,true)]
    static bool CanCapture(){
        if(!EditingStatic || !Perspective(SceneView.lastActiveSceneView))return false;
        var viewer=ActiveViewer();
        return viewer && viewer.cloud;
    }
    [MenuItem(MenuPath)]
    static void CaptureActive()=>Capture(ActiveViewer(),SceneView.lastActiveSceneView);

    static void Capture(GaussianViewer viewer,SceneView scene){
        if(!EditingStatic || !Perspective(scene) || !viewer || !viewer.cloud)return;
        var nav=Navigation(viewer);
        if(!nav || !nav.head || !nav.spawn || nav.spawn.gameObject.scene!=viewer.gameObject.scene ||
           nav.spawn.IsChildOf(nav.transform) || !nav.head.transform.IsChildOf(nav.transform)){
            scene.ShowNotification(new GUIContent("请检查 XR Origin 的 Head、Viewer 和独立 Spawn Point 引用"));
            return;
        }
        var eye=scene.camera.transform;
        Apply(nav,new Pose(eye.position,eye.rotation));
        EditorSceneManager.MarkSceneDirty(viewer.gameObject.scene);
        scene.ShowNotification(new GUIContent("已设为出生点    Ctrl+Z 撤销    Ctrl+S 保存场景"));
        EditorApplication.QueuePlayerLoopUpdate();
        SceneView.RepaintAll();
    }

    internal static void Apply(RoomNavigation nav,Pose pose){
        var viewer=nav.viewer;
        var changed=new Object[]{nav.spawn,nav,viewer,nav.transform,nav.head.transform};
        Undo.IncrementCurrentGroup();
        int group=Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(Label);
        Undo.RecordObjects(changed,Label);
        nav.spawn.SetPositionAndRotation(pose.position,pose.rotation);
        nav.anchorAtSpawn=true;
        // Loading a new cloud can otherwise replace the chosen pose on Start and ResetView.
        if(viewer.cloud!=viewer.stagedCloud){
            viewer.autoFrameNewFiles=false;
            if(viewer.TryGetComponent<StaticGaussianSource>(out var input)){
                Undo.RecordObject(input,Label);
                input.autoFrameNewFiles=false;
                if(PrefabUtility.IsPartOfPrefabInstance(input))
                    PrefabUtility.RecordPrefabInstancePropertyModifications(input);
            }
        }
        RoomSetup.PlaceAtSpawn(nav);
        foreach(var item in changed)
            if(PrefabUtility.IsPartOfPrefabInstance(item))PrefabUtility.RecordPrefabInstancePropertyModifications(item);
        Undo.CollapseUndoOperations(group);
    }
}
