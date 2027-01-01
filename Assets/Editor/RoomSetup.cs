using System;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.Build;
using UnityEngine.Rendering;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;
using Unity.XR.CoreUtils;
using Unity.XR.PXR;
using RoomXR;
using Object=UnityEngine.Object;

[CustomEditor(typeof(GaussianViewer))]
public class GaussianInspector : Editor
{
    bool rendering, headset;
    public override bool RequiresConstantRepaint() => headset && Application.isPlaying;

    public override void OnInspectorGUI()
    {
        var viewer = (GaussianViewer)target;
        if (!Application.isPlaying && (!viewer.GetComponent<StaticGaussianSource>() || !viewer.GetComponent<LiveGaussianSource>()))
        {
            if (GUILayout.Button("为旧场景添加独立的输入组件"))
            {
                GaussianSources.InstallOn(viewer);
                GUIUtility.ExitGUI();
            }
        }
        rendering = EditorGUILayout.Foldout(rendering, "渲染与画质", true);
        if (rendering)
        {
            serializedObject.Update();
            DrawPropertiesExcluding(serializedObject, "m_Script", "cloud", "stagedCloud", "exampleAlignment",
                "axis", "autoFrameNewFiles", "autoLoadSingleImport", "drawInSceneView");
            serializedObject.ApplyModifiedProperties();
        }
#if UNITY_EDITOR_WIN
        headset = EditorGUILayout.Foldout(headset, "PICO 串流与交互", true);
        if (!headset || Application.isBatchMode) return;
        UsbGazeMenu.Draw(viewer);
        DrawPreviewInfo(viewer);
#endif
    }

#if UNITY_EDITOR_WIN
    static void DrawPreviewInfo(GaussianViewer v)
    {
        var xr=UnityEditor.XR.Management.XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Standalone);
        var loaders=xr?.Manager?.activeLoaders;
        bool ready=xr && xr.InitManagerOnStart && loaders!=null && loaders.Count==1 && loaders[0] &&
                   loaders[0].GetType().FullName=="Unity.XR.PICO.LivePreview.PXR_PTLoader";
        if(!ready)
            EditorGUILayout.HelpBox("串流需要在 XR Plug-in Management 的 PC 选项卡启用 Initialize XR on Startup 和 PICO Live Preview。",MessageType.Warning);
        else if(SystemInfo.graphicsDeviceType!=GraphicsDeviceType.Direct3D11)
            EditorGUILayout.HelpBox("请将 Windows 图形接口设为 Direct3D11 并重启 Unity。",MessageType.Warning);
        else if(!Application.isPlaying)
            EditorGUILayout.HelpBox("唤醒头显，确认 PICO Developer Center 已连接，点击顶部 ▶ 串流当前场景。参数在下次播放时生效。",MessageType.Info);
        else if(v.previewPass)
            EditorGUILayout.HelpBox("PICO Live Preview · "+SystemInfo.graphicsDeviceName+
                (v.previewMirror?" · 左眼镜像":" · 已关闭电脑镜像，Game 窗口可能为黑色")+"。请在 PICO Developer Center 确认接收状态。",MessageType.Info);
        if(v.lodActive)
            EditorGUILayout.HelpBox($"动态 LOD · {(v.usesEyeGaze?"眼动注视点":"头部朝向中心")} · 半角 {v.focusDegrees:0.##}° · 中心 {v.FocusCount:N0} / 可见 {v.VisibleCount:N0} · 外围调节强度 {v.lodPressure:P0}",MessageType.Info);
        else if(v.cloud && (!Application.isPlaying || v.previewPass) && !v.fastPreview){
            if(v.previewOpacity<=0)
                EditorGUILayout.HelpBox("Preview Opacity 为 0，串流使用原画，动态 LOD 和中心半角不生效。大模型可能掉帧。",MessageType.Info);
            else if(v.cloud.Count<500000)
                EditorGUILayout.HelpBox("模型少于 50 万个高斯，串流保留全视野细节，中心半角仅在动态 LOD 启用时生效。",MessageType.Info);
        }
        if(v.pointInteraction){
            if(v.eyeSource && !(v.eyeSource is IPreviewEyeSource))
                EditorGUILayout.HelpBox("Eye Source 需要实现 IPreviewEyeSource。",MessageType.Warning);
            if(v.pointReceiver && !(v.pointReceiver is IScenePointSink))
                EditorGUILayout.HelpBox("Point Receiver 需要实现 IScenePointSink。",MessageType.Warning);
            EditorGUILayout.HelpBox("侧握加同侧摇杆可微调射线。无手柄时可在 Game 中按空格选点。",MessageType.Info);
            if(v.previewPass){
                string source=v.usesEyeGaze?"眼动":v.allowHeadPointer&&!v.requireTrackedEyes?"头部朝向":"等待眼动";
                EditorGUILayout.LabelField("当前指向",source);
            }
        }
    }
