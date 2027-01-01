#if UNITY_EDITOR_WIN
using System;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEditor;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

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
        static long nextWarning;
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

        // The Inspector reads the recommendation without emitting a warning on
        // every repaint. Sampling is independent of permission to launch.
        public static bool MappingRecommended(ulong commit, ulong ram) =>
            PreviewPolicy.MappingRecommended(commit,ram);

        static void Warn(string message)
        {
            // Both the GSP thread and the Unity thread may report pressure.
            long now = Stopwatch.GetTimestamp(), previous = Interlocked.Read(ref nextWarning);
            if (now >= previous &&
                Interlocked.CompareExchange(ref nextWarning, now + 5*Stopwatch.Frequency, previous) == previous)
                Debug.LogWarning(message);
        }

        public static void CheckMapping(out ulong commit, out ulong ram)
        {
            if(!Read(out commit,out ram))
                Warn("无法读取 Windows 内存状态，继续运行。");
            else if(!MappingRecommended(commit,ram))
                Warn($"3DGS 内存余量较低，继续运行。提交 {commit/(double)GiB:F1} GiB，RAM {ram/(double)GiB:F1} GiB，建议至少 10 / 6 GiB。");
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

        public static void Check(string phase,long extraBytes=0) =>
            ReadAndWarn(phase,extraBytes,out _,out _);

        public static bool ReadAndWarn(string phase,long extraBytes,out ulong commit,out ulong ram){
            if(!Read(out commit,out ram)){
                Warn($"无法读取 Windows 内存状态，继续{phase}。");
                return false;
            }
            if(!Enough(commit,ram,(ulong)Math.Max(0,extraBytes)))
                Warn($"3DGS 内存余量较低，继续{phase}。提交 {commit/(double)GiB:F1} GiB，RAM {ram/(double)GiB:F1} GiB。");
            return true; // Indicates a successful reading, regardless of available memory.
        }

        [InitializeOnLoadMethod]
        static void Register(){
            if(AssetDatabase.IsAssetImportWorkerProcess()||Application.isBatchMode)return;
            EditorApplication.playModeStateChanged-=OnPlayState;
            EditorApplication.playModeStateChanged+=OnPlayState;
        }
        static void OnPlayState(PlayModeStateChange state){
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
                // Estimate the actual model that will enter Play.
                if(!viewer.mobilePass && viewer.TryGetComponent<StaticGaussianSource>(out var source) &&
                    source.model && !viewer.cloud)source.ApplySettings();
            }
            if(!viewer.cloud && !live)return;
            long bytes=live?1L<<29:(long)viewer.cloud.Count*(viewer.cloud.Words*4+16);
            viewer.ReleaseEditView();
            // Preserve the existing pre-Play cleanup for large previews.
            if ((live || viewer.cloud.Count>=500000) && Read(out var before,out var free) &&
                 !Enough(before,free,(ulong)(2*bytes)+GiB+(GiB>>1)))
                RetireIdleWorkers();
            if(Read(out var commit,out var ram) && !Enough(commit,ram,(ulong)(2*bytes)+GiB)){
                // Reclaim unused editor assets before keeping the same Play
                // safety margin. Never force a collection during XR frames.
                EditorUtility.UnloadUnusedAssetsImmediate();
            }
            CheckMapping(out _, out _);
            Check("播放",2*bytes+(long)GiB);
        }

        public static void MonitorRender(){
            double now=EditorApplication.timeSinceStartup;
            if(now>=nextCheck){
                nextCheck=now+.5;
                Check("渲染");
            }
        }
    }
}
#endif
