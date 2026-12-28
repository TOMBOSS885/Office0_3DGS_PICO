#if UNITY_EDITOR_WIN
using System.IO;
using RoomXR;
using UnityEditor;
using UnityEngine;

internal static class LiveMapMenu
{
    const string Static="3DGS/场景来源/静态 PLY 对照";
    const string Office="3DGS/场景来源/实时建图 · Office0 2000 帧";
    const string Verify="3DGS/场景来源/完整验证并自动停止";
    static readonly int[] Rates={5,10,12,15};
    static readonly string[] Labels={"5 FPS","10 FPS","12 FPS","15 FPS"};
    static readonly string[] RgbFormats={"uint8","float32"};
    static bool config;
    [MenuItem(Static,true),MenuItem(Office,true),MenuItem(Verify,true)]
    static bool Ready(){
        Menu.SetChecked(Static,!LiveMapping.Enabled);
        Menu.SetChecked(Office,LiveMapping.Enabled && !LiveMapping.Short);
        return !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;
    }
    [MenuItem(Static)] static void UseControl(){LiveMapping.Enabled=false;}
    [MenuItem(Office)] static void UseOffice(){LiveMapping.Enabled=true;LiveMapping.Short=false;}
    [MenuItem(Verify)] static void VerifyOffice(){UseOffice();Start(true);}
    static void Start(bool check){
        if(!Ready())return;
        if(!Object.FindFirstObjectByType<GaussianViewer>() || !Camera.main || !Object.FindFirstObjectByType<RoomNavigation>()){
            Debug.LogWarning("请先打开 Map 或 GaussianRoom 场景。");return;
        }
        string problem=LiveMapping.ConfigurationError();
        if(problem!=null){Debug.LogWarning(problem);return;}
        LiveMapping.AutoCheck=check;
        EditorApplication.EnterPlaymode();
    }
    internal static void Draw(GaussianViewer viewer){
        using(new EditorGUILayout.VerticalScope(EditorStyles.helpBox)){
            EditorGUILayout.LabelField("实验场景",EditorStyles.boldLabel);
            bool playing=EditorApplication.isPlayingOrWillChangePlaymode;
            bool live=LiveMapping.Enabled;
            using(new EditorGUI.DisabledScope(playing)){
                int choice=GUILayout.Toolbar(live?1:0,new[]{"静态 PLY · 对照","实时建图 · Office0"});
                if(choice!=(live?1:0)){
                    live=LiveMapping.Enabled=choice==1;
                    if(live)LiveMapping.Short=false;
                }
            }
            if(!live)return;
            var map=LiveMapping.Active;
            if(playing){
                if(!map)EditorGUILayout.HelpBox("正在准备 GPS-SLAM。",MessageType.Info);
                else{
                    EditorGUILayout.HelpBox(map.Status,map.Failure!=null?MessageType.Error:MessageType.Info);
                    EditorGUILayout.LabelField($"地图帧 {map.MapRevision}    应用 {map.Applied} 次    绘制 {map.Drawn} 版    可见 {viewer.VisibleCount:N0}");
                    using(new EditorGUI.DisabledScope(!map.CanPause)){
                        if(GUILayout.Button(map.Paused?"继续输入  P":"暂停输入  P"))map.TogglePause();
                    }
                    if(viewer.LastPoint is ScenePoint point)EditorGUILayout.LabelField("选点时的地图帧",point.MapFrame.ToString());
                }
                return;
            }
            EditorGUILayout.LabelField("模拟机器狗  ·  Replica Office0  ·  RGB-D",EditorStyles.miniBoldLabel);
            int length=EditorGUILayout.Popup("输入序列",LiveMapping.Short?1:0,new[]{"完整 · 2,000 帧","快速检查 · 100 帧"});
            if((length==1)!=LiveMapping.Short)LiveMapping.Short=length==1;
            int rate=EditorGUILayout.IntPopup("采集速度",LiveMapping.Rate,Labels,Rates);
            if(rate!=LiveMapping.Rate)LiveMapping.Rate=rate;
            int quality=EditorGUILayout.Popup("建图预设",LiveMapping.Balanced?1:0,new[]{"快速 · 优先串流","均衡 · 更多优化"});
            if((quality==1)!=LiveMapping.Balanced)LiveMapping.Balanced=quality==1;
            bool show=EditorGUILayout.Toggle("头显显示建图进度",LiveMapping.ShowProgress);
            if(show!=LiveMapping.ShowProgress)LiveMapping.ShowProgress=show;
            EditorGUILayout.LabelField("建图内存",EditorStyles.miniBoldLabel);
            int blocks=EditorGUILayout.DelayedIntField("TSDF 块数",LiveMapping.VoxelBlocks);
            if(blocks!=LiveMapping.VoxelBlocks)LiveMapping.VoxelBlocks=blocks;
            EditorGUILayout.LabelField("16384–262144，自动取最近的 16 的倍数",EditorStyles.miniLabel);
            int rgb=EditorGUILayout.Popup("关键帧 RGB",LiveMapping.KeyframeRgb=="float32"?1:0,RgbFormats);
            if(RgbFormats[rgb]!=LiveMapping.KeyframeRgb)LiveMapping.KeyframeRgb=RgbFormats[rgb];
            string issue=LiveMapping.ConfigurationError();
            config=EditorGUILayout.Foldout(config,"本机环境与验证",true);
            if(config || issue!=null){
                using(new EditorGUILayout.HorizontalScope()){
                    EditorGUILayout.SelectableLabel(LiveMapping.Repository,EditorStyles.textField,GUILayout.Height(19));
                    if(GUILayout.Button("GPS-SLAM 目录",GUILayout.Width(118))){
                        string path=EditorUtility.OpenFolderPanel("选择 GPS-SLAM 仓库",LiveMapping.Repository,"");
                        if(path.Length>0)LiveMapping.Repository=path;
                    }
                }
                using(new EditorGUILayout.HorizontalScope()){
                    EditorGUILayout.SelectableLabel(LiveMapping.Python,EditorStyles.textField,GUILayout.Height(19));
                    if(GUILayout.Button("Python 3.12",GUILayout.Width(118))){
                        string file=EditorUtility.OpenFilePanel("选择 Python 3.12 或 Windows py.exe",Path.GetDirectoryName(LiveMapping.Python),"exe");
                        if(file.Length>0)LiveMapping.Python=file;
                    }
                }
                using(new EditorGUI.DisabledScope(issue!=null))
                    if(GUILayout.Button("运行所选序列 · 完成后自动停止"))Start(true);
            }
            if(issue!=null)EditorGUILayout.HelpBox(issue,MessageType.Warning);
            else{
                EditorGUILayout.HelpBox("首次出图前请稍候，第一帧朝向地面。P 暂停或继续输入，A 复位。普通播放完成后可继续探索。",MessageType.Info);
                if(GUILayout.Button("▶  启动 GPS-SLAM 实时建图",GUILayout.Height(27)))Start(false);
            }
        }
    }
}
#endif