#endif
}

public static class RoomSetup
{
    public const string ScenePath="Assets/Scenes/GaussianRoom.unity";
    static GaussianViewer Active()=>Object.FindFirstObjectByType<GaussianViewer>();
    // Keep distinct captures with the same filename. Compare at most two
    // small chunks in memory, even for multi-hundred-MB PLYs.
    static bool SameFile(string a,string b){
        if(!File.Exists(b) || new FileInfo(a).Length!=new FileInfo(b).Length)return false;
        using var x=File.OpenRead(a);
        using var y=File.OpenRead(b);
        var left=new byte[128*1024];var right=new byte[left.Length];
        int n;
        while((n=x.Read(left,0,left.Length))>0){
            int offset=0;
            while(offset<n){
                int read=y.Read(right,offset,n-offset);
                if(read==0)return false;
                offset+=read;
            }
            if(!left.AsSpan(0,n).SequenceEqual(right.AsSpan(0,n)))return false;
        }
        return y.ReadByte()==-1;
    }
    internal static int CheckFile(GaussianViewer viewer,string path){
        int count=GaussianPly.VertexCount(path);
        if(!StaticGaussianSource.CanLoad(viewer,count,out var reason))
            throw new InvalidDataException(reason);
        return count;
    }
    // Only check the importer if no cached GaussianCloud exists. Never change
    // a per-asset override or reimport a usable model to apply the viewer limit.
    internal static void CheckImportLimit(GaussianViewer viewer,int count,string assetPath){
        var importer=string.IsNullOrEmpty(assetPath)?null:AssetImporter.GetAtPath(assetPath) as GaussianCloudImporter;
        int limit=importer?importer.vertexLimit:3_000_000;
        if(count>limit)
            throw new InvalidDataException($"文件有 {count:N0} 个高斯，符合组件的静态加载上限 {StaticGaussianSource.LimitFor(viewer):N0}，" +
                $"但超过 PLY Importer 的 Vertex Limit（{limit:N0}）。两项设置互相独立。" +
                "请将文件放入 Assets，选中该 PLY，调高 Vertex Limit 并点击 Apply，再加载。也可在播放时直接打开原文件。");
    }
    [MenuItem("3DGS/选择 PLY 文件并加载...")]
    public static void ChooseFile()=>ChooseFile(Active());
    internal static void ChooseFile(GaussianViewer v){
        if(!StaticGaussianSource.Selected(v)){Debug.LogWarning("请先勾选静态 PLY 加载。");return;}
        string path=EditorUtility.OpenFilePanel("打开一个 3DGS PLY","","ply");
        if(string.IsNullOrEmpty(path))return;
        try{
            int count=CheckFile(v,path);
            var inside=FileUtil.GetProjectRelativePath(path);
            bool external=string.IsNullOrEmpty(inside)||!inside.StartsWith("Assets/",StringComparison.OrdinalIgnoreCase);
            string candidate=external?"Assets/Office0/Data/"+Path.GetFileName(path):inside;
            if(!external || SameFile(path,candidate)){
                var existing=AssetDatabase.LoadAssetAtPath<GaussianCloud>(candidate);
                if(existing){Use(v,existing);return;}
            }
            if(EditorApplication.isPlaying){
                var file=v.GetComponent<StaticGaussianSource>();
                if(!file)file=v.gameObject.AddComponent<StaticGaussianSource>();
                file.OpenFile(path);return;
            }
            CheckImportLimit(v,count,external?null:inside);
            if(external){
                inside=AssetDatabase.GenerateUniqueAssetPath(candidate);
                File.Copy(path,inside);
            }
            CloudDrop.suppress=true;
            try{AssetDatabase.ImportAsset(inside,ImportAssetOptions.ForceSynchronousImport);}
            finally{CloudDrop.suppress=false;}
            var asset=AssetDatabase.LoadAssetAtPath<GaussianCloud>(inside);
            if(!asset)throw new InvalidDataException("导入失败。请在 Console 查看具体原因。若高斯数量超过上限，选中 PLY，检查 Inspector 中的 Vertex Limit。");
            Use(v,asset);
        }catch(Exception ex){EditorUtility.DisplayDialog("3DGS",ex.Message,"确定");}
    }
    [MenuItem("Assets/3DGS/在当前场景加载",true)]
    static bool IsCloud()=>Selection.activeObject is GaussianCloud;
    [MenuItem("Assets/3DGS/在当前场景加载")]
    static void Selected()=>Use(Selection.activeObject as GaussianCloud);
    public static void Use(GaussianCloud cloud)=>Use(Active(),cloud);
    internal static void Use(GaussianViewer v,GaussianCloud cloud){
        if(!cloud)return;
        if(!v){Debug.LogError("请先打开 GaussianRoom 场景。");return;}
        if(!StaticGaussianSource.Selected(v)){Debug.LogWarning("请先勾选静态 PLY 加载。");return;}
        if(!StaticGaussianSource.CanLoad(v,cloud.Count,out var reason)){Debug.LogWarning(reason,v);return;}
        var walk=Object.FindFirstObjectByType<RoomNavigation>();
        if(!Application.isPlaying){
            Undo.RecordObject(v,"Load Gaussian PLY");
            if(v.TryGetComponent<StaticGaussianSource>(out var input))Undo.RecordObject(input,"Load Gaussian PLY");
            if(walk)Undo.RecordObjects(new Object[]{walk.transform,walk.head.transform,walk.head},"Frame Gaussian PLY");
        }
        bool frame=StaticGaussianSource.UseAsset(v,cloud);
        if(!frame&&v.stagedCloud==cloud)Home(v);
        if(!Application.isPlaying){EditorUtility.SetDirty(v);EditorSceneManager.MarkSceneDirty(v.gameObject.scene);}
        Selection.activeGameObject=v.gameObject;
        if(frame)AlignSceneView(Camera.main);
        EditorApplication.QueuePlayerLoopUpdate();SceneView.RepaintAll();
    }
    [MenuItem("3DGS/对齐到室内相机")]
    public static void AlignRoom(){
        var v=Active();
        if(!v || !StaticGaussianSource.Selected(v) || !v.cloud || !Camera.main)return;
        if(!v.stagedCloud || v.cloud!=v.stagedCloud){
            EditorUtility.DisplayDialog("3DGS","此场景未绑定当前模型的室内视点。请打开对应模型的场景。","确定");
            return;
        }
        Home(v);
        var type=typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
        if(type!=null)EditorWindow.GetWindow(type).Focus();
    }
    [InitializeOnLoadMethod]
    static void RegisterSceneViewAlignment(){
        if(Application.isBatchMode)return;
        EditorSceneManager.sceneOpened+= (scene,mode)=>{
            if(mode!=OpenSceneMode.Single)return;
            EditorApplication.delayCall+=()=>{
                var v=Active();
                if(v && v.gameObject.scene==scene && v.cloud && v.cloud==v.stagedCloud && !v.autoFrameNewFiles && Camera.main)
                    AlignSceneView(Camera.main);
            };
        };
    }
    [MenuItem("3DGS/完整取景")]
    public static void FocusSelected(){if(Active())Focus(Active());}
    public static void Focus(GaussianViewer v){
        v.Frame();
        if(SceneView.lastActiveSceneView)SceneView.lastActiveSceneView.Frame(v.SceneBounds,true);
        EditorApplication.QueuePlayerLoopUpdate();SceneView.RepaintAll();
    }
    public static void Home(GaussianViewer v){
        var walk=SceneSpawn.Navigation(v);
        if(!walk||!walk.spawn||!walk.head)return;
        if(Application.isPlaying)walk.ResetView();
        else{
            PlaceAtSpawn(walk);
            AlignSceneView(walk.head);
            EditorApplication.QueuePlayerLoopUpdate();SceneView.RepaintAll();
        }
    }
    internal static void PlaceAtSpawn(RoomNavigation walk){
        walk.transform.rotation=Quaternion.Euler(0,walk.spawn.eulerAngles.y,0);
        walk.head.transform.localPosition=Vector3.zero;
        walk.head.transform.rotation=walk.spawn.rotation;
        walk.transform.position+=walk.spawn.position-walk.head.transform.position;
    }
    public static void AlignSceneView(Camera cam){
        var scene=SceneView.lastActiveSceneView;
        if(!scene||!cam)return;
        scene.in2DMode=false;scene.drawGizmos=false;scene.showGrid=false;
        var s=scene.cameraSettings;s.fieldOfView=cam.fieldOfView;scene.cameraSettings=s;
        float dist=2f;
        scene.LookAtDirect(cam.transform.position+cam.transform.forward*dist,cam.transform.rotation,
            dist*Mathf.Sin(cam.fieldOfView*.5f*Mathf.Deg2Rad));
        scene.Repaint();
    }
    public static void Create(){
        if(File.Exists(ScenePath))throw new InvalidOperationException("Scene already exists. Existing edits preserved.");
        ConfigureAndroid();
        var paths=AssetDatabase.FindAssets("t:GaussianCloud").Select(AssetDatabase.GUIDToAssetPath).ToArray();
        if(paths.Length==0){
            foreach(var p in Directory.GetFiles("Assets","*.ply",SearchOption.AllDirectories))
                AssetDatabase.ImportAsset(p.Replace('\\','/'),ImportAssetOptions.ForceSynchronousImport|ImportAssetOptions.ForceUpdate);
            paths=AssetDatabase.FindAssets("t:GaussianCloud").Select(AssetDatabase.GUIDToAssetPath).ToArray();
        }
        if(paths.Length!=1)throw new Exception("Initial setup expects exactly one example PLY.");
        var scene=EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
        var cloud=AssetDatabase.LoadAssetAtPath<GaussianCloud>(paths[0]);
        var rig=new GameObject("XR Origin");
        var offset=new GameObject("Camera Offset");offset.transform.SetParent(rig.transform,false);
        var camGO=new GameObject("Main Camera");camGO.transform.SetParent(offset.transform,false);
        camGO.tag="MainCamera";
        var cam=camGO.AddComponent<Camera>();cam.clearFlags=CameraClearFlags.SolidColor;
        cam.backgroundColor=new Color(.025f,.033f,.047f);cam.nearClipPlane=.04f;cam.farClipPlane=90;
        cam.fieldOfView=62;cam.allowHDR=false;cam.allowMSAA=false;cam.stereoTargetEye=StereoTargetEyeMask.Both;
        camGO.AddComponent<AudioListener>();
        var track=camGO.AddComponent<TrackedPoseDriver>();
        track.positionInput=new InputActionProperty(new InputAction("HMD Position",InputActionType.Value,"<XRHMD>/centerEyePosition",expectedControlType:"Vector3"));
        track.rotationInput=new InputActionProperty(new InputAction("HMD Rotation",InputActionType.Value,"<XRHMD>/centerEyeRotation",expectedControlType:"Quaternion"));
        track.trackingStateInput=new InputActionProperty(new InputAction("HMD Tracking",InputActionType.Value,"<XRHMD>/trackingState",expectedControlType:"Integer"));
        track.updateType=TrackedPoseDriver.UpdateType.UpdateAndBeforeRender;
        var origin=rig.AddComponent<XROrigin>();
        origin.Origin=rig;origin.Camera=cam;origin.CameraFloorOffsetObject=offset;
        origin.RequestedTrackingOriginMode=XROrigin.TrackingOriginMode.Floor;origin.CameraYOffset=1.6f;
        offset.transform.localPosition=Vector3.up*1.6f;
        var manager=rig.AddComponent<PXR_Manager>();
        manager.useRecommendedAntiAliasingLevel=false;manager.eyeTracking=false;manager.openMRC=false;
        var v=new GameObject("Gaussian Scene").AddComponent<GaussianViewer>();
        v.shader=Shader.Find("Office0/Stereo Gaussian");
        if(!v.shader)throw new InvalidOperationException("Missing splat shader");
        v.cloud=v.stagedCloud=cloud;
        var spawn=new GameObject("Spawn Point").transform;
        var walk=rig.AddComponent<RoomNavigation>();walk.head=cam;walk.offset=offset.transform;walk.spawn=spawn;walk.viewer=v;
        // Only this example scene uses a calibration preset. The importer and renderer do not read this file.
        var preset=JsonUtility.FromJson<Preset>(File.ReadAllText("Tools/ExamplePose.json"));
        v.exampleAlignment=new GameObject("Example Alignment").transform;
        v.exampleAlignment.SetParent(v.transform,false);
        v.exampleAlignment.SetPositionAndRotation(preset.translation,Quaternion.LookRotation(preset.forward,preset.up));
        spawn.SetPositionAndRotation(preset.eye,Quaternion.LookRotation(preset.look,Vector3.up));
        walk.roomLimits=new Bounds(preset.limitCenter,preset.limitSize);
        GaussianSources.InstallOn(v);
        Home(v);
        if(!EditorSceneManager.SaveScene(scene,ScenePath))throw new Exception("Cannot save scene");
        EditorBuildSettings.scenes=new[]{new EditorBuildSettingsScene(ScenePath,true)};
        AssetDatabase.SaveAssets();
        Debug.Log($"ROOM_CREATED {paths[0]}");
    }
    [Serializable] public class Preset {
        public Vector3 translation,forward,up,eye,look,limitCenter,limitSize;
    }
    static void ConfigureAndroid(){
        PlayerSettings.productName="Gaussian Room";
        PlayerSettings.companyName="Local Lab";
        PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android,"local.gpsslam.office0vr");
        PlayerSettings.Android.minSdkVersion=AndroidSdkVersions.AndroidApiLevel29;
        PlayerSettings.Android.targetArchitectures=AndroidArchitecture.ARM64;
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android,ScriptingImplementation.IL2CPP);
        PlayerSettings.defaultInterfaceOrientation=UIOrientation.LandscapeLeft;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android,false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.Android,new[]{GraphicsDeviceType.Vulkan});
    }
}
