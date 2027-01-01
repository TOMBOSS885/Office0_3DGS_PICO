#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using RoomXR;
using UnityEditor;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Management;
using Object=UnityEngine.Object;

[InitializeOnLoad]
internal static class PreviewMonitor
{
    const string Key="RoomXR.StreamLog.";
    const string Session=Key+"Active", Last=Key+"Latest";
    const string ToggleMenu="3DGS/串流日志/播放时自动打开命令行";
    const string LoaderName="Unity.XR.PICO.LivePreview.PXR_PTLoader";
    static string Setting=>Key+Application.dataPath;
    static string Root=>Path.GetDirectoryName(Application.dataPath);
    static string Folder=>Path.Combine(Root,"Logs","LiveSessions");
    public static bool AutoOpen {
        get=>EditorPrefs.GetBool(Setting,true);
        set=>EditorPrefs.SetBool(Setting,value);
    }

    static readonly Dictionary<string,string> previous=new Dictionary<string,string>();
    static readonly UTF8Encoding utf8=new UTF8Encoding(false);
    static string path;
    static double next,repeat,showUntil,tryShow,flushAt;
    static StreamWriter output;
    static GaussianViewer viewer;
    static RoomNavigation navigation;
    static Camera camera;
    static UsbGazeSource eyes;
    static bool attached,haveHost;
    static string lastFps;
    static int selections,lastTurnFrames;
    static int sampledFrame;
    static double sampledAt;
    static double lastDegrees;

