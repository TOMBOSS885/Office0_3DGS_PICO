using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEngine;
using UnityEngine.XR.Management;
using Unity.XR.CoreUtils;
using RoomXR;
using Object=UnityEngine.Object;

// This script is copied only into the isolated Windows preview workspace.
public static class RoomLivePreview
{
    const string Provider="Unity.XR.PICO.LivePreview.PXR_PTLoader";
    public static void Open(){
        if(!File.Exists("PreviewScene.txt") || EditorUserBuildSettings.activeBuildTarget!=BuildTarget.StandaloneWindows64)
            throw new InvalidOperationException("Run Tools/Start-LivePreview.ps1 in the main project.");
        if(!EditorBuildSettings.TryGetConfigObject(XRGeneralSettings.k_SettingsKey,out XRGeneralSettingsPerBuildTarget settings))
            throw new InvalidOperationException("XR settings missing.");
        const BuildTargetGroup target=BuildTargetGroup.Standalone;
        if(!settings.HasManagerSettingsForBuildTarget(target))settings.CreateDefaultManagerSettingsForBuildTarget(target);
        var general=settings.SettingsForBuildTarget(target);
        var manager=general.Manager;
        if(manager.activeLoaders.Count==0)XRPackageMetadataStore.AssignLoader(manager,Provider,target);
        if(manager.activeLoaders.Count!=1 || manager.activeLoaders[0].GetType().FullName!=Provider)
            throw new InvalidOperationException("Expected only the PICO Live Preview loader for Windows.");
        general.InitManagerOnStart=true;
        EditorUtility.SetDirty(settings);EditorUtility.SetDirty(manager);EditorUtility.SetDirty(general);
        AssetDatabase.SaveAssets();
        CloudDrop.suppress=true;
        EditorSceneManager.OpenScene(File.ReadAllText("PreviewScene.txt").Trim());
        var viewer=Object.FindFirstObjectByType<GaussianViewer>();
        if(!viewer || !viewer.cloud || !viewer.shader || !viewer.shader.isSupported ||
            Object.FindObjectsByType<XROrigin>(FindObjectsSortMode.None).Length!=1 ||
            Object.FindObjectsByType<Camera>(FindObjectsSortMode.None).Length!=1 ||
            Object.FindObjectsByType<AudioListener>(FindObjectsSortMode.None).Length!=1)
            throw new InvalidOperationException("Check the 3DGS asset, shader and XR rig.");
        var timing=File.ReadAllText("PreviewTiming.txt").Trim().Split(' ');
        viewer.previewOpacity=float.Parse(File.ReadAllText("PreviewOpacity.txt"),System.Globalization.CultureInfo.InvariantCulture);
        viewer.previewHz=int.Parse(timing[4]);
        viewer.previewMirror=timing[3]=="1";
        SessionState.SetInt("RoomXR.Preview.Target",int.Parse(timing[0]));
        SessionState.SetInt("RoomXR.Preview.Queue",int.Parse(timing[1]));
        SessionState.SetBool("RoomXR.Preview.Measure",timing[2]=="1");
        viewer.drawInSceneView=false;
        Debug.Log($"LIVE_READY {SystemInfo.graphicsDeviceType} gpu={SystemInfo.graphicsDeviceName} loader={Provider} count={viewer.cloud.Count} SH={viewer.cloud.Degree}");
        if(Application.isBatchMode){
            viewer.previewPass=true;
            RoomCheck.Capture(viewer,Camera.main,"full");
            PreviewStats.Prepare(viewer);
            RoomCheck.Capture(viewer,Camera.main,"preview");
            CheckPan(viewer,Camera.main);
            if(ShaderUtil.ShaderHasError(viewer.shader))throw new Exception("Preview shader failed");
        }else EditorApplication.EnterPlaymode();
    }
    // Offscreen test only. Never change the tracked camera in a stream.
    static void CheckPan(GaussianViewer viewer,Camera camera){
        const int w=1200,h=680;
        var saved=camera.transform.rotation;
        var old=camera.targetTexture;
        var active=RenderTexture.active;
        var rt=new RenderTexture(w,h,24,RenderTextureFormat.ARGB32);
        var probe=new Texture2D(16,16,TextureFormat.RGB24,false);
        var frame=new Texture2D(w,h,TextureFormat.RGB24,false);
        try{
            camera.targetTexture=rt;
            int low=int.MaxValue,high=0,frames=0;
            float worst=0;
            Color32[] last=null;
            for(int i=0;i<=180;i++){
                float yaw=40f*Mathf.Sin(2*Mathf.PI*i/180f);
                camera.transform.rotation=Quaternion.AngleAxis(yaw,Vector3.up)*saved;
                camera.Render();
                low=Math.Min(low,viewer.VisibleCount);high=Math.Max(high,viewer.VisibleCount);
                RenderTexture.active=rt;
                probe.ReadPixels(new Rect(w/2-8,h/2-8,16,16),0,0,false);
                var sample=probe.GetPixels32();
                if(last!=null){
                    float difference=0;
                    for(int j=0;j<sample.Length;j++)
                        difference+=Mathf.Abs(sample[j].g-last[j].g);
                    worst=Math.Max(worst,difference/sample.Length);
                }
                last=sample;
                if(i==45||i==135){
                    frame.ReadPixels(new Rect(0,0,w,h),0,0,false);
                    File.WriteAllBytes("Evidence/pan-"+i+".png",frame.EncodeToPNG());
                }
                frames++;
            }
            if(low<=0||high==low)throw new Exception("Pan produced an empty or unchanged visible set");
            Debug.Log($"LIVE_PAN frames={frames} yaw=+/-40 visible={low}..{high} centerGreenMaxDelta={worst:F1}");
        }finally{
            camera.transform.rotation=saved;
            camera.targetTexture=old;RenderTexture.active=active;
            rt.Release();Object.DestroyImmediate(rt);Object.DestroyImmediate(probe);Object.DestroyImmediate(frame);
        }
    }
}
