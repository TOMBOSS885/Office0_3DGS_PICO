#if UNITY_EDITOR_WIN
using System;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEngine;

namespace RoomXR
{
    // Windows commit headroom is reported for diagnostics. Low headroom warns,
    // while actual allocation and protocol limits remain the final boundary.
    public static class PreviewMemory
    {
        const ulong GiB=1UL<<30;
        [StructLayout(LayoutKind.Sequential)]
        struct PerformanceInfo
        {
            public uint Size;
            public UIntPtr Committed,Limit,Peak,Physical,Available,Cache,Kernel,Paged,NonPaged,PageSize;
            public uint Handles,Processes,Threads;
        }

        [DllImport("psapi.dll", SetLastError=true)]
        static extern bool GetPerformanceInfo(out PerformanceInfo info,uint size);
        static readonly uint InfoSize=(uint)Marshal.SizeOf<PerformanceInfo>();
        static double nextCheck;
        static bool low;
        static bool stopping;
        public static bool Read(out ulong commit,out ulong ram)=>Read(out commit,out ram,out _,out _);
        public static bool Read(out ulong commit,out ulong ram,out ulong usedCommit,out ulong usedRam){
            commit=ram=usedCommit=usedRam=0;
            if(!GetPerformanceInfo(out var info,InfoSize))return false;
            ulong limit=info.Limit.ToUInt64(),used=info.Committed.ToUInt64(),page=info.PageSize.ToUInt64();
            if(page==0||limit==0)return false;
            commit=(limit>used?limit-used:0)*page;
            ram=info.Available.ToUInt64()*page;
            usedCommit=used*page;
            usedRam=info.Physical.ToUInt64()*page-ram;
            return true;
        }

        public static bool Enough(ulong commit,ulong ram,ulong extra){
            return PreviewPolicy.Enough(commit,ram,extra);
        }

        public static bool CanStartMapping(out ulong commit, out ulong ram)
        {
            if(!Read(out commit,out ram)){
                Debug.LogWarning("无法读取 Windows 内存状态，继续运行并由系统处理实际分配失败。");
                return true;
            }
            if(commit < 10*GiB || ram < 6*GiB)
                Debug.LogWarning($"3DGS 内存余量较低，继续运行。提交 {commit/(double)GiB:F1} GiB，RAM {ram/(double)GiB:F1} GiB，建议至少 10 / 6 GiB。");
            return true;
        }

        internal static void RetireIdleWorkers()
        {
            if (EditorApplication.isUpdating || EditorApplication.isCompiling ||
                EditorApplication.isPlaying || !Read(out var before, out _)) return;
            int desired = AssetDatabase.DesiredWorkerCount;
            try
            {
                AssetDatabase.DesiredWorkerCount = 0;
                if (AssetDatabase.DesiredWorkerCount == 0) AssetDatabase.ForceToDesiredWorkerCount();
            }
            catch (Exception e) { Debug.LogWarning("未能回收空闲导入进程，继续检查内存。" + e.Message); }
            finally { AssetDatabase.DesiredWorkerCount = desired; }
            if (Read(out var after, out _))
                Debug.Log($"LIVE_MEMORY before={before>>20} after={after>>20} workersRestored={AssetDatabase.DesiredWorkerCount==desired}");
        }

        public static bool Check(string phase,long extraBytes=0){
            if(!Read(out ulong commit,out ulong ram)){
                Debug.LogWarning($"无法读取 Windows 内存状态，继续{phase}。");
                return true;
            }
            if(Enough(commit,ram,(ulong)Math.Max(0,extraBytes)))return true;
            Debug.LogWarning($"3DGS 内存余量较低，继续{phase}。提交 {commit/(double)GiB:F1} GiB，RAM {ram/(double)GiB:F1} GiB。");
            return true;
        }

        [InitializeOnLoadMethod]
        static void Register(){
            if(AssetDatabase.IsAssetImportWorkerProcess()||Application.isBatchMode)return;
            EditorApplication.playModeStateChanged-=OnPlayState;
            EditorApplication.playModeStateChanged+=OnPlayState;
        }
        static void OnPlayState(PlayModeStateChange state){
            if(state==PlayModeStateChange.EnteredEditMode){stopping=false;return;}
            if(state!=PlayModeStateChange.ExitingEditMode)return;
            var viewer=UnityEngine.Object.FindFirstObjectByType<GaussianViewer>();
            bool live=LiveGaussianSource.Selected(viewer) && !UsbGazeCheck.Requested;
            if(!viewer)return;
            if(!live && !StaticGaussianSource.Selected(viewer) && !UsbGazeCheck.Requested){
                Debug.LogWarning("请勾选一个地图输入组件。");
                EditorApplication.isPlaying=false;
                return;
            }
            if(!live && !UsbGazeCheck.Requested){
                if(!StaticGaussianSource.CheckPlayLimit(viewer,out var reason)){
                    Debug.LogWarning(reason+"本次播放已取消。",viewer);
                    EditorApplication.isPlaying=false;
                    return;
                }
                // Undo can restore the limit before the next ExecuteAlways update.
                // The normal memory gate must see the model that will enter Play.
                if(!viewer.mobilePass && viewer.TryGetComponent<StaticGaussianSource>(out var source) &&
                    source.model && !viewer.cloud)source.ApplySettings();
            }
            if(!viewer.cloud && !live)return;
            long bytes=live?1L<<29:(long)viewer.cloud.Count*(viewer.cloud.Words*4+16);
            viewer.ReleaseEditView();
            // Before a large preview, let Unity retire idle import workers
            // if headroom is close to the existing Play gate. Never kill a
            // process, run this inside XR frames or change saved settings.
            bool training = live && viewer.GetComponent<LiveGaussianSource>().UsesLocalTrainer;
            if ((training && !CanStartMapping(out _, out _)) ||
                ((live || viewer.cloud.Count>=500000) && Read(out var before,out var free) &&
                 !Enough(before,free,(ulong)(2*bytes)+GiB+(GiB>>1))))
                RetireIdleWorkers();
            if(Read(out var commit,out var ram) && !Enough(commit,ram,(ulong)(2*bytes)+GiB)){
                // Reclaim unused editor assets before keeping the same Play
                // safety margin. Never force a collection during XR frames.
                EditorUtility.UnloadUnusedAssetsImmediate();
            }
            CanStartMapping(out _, out _);
            Check("播放",2*bytes+(long)GiB);
        }

        public static bool CanRender(GaussianViewer viewer){
            if(stopping)return false;
            double now=EditorApplication.timeSinceStartup;
            if(now>=nextCheck){
                nextCheck=now+.5;
                low=!Check("渲染");
            }
            return true;
        }
    }
}
#endif
