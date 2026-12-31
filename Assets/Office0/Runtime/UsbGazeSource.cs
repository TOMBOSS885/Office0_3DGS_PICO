#if UNITY_EDITOR_WIN
using System;
using System.IO;
using UnityEngine;
using UnityEditor;

namespace RoomXR
{
    // Per-user choice, never written to the scene and never enabled for
    // another user by pulling the Git branch.
    public sealed class UsbGazeSource : MonoBehaviour, IPreviewEyeSource
    {
        static string Key=>"RoomXR.UsbEyes."+Application.dataPath;
        public static bool Enabled {
            get=>EditorPrefs.GetBool(Key,false);
            set=>EditorPrefs.SetBool(Key,value);
        }
        public static string AdbPath=>Path.Combine(EditorApplication.applicationContentsPath,
            "PlaybackEngines","AndroidPlayer","SDK","platform-tools","adb.exe");
        UsbGazeClient client;
        public bool HasFreshGaze=>client!=null && client.Read().state==UsbGazeClient.Link.Live;
        public string ConnectionStatus=>HasFreshGaze?"正在接收有效视线":Status;
        public string Status {
            get{
                if(client==null)return "未连接";
                var s=client.Read();
                switch(s.state){
                    case UsbGazeClient.Link.NoUsb:return "等待一台已授权的 USB 头显";
                    case UsbGazeClient.Link.NoService:return "等待头显启动 PicoFacialBridge 的仅 USB 模式";
                    case UsbGazeClient.Link.Waiting:return "已连接，等待新视线";
                    case UsbGazeClient.Link.Disabled:return "请在头显中打开独立原生视线";
                    case UsbGazeClient.Link.Invalid:return "已连接，当前视线无效，请检查佩戴。B / Y 暂停";
                    case UsbGazeClient.Link.Stale:return "视线已过期，B / Y 暂停";
                    case UsbGazeClient.Link.Live:return $"有效眼动 · 本机收到 {s.valid:N0} 个有效样本";
                    default:return "正在连接";
                }
            }
        }
        internal string Summary {
            get{
                if(client==null)return "state=Off";
                var s=client.Read();
                return $"state={s.state} packets={s.received} valid={s.valid} untracked={s.untracked} badDirection={s.invalidDirection}";
            }
        }
        void OnEnable(){
            if(!Application.isPlaying)return;
            try{
                client=new UsbGazeClient(AdbPath);
                AssemblyReloadEvents.beforeAssemblyReload+=Stop;
                EditorApplication.playModeStateChanged+=State;
            }catch(Exception e){Debug.LogError("USB 眼动初始化失败，仍可使用扳机。"+e.Message);}
        }
        void State(PlayModeStateChange state){if(state==PlayModeStateChange.ExitingPlayMode)Stop();}
        void OnDisable()=>Stop();
        void Stop(){
            EditorApplication.playModeStateChanged-=State;
            AssemblyReloadEvents.beforeAssemblyReload-=Stop;
            client?.Dispose();
            client=null;
        }
        internal long SourceNs { get; private set; }
        public bool TryGetEyeDirection(out Vector3 cameraLocalDirection){
            SourceNs=0;
            cameraLocalDirection=default;
            if(client==null || !Application.isFocused)return false;
            var sample=client.Read();
            if(sample.state!=UsbGazeClient.Link.Live)return false;
            SourceNs=sample.sourceNs;
            cameraLocalDirection=new Vector3(sample.x,sample.y,sample.z);
            return true;
        }
    }
}
#endif
