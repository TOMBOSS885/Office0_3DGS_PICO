#if UNITY_EDITOR_WIN
using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using RoomXR;
using Object=UnityEngine.Object;

// Explicit local diagnostics only. A normal Play session has no time limit.
[InitializeOnLoad]
static class PreviewCheck
{
    const string Key="RoomXR.ShortCheck";
    const string StartMenu="3DGS/限时串流验证（30 秒）";
    const string ImageMenu="3DGS/同机位画质对比";
    static double deadline,checkAt;
    static ulong minCommit,minRam;
    static PreviewCheck(){
        EditorApplication.playModeStateChanged+=OnPlay;
    }

    [MenuItem(StartMenu,true)]
    [MenuItem(ImageMenu,true)]
    static bool CanStart()=>StaticGaussianSource.Selected(Object.FindFirstObjectByType<GaussianViewer>()) && !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;
    internal static void CancelPending()=>SessionState.EraseBool(Key);

    [MenuItem(StartMenu)]
    internal static void Start(){
        if(!CanStart() || !PreviewMemory.Check("短时验证",1L<<30))return;
        SessionState.SetBool(Key,true);
        EditorApplication.EnterPlaymode();
    }
    static void OnPlay(PlayModeStateChange state){
        if(!SessionState.GetBool(Key,false))return;
        if(state==PlayModeStateChange.EnteredPlayMode){
            deadline=EditorApplication.timeSinceStartup+30;
            minCommit=minRam=ulong.MaxValue;
            checkAt=0;
            EditorApplication.update+=Watch;
        }else if(state==PlayModeStateChange.ExitingPlayMode || state==PlayModeStateChange.EnteredEditMode){
            EditorApplication.update-=Watch;
            SessionState.EraseBool(Key);
            if(minCommit>0 && minCommit<ulong.MaxValue)
                Debug.Log($"LIVE_CHECK minCommitMiB={minCommit>>20} minRamMiB={minRam>>20}");
        }
    }
    static void Watch(){
        double now=EditorApplication.timeSinceStartup;
        if(now<checkAt)return;
        checkAt=now+.25;
        bool ok=PreviewMemory.Read(out var commit,out var ram);
        minCommit=Math.Min(minCommit,commit);
        minRam=Math.Min(minRam,ram);
        if(now<deadline){
            if(!ok || !PreviewMemory.Enough(commit,ram,512UL<<20))
                Debug.LogWarning("LIVE_CHECK memory warning_only");
            return;
        }
        EditorApplication.update-=Watch;
        Debug.Log("LIVE_CHECK timed stop");
        EditorApplication.ExitPlaymode();
    }

    [MenuItem(ImageMenu)]
    static void Images(){
        if(!CanStart())return;
        var v=Object.FindFirstObjectByType<GaussianViewer>();
        var nav=Object.FindFirstObjectByType<RoomNavigation>();
        if(!v || !v.cloud || !nav || !nav.spawn || !nav.head || v.mobilePass || v.previewPass ||
            Object.FindObjectsByType<GaussianViewer>(FindObjectsSortMode.None).Length!=1){
            Debug.LogWarning("请选择带单个 Gaussian Viewer 和出生点的电脑场景。");return;
        }
        if(!PreviewMemory.Check("画质对比",768L<<20))return;
        var input=v.cloud;
        string folder="Focus-"+DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        Directory.CreateDirectory("Evidence/"+folder);
        bool scene=v.drawInSceneView,dynamic=v.dynamicLod;
        float angle=v.focusDegrees,opacity=v.previewOpacity,pressure=v.lodPressure;
        var tmp=new GameObject("3DGS comparison"){hideFlags=HideFlags.HideAndDontSave};
        try{
            var cam=tmp.AddComponent<Camera>();
            cam.CopyFrom(nav.head);cam.enabled=false;
            cam.stereoTargetEye=StereoTargetEyeMask.None;
            cam.transform.SetPositionAndRotation(nav.spawn.position,nav.spawn.rotation);
            cam.aspect=1200f/680f;
            v.drawInSceneView=false;
            // Same camera, same source and same pressure, no second cloud.
            void Capture(string name){
                if(!PreviewMemory.Check("画质取样",512L<<20))throw new InvalidOperationException("Insufficient preview memory");
                RoomCheck.Capture(v,cam,folder+"/"+name);
                Debug.Log($"LIVE_IMAGE {folder}/{name} fov={cam.fieldOfView} degrees={v.focusDegrees} pressure={v.lodPressure} core={v.FocusCount} visible={v.VisibleCount}");
            }
            v.previewPass=false;v.Load(input,false);
            Capture("desktop");
            v.previewOpacity=0;
            PreviewStats.Prepare(v);
            Capture("full");
            if(input.Count>=500000 && input.Count<=4194304 && opacity>0 && dynamic){
                v.previewOpacity=opacity;
                PreviewStats.Prepare(v);
                v.focusDegrees=6;Capture("six");
                v.focusDegrees=angle;Capture("selected");
                v.lodPressure=1;Capture("pressure");
            }
        }finally{
            v.previewPass=v.lodActive=v.fastPreview=false;
            v.drawInSceneView=scene;v.dynamicLod=dynamic;
            v.focusDegrees=angle;v.previewOpacity=opacity;v.lodPressure=pressure;
            v.Load(input,false);
            Object.DestroyImmediate(tmp);
            SceneView.RepaintAll();
        }
    }
}
#endif