    static PreviewMonitor(){
        if(Application.isBatchMode || AssetDatabase.IsAssetImportWorkerProcess())return;
        EditorApplication.playModeStateChanged+=Play;
        EditorApplication.quitting+=Finish;
        AssemblyReloadEvents.beforeAssemblyReload+=Detach;
        // A normal Play transition reloads the domain. The external process
        // belongs to the session, not to an individual Mono domain.
        if(SessionState.GetString(Session,"").Length>0)Attach();
    }
    [MenuItem(ToggleMenu)] static void Toggle()=>AutoOpen=!AutoOpen;
    [MenuItem(ToggleMenu,true)] static bool Check(){
        Menu.SetChecked(ToggleMenu,AutoOpen);
        return !EditorApplication.isPlayingOrWillChangePlaymode;
    }
    [MenuItem("3DGS/串流日志/查看日志文件夹")]
    public static void ShowFolder(){
        string file=SessionState.GetString(Last,"");
        if(File.Exists(Path.ChangeExtension(file,"log")))file=Path.ChangeExtension(file,"log");
        if(File.Exists(file))EditorUtility.RevealInFinder(file);
        else if(Directory.Exists(Folder))EditorUtility.RevealInFinder(Folder);
        else Debug.Log("首次串流后可查看本地日志。");
    }
    static void Play(PlayModeStateChange state){
        if(state==PlayModeStateChange.ExitingEditMode){
            Finish();
            var v=Object.FindFirstObjectByType<GaussianViewer>();
            var xr=UnityEditor.XR.Management.XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Standalone);
            bool stream=LiveGaussianSource.Selected(v) && !UsbGazeCheck.Requested;
            bool pico=!DesktopStreamPreview.Requested && xr && xr.InitManagerOnStart && xr.Manager && xr.Manager.activeLoaders.ExistsLoader(LoaderName);
            if(!v || v.mobilePass || (!pico && !stream && !StaticGaussianSource.Selected(v)))return;
            SessionState.SetBool(Key+"Desktop",!pico);
            try{
                Directory.CreateDirectory(Folder);
                using var process=System.Diagnostics.Process.GetCurrentProcess();
                string name=DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+"-"+process.Id;
                string file=Path.Combine(Folder,name+".host");
                File.WriteAllText(file,"",utf8);
                SessionState.SetString(Session,file);
                SessionState.SetString(Last,file);
                Attach();
                var map = stream ? v.GetComponent<LiveGaussianSource>() : null;
                string source = !stream ? (UsbGazeCheck.Requested?"眼动诊断":"静态 PLY") : map.ModeName;
                Write("INFO","[模式] "+source+"   /   "+(pico?"PICO 串流":"电脑预览"));
                Write("INFO","[启动] Unity "+Application.unityVersion+"   "+SystemInfo.graphicsDeviceType+"   "+SystemInfo.graphicsDeviceName);
                if(pico)Write("INFO","[请求] "+(UsbGazeCheck.Requested?"标靶诊断":UsbGazeSource.Enabled?"USB 眼动 + 手柄":"原版输入 + 手柄")+"   等待 PICO Live Preview");
                if(stream){
                    var input=v.GetComponent<LiveGaussianSource>();
                    Write("INFO",$"[高斯] 接收上限 {input.maxPoints:N0}   等待首版地图");
                    if(input.showRgbd)Write("INFO","[原始画面] "+(input.source==LiveGaussianSource.Source.Office0?"Office0 建图输入":"等待设备视频"));
                }else if(!UsbGazeCheck.Requested){
                    if(!v.cloud)Write("WAIT","[静态模型] 未加载模型，请检查点数上限和 PLY");
                    else Write("INFO",$"[静态模型] {v.cloud.name}   {v.cloud.Count:N0} 个高斯   SH {v.cloud.Degree} 阶");
                }
                if(AutoOpen){
                    OpenConsole(file,!pico);
                    SessionState.SetBool(Key+"Show",true);
                }
                Debug.Log("LIVE_LOG "+file);
            }catch(Exception e){
                Write("WAIT","[日志] 无法打开独立窗口，请检查系统 PowerShell 和工程 Tools 目录");
                Debug.LogWarning("串流日志未能启动，原有串流继续。"+e.Message);
            }
        }else if(state==PlayModeStateChange.EnteredPlayMode && attached){
            next=0;
            repeat=0;
            showUntil=SessionState.GetBool(Key+"Show",false)?EditorApplication.timeSinceStartup+15:0;
            tryShow=0;
            SessionState.EraseBool(Key+"Show");
            EditorApplication.update-=CheckTransition;
            EditorApplication.update-=Sample;
            EditorApplication.update+=Sample;
        }else if(state==PlayModeStateChange.EnteredEditMode)Finish();
    }
    static bool ExistsLoader(this IReadOnlyList<XRLoader> list,string name){
        if(list==null)return false;
        foreach(var item in list)if(item && item.GetType().FullName==name)return true;
        return false;
    }
    static void Attach(){
        if(attached)return;
        path=SessionState.GetString(Session,"");
        if(string.IsNullOrEmpty(path))return;
        previous.Clear();
        lastTurnFrames=0;lastDegrees=0;selections=0;lastFps=null;haveHost=false;sampledAt=0;
        attached=true;
        Application.logMessageReceived+=Log;
        if(EditorApplication.isPlaying)EditorApplication.update+=Sample;
        EditorApplication.update+=CheckTransition;
    }
    // Cancelling EnterPlaymode in an ExitingEditMode callback (for example
    // due to insufficient commit headroom) need not produce EnteredEditMode.
    static void CheckTransition(){
        if(!attached || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPlaying)return;
        if(SessionState.GetBool(Key+"Show",false)){
            if(tryShow==0)tryShow=EditorApplication.timeSinceStartup+6;
            if(!ShowConsole() && EditorApplication.timeSinceStartup<tryShow)return;
        }
        Write("WAIT","[启动取消] 未进入播放，请查看 Unity Console 中的启动提示");
        PreviewCheck.CancelPending();
        UsbGazeCheck.CancelPending();
        DesktopStreamPreview.Cancel();
        Finish();
    }
    static void Detach(){
        Application.logMessageReceived-=Log;
        EditorApplication.update-=CheckTransition;
        EditorApplication.update-=Sample;
        viewer=null;navigation=null;camera=null;eyes=null;
        try{output?.Dispose();}catch(IOException){}
        output=null;
        path=null;attached=false;tryShow=showUntil=0;
    }
    static void Finish(){
        if(!attached)return;
        Write("END","串流已结束   本轮确认 "+selections+" 次");
        SessionState.EraseString(Session);
        SessionState.EraseBool(Key+"Show");
        Detach();
    }
    static void Write(string kind,string body){
        if(string.IsNullOrEmpty(path))return;
        try{
            output??=new StreamWriter(new FileStream(path,FileMode.Append,FileAccess.Write,FileShare.Read),utf8);
            output.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff")+" "+kind+" "+body);
            if(!EditorApplication.isPlaying || kind=="END")output.Flush();
        }catch(Exception){
            // One disk failure cannot be allowed to break the render loop.
            path=null;
            Debug.LogWarning("写入串流日志失败，请检查 Logs/LiveSessions 的可写空间。");
        }
    }
    static void State(string name,string text,bool ok=true,bool repeatNow=false){
        string key=(ok?"OK":"WAIT")+text;
        if(!repeatNow && previous.TryGetValue(name,out var old) && old==key)return;
        previous[name]=key;
        Write(ok?"OK":"WAIT","["+name+"] "+text);
    }
    static string Device(XRNode node,out bool tracked){
        var device=InputDevices.GetDeviceAtXRNode(node);
        tracked=false;
        if(!device.isValid)return "未连接";
        if(node!=XRNode.Head && ((device.characteristics&InputDeviceCharacteristics.Controller)==0 ||
            (device.characteristics&InputDeviceCharacteristics.HandTracking)!=0))return "非手柄输入";
        if(!device.TryGetFeatureValue(CommonUsages.isTracked,out tracked))return "已连接，跟踪未知";
        return tracked?"跟踪中":"已连接，未跟踪";
    }
    static void Sample(){
        double now=EditorApplication.timeSinceStartup;
        if(!attached || !EditorApplication.isPlaying)return;
        if(now>=flushAt){
            flushAt=now+.25;
            try{output?.Flush();}catch(IOException){Detach();return;}
        }
        if(showUntil>0 && now>=tryShow){
            tryShow=now+.25;
            if(ShowConsole())showUntil=0;
            else if(now>showUntil){
                showUntil=0;
                Write("WAIT","[日志] 系统未提供独立的控制台窗口，可从 Inspector 查看日志文件");
            }
        }
        if(now<next)return;
        next=now+1;
        bool periodic=now>=repeat;
        if(periodic)repeat=now+10;
        if(!viewer)viewer=Object.FindFirstObjectByType<GaussianViewer>();
        if(!navigation)navigation=Object.FindFirstObjectByType<RoomNavigation>();
        if(!camera)camera=Camera.main;
        if(viewer && !UsbGazeCheck.Requested){
            var live=LiveGaussianSource.Selected(viewer)?viewer.GetComponent<LiveGaussianSource>():null;
            int limit=live?live.maxPoints:StaticGaussianSource.LimitFor(viewer);
            int n=viewer.cloud?viewer.cloud.Count:0;
            if(!live && viewer.TryGetComponent<StaticGaussianSource>(out var file) && file.model){
                n=file.model.Count;
                State("静态模型",$"{file.model.name}   SH {file.model.Degree} 阶",n<=limit,periodic);
            }
            State("高斯",$"总数 {n:N0} / 上限 {limit:N0}   可见 {viewer.VisibleCount:N0}",n>0 && n<=limit,periodic);
            if(live)State("地图状态",live.StreamSummary, true,periodic);
        }
        if(periodic && PreviewMemory.Read(out var commit,out var ram))
            Write(PreviewMemory.Enough(commit,ram,512UL<<20)?"INFO":"WAIT",$"[内存] 剩余提交 {commit>>20} MiB   可用 RAM {ram>>20} MiB");
        if(SessionState.GetBool(Key+"Desktop",false)){
            State("输入焦点",Application.isFocused?"Game 接收输入":"窗口在后台，点回 Game 继续移动",Application.isFocused);
            if(sampledAt>0 && now>sampledAt){
                double fps=(Time.frameCount-sampledFrame)/(now-sampledAt);
                bool visible=viewer && viewer.VisibleCount>0;
                bool active = !EditorApplication.isPaused && fps>0 && visible;
                State("电脑渲染",$"{fps:F1} FPS   "+(EditorApplication.isPaused?"Unity 已暂停":fps<=0?"没有新帧":visible?"画面可见":"等待可见高斯"),active,periodic);
            }
            sampledFrame=Time.frameCount;sampledAt=now;
            return;
        }
        var loader=XRGeneralSettings.Instance?.Manager?.activeLoader;
        bool loaded=loader && loader.GetType().FullName==LoaderName;
        bool display=loaded && loader.GetLoadedSubsystem<XRDisplaySubsystem>()?.running==true;
        bool input=loaded && loader.GetLoadedSubsystem<XRInputSubsystem>()?.running==true;
        bool stereo=display && camera && camera.stereoEnabled && XRSettings.eyeTextureWidth>0;
        State("XR",!loaded?"Live Preview 未启动，请检查 PDC 和 PC 端 XR 加载器":
            $"Live Preview   显示 {(display?"运行":"等待")}   输入 {(input?"运行":"等待")}   "+
            (stereo?$"双目 {XRSettings.eyeTextureWidth} x {XRSettings.eyeTextureHeight}":"等待双目"),stereo && input,periodic);
        bool focused=Application.isFocused && !EditorApplication.isPaused;
        State("输入焦点",focused?"Game 接收输入":"已暂停或失焦，请点回 Game 窗口",focused);
        string h=Device(XRNode.Head,out bool head);
        string l=Device(XRNode.LeftHand,out bool left);
        string r=Device(XRNode.RightHand,out bool right);
        var pointer=camera?camera.GetComponent<PreviewPointing>():null;
        if(pointer && pointer.ExperimentStatus is string experiment)
            State("实验记录",experiment,!pointer.ExperimentWarning,periodic);
        else if(previous.ContainsKey("实验记录"))
            State("实验记录","已停止");
        bool hands=pointer && pointer.UsingHands;
        State("跟踪",$"头显 {h}   左手柄 {l}   右手柄 {r}",head && (hands || left || right),periodic);
        if(pointer && viewer && viewer.pointInteraction)
            State("手势",pointer.GestureStatus,hands || left || right || !PreviewPointing.GestureFallback,periodic);
        if(navigation){
            State("右摇杆",navigation.TurnDescription);
            if(navigation.TurnFrames!=lastTurnFrames){
                int frames=navigation.TurnFrames-lastTurnFrames;
                double degrees=navigation.TurnTravel-lastDegrees;
                if(frames>0)Write("EVENT",$"[转向] 右摇杆实际驱动 {frames} 帧   累计转过 {degrees:0.0}°");
                lastTurnFrames=navigation.TurnFrames;
                lastDegrees=navigation.TurnTravel;
            }
        }
        if(!eyes && camera)eyes=camera.GetComponent<UsbGazeSource>();
        bool usb=UsbGazeSource.Enabled || UsbGazeCheck.Requested;
        if(eyes){
            string status=eyes.ConnectionStatus;
            State("USB 眼动",status,eyes.HasFreshGaze,periodic);
        }else if(usb){
            string reason=viewer && (!viewer.preferEyeGaze || viewer.eyeSource)
                ?"请勾选 Prefer Eye Gaze 并清空 Eye Source":"等待接收组件，请检查头显服务和 Unity Android SDK";
            State("USB 眼动",reason,false,periodic);
        }else State("USB 眼动","原版模式，未订阅");
        if(viewer && viewer.cloud && !UsbGazeCheck.Requested){
            bool dynamic=viewer.lodActive;
            string mode=dynamic?$"动态 LOD  半角 {viewer.focusDegrees:0.#}°  自适应 {(viewer.adaptiveLod?"开":"关")}":
                viewer.fastPreview?"固定采样":viewer.previewPass?"全量绘制":"等待模型进入串流";
            State("3DGS",$"{viewer.cloud.Count:N0} 个高斯   {mode}   Opacity {viewer.previewOpacity:0.###}",viewer.previewPass,periodic);
            State("交互",!viewer.pointInteraction?"选点已关闭":viewer.usesEyeGaze?"眼动 + 射线":
                viewer.allowHeadPointer && !viewer.requireTrackedEyes?"头向 + 射线":"等待眼动，射线可独立使用",
                viewer.pointInteraction && (viewer.usesEyeGaze || !viewer.requireTrackedEyes),periodic);
            bool sink=viewer.pointReceiver && viewer.pointReceiver.isActiveAndEnabled && viewer.pointReceiver is IScenePointSink;
            State("发送接口",sink?"已绑定本地接收组件，外部服务状态未知":viewer.pointReceiver?"接收组件未启用或类型不符":"未绑定接收组件，默认仅本地选点",!viewer.pointReceiver||sink);
        }else if(!UsbGazeCheck.Requested)State("3DGS",LiveGaussianSource.Selected(viewer)?"等待地图首版":"没有可用模型",false);
    }

    // Only the project's known status messages are forwarded. Do not copy
    // the editor log, scene positions, raw gaze or system logcat to disk.
    static string Value(string line,string key)=>MapMonitorLines.Value(line,key);
    static void Log(string line,string trace,LogType type){
        if(string.IsNullOrEmpty(line)||line.Contains("\n")||line.Contains("\r"))return;
        if(line.StartsWith("静态模型有",StringComparison.Ordinal) || line.StartsWith("静态加载上限",StringComparison.Ordinal)){
            Write("WAIT","[静态模型] "+line);return;
        }
        if(line.StartsWith("3DGS 内存余量较低",StringComparison.Ordinal) || line.StartsWith("无法读取 Windows 内存",StringComparison.Ordinal)){
            Write("WAIT","[内存] "+line);return;
        }
        if(type==LogType.Exception || type==LogType.Error){
            State("Unity","检测到错误，请在 Unity Console 中查看详情",false);
            return;
        }
        if(!line.StartsWith("LIVE_",StringComparison.Ordinal) || line.Length>480)return;
        if(line.StartsWith("LIVE_TX ") || line.StartsWith("LIVE_RX ") || line.StartsWith("LIVE_VIDEO ")){
            var update=MapMonitorLines.Format(line);
            if(update.text!=null)Write(update.level,update.text);
        }else if(line.StartsWith("LIVE_DESKTOP ")){
            string duration=Value(line,"limitSeconds");
            Write("INFO","[试播] 仅电脑   "+(duration=="0"?"手动停止":"自动结束 "+duration+" 秒")+"   XR="+Value(line,"xrLoader"));
        }else if(line.StartsWith("LIVE_MEMORY ")){
            Write("INFO",$"[内存] 请求回收空闲导入进程   提交余量 {Value(line,"before")} → {Value(line,"after")} MiB   已恢复配置 {Value(line,"workersRestored")}");
        }else if(line.StartsWith("LIVE_XR ")){
            lastFps=Value(line,"fps");
            haveHost=Value(line,"stereo")=="True" && Value(line,"twoEyeViews")=="True";
            if(!haveHost)Write("WAIT","[主机] 双目尚未建立或已停止");
        }else if(line.StartsWith("LIVE_RENDER ") && haveHost){
            Write("PERF",$"[主机渲染] {lastFps} FPS   P95 {Value(line,"p95")} ms   超过 21 ms {Value(line,"late")}   目标 {Value(line,"gate")} Hz");
        }else if(line.StartsWith("LIVE_USB ")){
            Write("INFO",$"[眼动数据] {Value(line,"state")}   有效 {Value(line,"valid")} / {Value(line,"packets")}   未跟踪 {Value(line,"untracked")}   异常方向 {Value(line,"badDirection")}");
        }else if(line.StartsWith("LIVE_LOD focus=")){
            Write("INFO",$"[细节] {(Value(line,"focus")=="eyes"?"注视中心":"头部前向")}   中心 {Value(line,"core")} / 可见 {Value(line,"visible")}   外围压力 {Value(line,"load")}");
        }else if(line.StartsWith("LIVE_POINTER ")){
            bool ready=Value(line,"ready")=="True";
            State("表面索引",ready?"已就绪":"正在建立，暂不能确认",ready);
        }else if(line.StartsWith("LIVE_BUTTON ")){
            string buttons="";
            foreach(string k in new[]{"LT","RT","B","Y","space","clear"})if(Value(line,k)=="True")buttons+=k+" ";
            Write("EVENT","[按键] "+buttons+(Value(line,"ready")=="True"?"":"   正在准备表面索引"));
        }else if(line.StartsWith("LIVE_EXPERIMENT ")){
            Write(type==LogType.Warning?"WAIT":"EVENT","[实验] "+line.Substring(16));
        }else if(line.StartsWith("LIVE_GESTURE action=")){
            string action=Value(line,"action");
            string label=action switch {
                "LeftPinch"=>"左手捏合中","RightPinch"=>"右手捏合中","Cancel"=>"手势已取消",
                "Ray"=>"右手捏合，尝试选射线","Gaze"=>"左手捏合，尝试选圆圈",
                "Clear"=>"双手清除","Forward"=>"前进","Back"=>"后退",_=>action
            };
            Write("EVENT","[手势] "+label);
        }else if(line.StartsWith("LIVE_POINT source=")){
            selections++;
            Write("EVENT","[选中] "+Value(line,"source")+(Value(line,"gesture")=="True"?"（手势）":"")+"   第 "+selections+" 次   所属地图帧 "+Value(line,"mapFrame"));
        }else if(line=="LIVE_POINT cleared")Write("EVENT","[选点] 已清除");
        else if(line.StartsWith("LIVE_POINT skipped="))Write("WAIT",line.Contains("no-surface")?"[选点] 射线未命中表面":"[选点] 注视无效、刚恢复或未命中表面");
        else if(line.StartsWith("LIVE_CHECK "))Write("INFO","[限时检查] "+line.Substring(11));
    }

    // Start hidden through the Play transition. Some console hosts activate
    // after their own initialization even with SW_SHOWNOACTIVATE. Once the
    // monitor sets its session-specific title, show only that window and
    // never request keyboard focus or disable the XR input interlock.
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern IntPtr FindWindowW(string className,string title);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int w,int h,uint flags);
    static bool ShowConsole(){
        if(string.IsNullOrEmpty(path))return true;
        string title="PICO  |  3DGS Live  |  "+Path.GetFileNameWithoutExtension(path);
        IntPtr window=FindWindowW("ConsoleWindowClass",title);
        const uint NoSize=1,NoMove=2,NoActivate=16,Show=64,Async=0x4000;
        if(window==IntPtr.Zero || !SetWindowPos(window,IntPtr.Zero,0,0,0,0,NoSize|NoMove|NoActivate|Show|Async))return false;
        Write("INFO","[日志] 已请求显示独立命令行");
        return true;
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Startup {
        internal int cb;
        internal IntPtr reserved,desktop,title;
        internal int x,y,width,height,columns,rows,attributes,flags;
        internal short show,cbReserved;
        internal IntPtr reserved2,stdin,stdout,stderr;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessHandles { internal IntPtr process,thread; internal int pid,tid; }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CreateProcessW(string exe,StringBuilder args,IntPtr processAttrs,IntPtr threadAttrs,bool inherit,
        int flags,IntPtr environment,string cwd,ref Startup si,out ProcessHandles handles);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    static void OpenConsole(string file,bool desktop){
        string script=Path.Combine(Root,"Tools","LivePreview","PicoMonitor.ps1");
        string exe=Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe");
        if(!File.Exists(script)||!File.Exists(exe))throw new FileNotFoundException("找不到 PicoMonitor.ps1 或 Windows PowerShell。");
        using var current=System.Diagnostics.Process.GetCurrentProcess();
        var args=new StringBuilder($"\"{exe}\" -NoLogo -NoProfile -NonInteractive -File \"{script}\" -SessionLog \"{file}\" -Adb \"{UsbGazeSource.AdbPath}\" -EditorId {current.Id}");
        if(desktop)args.Append(" -MapOnly");
        var si=new Startup{cb=Marshal.SizeOf<Startup>(),flags=1,show=0}; // STARTF_USESHOWWINDOW, SW_HIDE
        if(!CreateProcessW(exe,args,IntPtr.Zero,IntPtr.Zero,false,0x10,IntPtr.Zero,Root,ref si,out var handles))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        CloseHandle(handles.thread);CloseHandle(handles.process);
    }
}
#endif
