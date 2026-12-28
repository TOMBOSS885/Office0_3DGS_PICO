#if UNITY_EDITOR_WIN
using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using Debug=UnityEngine.Debug;

namespace RoomXR
{
    // One component per Play. Uses the loaded XR rig without modifying the
    // scene, static alignment, tracking driver or the PLY import settings.
    [DefaultExecutionOrder(800),DisallowMultipleComponent]
    public sealed class LiveMapping : MonoBehaviour
    {
        static string Key=>"RoomXR.Map."+Application.dataPath+".";
        public static bool Enabled {
            get=>!Application.isBatchMode && EditorPrefs.GetBool(Key+"enabled",false);
            set=>EditorPrefs.SetBool(Key+"enabled",value);
        }
        public static string Repository {
            get=>EditorPrefs.GetString(Key+"repo",Environment.GetEnvironmentVariable("GPS_SLAM_ROOT") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),"论文","项目复现","GPS-SLAM"));
            set=>EditorPrefs.SetString(Key+"repo",value);
        }
        public static string Python {
            get=>EditorPrefs.GetString(Key+"python",Environment.GetEnvironmentVariable("GPS_SLAM_PYTHON") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","Python","Launcher","py.exe"));
            set=>EditorPrefs.SetString(Key+"python",value);
        }
        public static int Rate {
            get=>EditorPrefs.GetInt(Key+"rate",10);
            set=>EditorPrefs.SetInt(Key+"rate",value);
        }
        public static bool Balanced {
            get=>EditorPrefs.GetBool(Key+"balanced",false);
            set=>EditorPrefs.SetBool(Key+"balanced",value);
        }
        public static int VoxelBlocks {
            get=>LiveMapPipe.NormalizeVoxelBlocks(EditorPrefs.GetInt(Key+"voxelBlocks",LiveMapPipe.DefaultVoxelBlocks));
            set=>EditorPrefs.SetInt(Key+"voxelBlocks",LiveMapPipe.NormalizeVoxelBlocks(value));
        }
        public static string KeyframeRgb {
            get=>EditorPrefs.GetString(Key+"keyframeRgb",LiveMapPipe.DefaultKeyframeRgb);
            set=>EditorPrefs.SetString(Key+"keyframeRgb",value);
        }
        public static bool Short {
            get=>EditorPrefs.GetBool(Key+"short",false);
            set=>EditorPrefs.SetBool(Key+"short",value);
        }
        public static bool ShowProgress {
            get=>EditorPrefs.GetBool(Key+"hud",true);
            set=>EditorPrefs.SetBool(Key+"hud",value);
        }
        public static string Dataset=>Short?"office0_100":"office0_2000";
        public static string ConfigurationError(){
            if(!File.Exists(Python))return "请选择安装 NumPy 和 Pillow 的 Python 3.12 解释器或 py.exe。";
            string root=Repository;
            if(!File.Exists(Path.Combine(root,"studio","vr_replay.py")))return "请选择包含 studio/vr_replay.py 的 GPS-SLAM 实验分支目录。";
            if(!File.Exists(Path.Combine(root,"build","windows","slam_trainer.exe")))return "未找到训练器 build/windows/slam_trainer.exe。";
            if(!File.Exists(Path.Combine(root,"build","windows","render_ply.exe")))return "未找到离线验证程序 build/windows/render_ply.exe。";
            if(!Directory.Exists(Path.Combine(root,"..","03_示例数据",Dataset,"input")))return "缺少 Office0 RGB-D 样本目录。";
            return null;
        }

        public static LiveMapping Active {get; private set;}
        public string Status {get; private set;}="等待启动";
        public string Failure {get; private set;}
        public bool Done {get; private set;}
        public bool Paused=>pipe!=null && pipe.PauseRequested;
        public int Total {get; private set;}
        public int Applied {get; private set;}
        public int Tracked=>pipe?.Latest?.step??0;
        public int Captured=>pipe?.Latest?.captured??0;
        public int MapRevision=>viewer?viewer.LiveFrame:0;
        public string Session=>pipe?.Latest?.id??"";
        public bool CanPause=>pipe!=null && pipe.Latest?.state=="running" && Captured<Total && Failure==null;
        public void TogglePause(){if(CanPause)pipe.PauseRequested=!pipe.PauseRequested;}
        GaussianViewer viewer;
        Camera head;
        RoomNavigation nav;
        Transform originalSpawn,tempSpawn;
        bool oldAnchor,oldLimits,wasScene,hadSource,originalCamera;
        Color oldColor;
        CameraClearFlags oldClear;
        LiveMapPipe pipe;
        LiveMapPipe.Frame staging;
        TextMesh hud;
        double nextReport,nextHud,nextMemory;
        int lastDraw;
        bool shutdown;
        const string AutoKey="RoomXR.Office0.RunCheck";
        public static bool AutoCheck {
            get=>SessionState.GetBool(AutoKey,false);
            set=>SessionState.SetBool(AutoKey,value);
        }
        double deadline,finishAt;
        bool verify;
        // First camera is at identity in the tracker's own frame. Convert
        // down to up exactly once, level the room, leave XR head pitch live.
        internal static Matrix4x4 MapAlignment(Vector3 eye,float[] up){
            if(up==null || up.Length!=3)throw new InvalidDataException("首帧上方向缺失");
            Vector3 vertical=new Vector3(up[0],-up[1],up[2]);
            if(!(vertical.sqrMagnitude>.98f && vertical.sqrMagnitude<1.02f))throw new InvalidDataException("首帧上方向无效");
            Vector3 flat=Vector3.ProjectOnPlane(Vector3.forward,vertical);
            if(flat.sqrMagnitude<.0001f)flat=Vector3.ProjectOnPlane(Vector3.right,vertical);
            var tilt=Quaternion.Inverse(Quaternion.LookRotation(flat,vertical));
            return Matrix4x4.TRS(eye,tilt,new Vector3(1,-1,1));
        }
        internal void Initialize(GaussianViewer v,Camera camera,bool pico){
            Active=this;viewer=v;head=camera;nav=FindFirstObjectByType<RoomNavigation>();
            verify=AutoCheck;AutoCheck=false;
            Total=Short?100:2000;
            deadline=EditorApplication.timeSinceStartup+100+Total*2.0/Math.Max(5,Rate);
            EditorApplication.update+=Watch;
            AssemblyReloadEvents.beforeAssemblyReload+=Stop;
            EditorApplication.playModeStateChanged+=Play;
            try{
                if(!nav || nav.head!=camera)throw new InvalidOperationException("请打开带 XR Origin 的 Map 场景");
                wasScene=v.drawInSceneView;v.drawInSceneView=false;
                originalSpawn=nav.spawn;oldAnchor=nav.anchorAtSpawn;oldLimits=nav.useRoomLimits;
                tempSpawn=new GameObject("Office0 · Live origin"){hideFlags=HideFlags.DontSave}.transform;
                tempSpawn.SetPositionAndRotation(new Vector3(0,1.60f,0),Quaternion.Euler(28,0,0));
                nav.spawn=tempSpawn;nav.useRoomLimits=false;nav.anchorAtSpawn=true;
                oldColor=camera.backgroundColor;oldClear=camera.clearFlags;originalCamera=true;
                camera.clearFlags=CameraClearFlags.SolidColor;
                camera.backgroundColor=new Color(.025f,.043f,.068f);
                viewer.BeginLive(Matrix4x4.identity);hadSource=true;
                if(ShowProgress)CreateHud();
                string problem=ConfigurationError();
                if(problem!=null)throw new InvalidOperationException(problem);
                Status="准备启动 GPS-SLAM";
                Debug.Log($"LIVE_MAPVR start={Dataset} target={Rate} preset={(Balanced?"balanced":"quick")} pico={pico} check={verify} voxelBlocks={VoxelBlocks} keyframeRgb={KeyframeRgb}");
            }catch(Exception e){Fail(e.Message);}
        }
        void CreateHud(){
            var go=new GameObject("Office0 · map progress"){hideFlags=HideFlags.DontSave};
            go.transform.SetParent(head.transform,false);
            go.transform.localPosition=new Vector3(0,-.42f,1.45f);
            go.transform.localScale=Vector3.one*.0015f;
            hud=go.AddComponent<TextMesh>();
            hud.font=Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            hud.fontSize=44;hud.characterSize=3.1f;hud.anchor=TextAnchor.MiddleCenter;
            hud.alignment=TextAlignment.Center;
            hud.GetComponent<MeshRenderer>().sharedMaterial=hud.font.material;
            hud.color=new Color(.52f,1,.92f);hud.text="OFFICE 0    /    STARTING GPS-SLAM";
        }
        void Watch(){
            if(shutdown || !EditorApplication.isPlaying)return;
            double time=EditorApplication.timeSinceStartup;
            if(time>=nextMemory){
                nextMemory=time+.5;
                if(!PreviewMemory.Read(out var c,out var r) || !PreviewMemory.Enough(c,r,256UL<<20)){
                    Debug.LogWarning("LIVE_MAPVR safety=low_memory");
                    EditorApplication.ExitPlaymode();return;
                }
                if(pipe==null && Failure==null && hadSource){
                    // Co-located VR and SLAM require room for CUDA's initial allocations.
                    // Wait in the empty scene rather than launching and repeatedly failing.
                    if(c < (8704UL<<20)){
                        Status=$"等待建图内存，当前提交余量 {c>>20} MiB，释放至 8704 MiB 后自动开始";
                        if(hud)hud.text=$"OFFICE 0   /   WAITING FOR RAM    {c>>20} / 8704 MiB";
                        if(time>=nextReport){nextReport=time+5;Debug.Log($"LIVE_MAPVR waitingMiB={c>>20} startMiB=8704");}
                    }else{
                        try{
                            pipe=new LiveMapPipe(Python,Repository,Dataset,Rate,Balanced?"balanced":"quick",VoxelBlocks,KeyframeRgb);
                            Status="模拟相机预热，正在初始化 CUDA";
                            if(hud)hud.text="OFFICE 0   /   STARTING GPS-SLAM";
                        }catch(Exception e){Fail(e.Message);}
                    }
                }
            }
            if(verify && (time>deadline || (finishAt>0 && time>finishAt))){
                Debug.Log($"LIVE_MAPVR checkEnd={Done} displayed={MapRevision} drawn={lastDraw} applied={Applied}");
                EditorApplication.ExitPlaymode();
            }
        }
        void Play(PlayModeStateChange change){if(change==PlayModeStateChange.ExitingPlayMode)Stop();}
        void Fail(string message){
            Failure=message;Status="实时建图暂停 · "+message;
            Debug.LogWarning("LIVE_MAPVR error="+message.Replace('\n',' ').Replace('\r',' '));
            if(hud){hud.color=new Color(1,.6f,.2f);hud.text="OFFICE 0    /    CHECK UNITY LOG";}
            pipe?.Dispose();pipe=null;
            if(verify)finishAt=EditorApplication.timeSinceStartup+3;
        }
        void LateUpdate(){
            if(shutdown || pipe==null || !viewer || !viewer.IsLive)return;
            try{
                var keyboard=Keyboard.current;
                if(Application.isFocused && keyboard!=null && keyboard.pKey.wasPressedThisFrame)TogglePause();
                if(pipe.Error!=null)throw new InvalidOperationException(pipe.Error);
                if(pipe.Stalled && pipe.Latest?.state!="done")throw new TimeoutException("超过 20 秒未收到建图响应，请检查训练器");
                if(staging==null){
                    staging=pipe.Take();
                    if(staging!=null){
                        if(Applied==0)viewer.SetLiveAlignment(MapAlignment(tempSpawn.position,staging.report.up));
                        viewer.StageLive(staging);
                    }
                }
                if(staging!=null && viewer.PumpLive(staging,head)){
                    Applied++;
                    var r=staging.report;
                    Debug.Log($"LIVE_MAPVR apply={r.mapped} total={Total} count={r.count} updates={r.updates} decodedMs={staging.decodeMs:F1} selected={viewer.LastPoint?.MapFrame??0}");
                    pipe.Recycle(staging.packet);staging=null;
                }
                if(lastDraw!=viewer.LiveDrawnFrame){
                    lastDraw=viewer.LiveDrawnFrame;
                    if(lastDraw==Total || lastDraw<=13)Debug.Log($"LIVE_MAPVR drawn={lastDraw} visible={viewer.VisibleCount}");
                }
                var t=pipe.Latest;
                if(t==null)return;
                double now=EditorApplication.timeSinceStartup;
                if(!Done && t.state=="done" && viewer.LiveFrame==Total){
                    Done=true;finishAt=now+8;
                    Debug.Log($"LIVE_MAPVR done={Total} tracked={t.step} produced={t.updates} applied={Applied} id={t.id}");
                }
                if(now>=nextReport && !Done){
                    nextReport=now+3;
                    Debug.Log($"LIVE_MAPVR captured={t.captured} tracked={t.step} mapped={t.mapped} shown={MapRevision} drawn={lastDraw} total={Total} fps={t.fps:F1} paused={t.paused}");
                }
                if(now>=nextHud){
                    nextHud=now+.33;
                    string phase=Done?"完成，可继续探索":t.paused?"暂停输入":t.step==Total?"校验结果":"建图中";
                    Status=$"{phase}   采集 {t.captured} / {Total}   跟踪 {t.step}   已显示 {MapRevision}   {t.fps:0.0} FPS";
                    if(hud){
                        string label=Done?"COMPLETE":t.paused?"PAUSED":t.step==Total?"SAVING":MapRevision==0?"BUILDING":"LIVE";
                        hud.text=$"OFFICE 0   /   {label}      RGB-D  {t.step} / {Total}      MAP  {MapRevision}";
                    }
                }
            }catch(Exception e){Fail(e.Message);}
        }
        void OnDisable()=>Stop();
        void Stop(){
            if(shutdown)return;
            shutdown=true;
            EditorApplication.update-=Watch;
            AssemblyReloadEvents.beforeAssemblyReload-=Stop;
            EditorApplication.playModeStateChanged-=Play;
            pipe?.Dispose();pipe=null;staging=null;
            if(hadSource && viewer){viewer.EndLive();viewer.drawInSceneView=wasScene;}
            if(nav && tempSpawn){nav.spawn=originalSpawn;nav.useRoomLimits=oldLimits;nav.anchorAtSpawn=oldAnchor;}
            if(head && originalCamera){head.backgroundColor=oldColor;head.clearFlags=oldClear;}
            if(tempSpawn)Destroy(tempSpawn.gameObject);
            if(hud)Destroy(hud.gameObject);
            if(Active==this)Active=null;
        }
    }
}
#endif
