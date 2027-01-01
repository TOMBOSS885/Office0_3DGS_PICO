#if UNITY_EDITOR_WIN
using System.IO;
using RoomXR;
using UnityEditor;
using UnityEngine;

static class UsbGazeMenu
{
    static bool diagnostics;
    const string UseUsb="3DGS/输入方式/USB 眼动和手柄";
    const string UseLegacy="3DGS/输入方式/原版头向和手柄";
    const string Test="3DGS/输入方式/九点验证（不绘制模型）";
    [MenuItem(Test,true)]
    static bool CanTest()=>!EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;
    [MenuItem(Test)]
    static void CheckEyes(){
        if(!CanTest())return;
        PreviewMemory.Check("九点测试",1L<<30);
        var viewer=Object.FindFirstObjectByType<GaussianViewer>();
        if(!Camera.main || !viewer || !viewer.cloud || viewer.mobilePass){
            Debug.LogWarning("请先打开 Map 场景。");return;
        }
        UsbGazeCheck.Begin();
    }
    [MenuItem(UseUsb)]
    static void Usb(){UsbGazeSource.Enabled=true;UpdateMenus();}
    [MenuItem(UseLegacy)]
    static void Legacy(){UsbGazeSource.Enabled=false;UpdateMenus();}
    [MenuItem(UseUsb,true),MenuItem(UseLegacy,true)]
    static bool Check(){UpdateMenus();return !EditorApplication.isPlayingOrWillChangePlaymode;}
    static void UpdateMenus(){
        Menu.SetChecked(UseUsb,UsbGazeSource.Enabled);
        Menu.SetChecked(UseLegacy,!UsbGazeSource.Enabled);
    }
    public static void Draw(GaussianViewer viewer){
        using(new EditorGUILayout.VerticalScope(EditorStyles.helpBox)){
            EditorGUILayout.LabelField("PICO 4 Pro  /  电脑串流",EditorStyles.boldLabel);
            bool usb=UsbGazeSource.Enabled;
            using(new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode)){
                int mode=GUILayout.Toolbar(usb?1:0,new[]{"原版 · 头向 + 手柄","USB · 眼动 + 手柄"});
                if(mode!=(usb?1:0)){
                    UsbGazeSource.Enabled=usb=mode==1;
                    UpdateMenus();
                }
                bool fallback=PreviewPointing.GestureFallback;
                if(EditorGUILayout.ToggleLeft("无手柄时自动启用手势",fallback)!=fallback)
                    PreviewPointing.GestureFallback=!fallback;
            }
            using(new EditorGUILayout.HorizontalScope()){
                using(new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode)){
                    bool auto=PreviewMonitor.AutoOpen;
                    if(EditorGUILayout.ToggleLeft("串流时打开日志命令行",auto)!=auto)PreviewMonitor.AutoOpen=!auto;
                }
                if(GUILayout.Button("查看日志",GUILayout.Width(86)))PreviewMonitor.ShowFolder();
            }
            if(usb){
                if(!File.Exists(UsbGazeSource.AdbPath))
                    EditorGUILayout.HelpBox("找不到 Unity Android SDK 的 adb.exe。",MessageType.Error);
                else if(!viewer.preferEyeGaze || viewer.eyeSource)
                    EditorGUILayout.HelpBox("USB 模式需要勾选 Prefer Eye Gaze 并清空自定义 Eye Source。",MessageType.Warning);
                else if(!viewer.previewPass){
                    EditorGUILayout.HelpBox("在头显中启动 PicoFacialBridge（仅 USB、独立视线）。PDC 已连接后，按 Unity 顶部 ▶ 进入房间。",MessageType.Info);
                    using(new EditorGUI.DisabledScope(!CanTest())){
                        if(StaticGaussianSource.Selected(viewer) && GUILayout.Button("当前房间 · 限时串流 30 秒"))PreviewCheck.Start();
                        diagnostics=EditorGUILayout.Foldout(diagnostics,"可选诊断",true);
                        if(diagnostics){
                            if(GUILayout.Button("九点跟随 · 不绘制模型"))CheckEyes();
                            string result=UsbGazeCheck.Result;
                            if(!string.IsNullOrEmpty(result))EditorGUILayout.HelpBox(result,MessageType.Info);
                        }
                    }
                }
                else EditorGUILayout.HelpBox(viewer.usbEyes?viewer.usbEyes.Status:"等待初始化",MessageType.Info);
            }
            ExperimentPanel.Draw(viewer);
            if(!viewer.pointInteraction)
                EditorGUILayout.HelpBox("已关闭选点，请勾选 Point Interaction。",MessageType.Warning);
            else{
                EditorGUILayout.LabelField("扳机选射线  ·  B / Y 选圆圈  ·  X 清除  ·  A 复位",EditorStyles.miniLabel);
                EditorGUILayout.LabelField("绿外圈表示选中，内圈指示来源  ·  眼动青 / 左蓝 / 右粉 / 头向橙",EditorStyles.wordWrappedMiniLabel);
                if(PreviewPointing.GestureFallback){
                    EditorGUILayout.HelpBox("放下两只手柄，先张开手。\n右手拇指 + 食指　捏住锁定射线，松开选点\n左手拇指 + 食指　松开时选注视圈\n双手同时捏食指　保持 0.45 秒清除\n拇指 + 中指长捏　右手前进，左手后退，松开停止",MessageType.None);
                    EditorGUILayout.LabelField("XR Origin 的 Allow Hand Movement 可关闭手势移动，Pinch Hold Seconds 调整等待时间。",EditorStyles.wordWrappedMiniLabel);
                    if(viewer.previewPass && Camera.main && Camera.main.TryGetComponent<PreviewPointing>(out var pointer))
                        EditorGUILayout.LabelField("手势",pointer.GestureStatus);
                }
            }
            string summary=PreviewPointing.LastSummary;
            if(!string.IsNullOrEmpty(summary))
                EditorGUILayout.LabelField((viewer.previewPass?"本轮":"上次")+"确认  ·  "+summary,EditorStyles.wordWrappedMiniLabel);
            if(usb && viewer.previewPass && viewer.requireTrackedEyes && !viewer.usesEyeGaze)
                EditorGUILayout.HelpBox("未收到有效视线。扳机可用，B / Y 不会自动改用头向。",MessageType.Warning);
            if(viewer.previewPass && viewer.LastPoint is ScenePoint p){
                EditorGUILayout.LabelField("最近确认 · "+p.Source+(p.ByGesture?"（手势）":""),p.WorldPosition.ToString("F3"));
                EditorGUILayout.LabelField(viewer.IsLive?"地图坐标":"原始 PLY",p.ModelPosition.ToString("F3"));
            }
            if(viewer.previewPass)EditorGUILayout.LabelField("发送接口",viewer.pointReceiver?"已绑定本地接收组件":"未绑定接收组件");
        }
    }
}
#endif
