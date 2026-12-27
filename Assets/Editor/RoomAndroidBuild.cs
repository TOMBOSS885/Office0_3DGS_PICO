#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEditor.XR.Management;
using UnityEngine;
using UnityEngine.Rendering;
using Unity.XR.PXR;
using RoomXR;

// Intended for a clean, separate Android build workspace. No signing material is stored in Assets.
public static class RoomAndroidBuild
{
    public static void BuildLocalTest(){
        if(!Application.isBatchMode || EditorUserBuildSettings.activeBuildTarget!=BuildTarget.Android)
            throw new InvalidOperationException("Run the local Android build script.");
        var path=Environment.GetEnvironmentVariable("ROOM_APK_OUTPUT");
        if(string.IsNullOrEmpty(path)||!Path.IsPathRooted(path))throw new Exception("Set ROOM_APK_OUTPUT");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var scenes=EditorBuildSettings.scenes.Where(s=>s.enabled).Select(s=>s.path).ToArray();
        string selected=Environment.GetEnvironmentVariable("ROOM_SCENE");
        if(!string.IsNullOrEmpty(selected)){
            if(!AssetDatabase.LoadAssetAtPath<SceneAsset>(selected))throw new Exception("Invalid selected scene");
            scenes=new[]{selected};
            PlayerSettings.productName=Environment.GetEnvironmentVariable("ROOM_PRODUCT");
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android,Environment.GetEnvironmentVariable("ROOM_PACKAGE"));
        }
        if(scenes.Length<1)throw new Exception("No enabled scenes");
        EditorSceneManager.OpenScene(scenes[0]);
        var pico=PXR_ProjectSetting.GetProjectConfig();
        if(Environment.GetEnvironmentVariable("ROOM_DUAL_INPUT")=="1"){
            pico.handTracking=true;
            pico.handTrackingSupportType=HandTrackingSupport.ControllersAndHands;
            pico.highFrequencyHand=false;
        }
        pico.openMRC=false;
        EditorUtility.SetDirty(pico);
        AssetDatabase.SaveAssets();
        Debug.Log($"ROOM_INPUT hands={pico.handTracking} mode={pico.handTrackingSupportType}");
        var viewer=UnityEngine.Object.FindFirstObjectByType<GaussianViewer>();
        if(!viewer || !viewer.cloud || !viewer.shader)throw new Exception("Missing Gaussian scene or shader");
        if(viewer.mobileCellWidth>0){
            var old=viewer.cloud;
            Debug.Log($"ROOM_SELECTED {scenes[0]} source={AssetDatabase.GetAssetPath(old)} count={old.Count} SH={old.Degree}");
            if(!string.IsNullOrEmpty(selected)) RoomCheck.Capture(viewer,Camera.main,"selected-full");
            bool staged=old==viewer.stagedCloud;
            var lite=MobileGaussianLod.Bake(old,viewer.mobileCellWidth,viewer.mobileDiscard,viewer.mergedSpread,viewer.detailThreshold,viewer.mobileScaleLimit,viewer.detailBudget);
            const string generated="Assets/__RoomMobile.asset";
            var cached=AssetDatabase.LoadAssetAtPath<GaussianCloud>(generated);
            if(cached){
                EditorUtility.CopySerialized(lite,cached);
                EditorUtility.SetDirty(cached); UnityEngine.Object.DestroyImmediate(lite);lite=cached;
            }else AssetDatabase.CreateAsset(lite,generated);
            viewer.cloud=lite; viewer.stagedCloud=staged?lite:null;
            viewer.mobilePass=true;
            var walk=UnityEngine.Object.FindFirstObjectByType<RoomNavigation>();
            if(walk && string.IsNullOrEmpty(selected))walk.allowHandMovement=false;
            var manager=UnityEngine.Object.FindFirstObjectByType<PXR_Manager>();
            if(manager)manager.foveationLevel=FoveationLevel.Med;
            QualitySettings.antiAliasing=0;
            EditorUtility.SetDirty(viewer);
            EditorSceneManager.MarkSceneDirty(viewer.gameObject.scene);
            EditorSceneManager.SaveScene(viewer.gameObject.scene);
            AssetDatabase.SaveAssets();
            if(!string.IsNullOrEmpty(selected)) RoomCheck.Capture(viewer,Camera.main,"selected-mobile");
            Debug.Log($"ROOM_LOD source={old.Count} mobile={lite.Count} scale={viewer.mobileEyeScale} radius={viewer.renderRadius}");
        }
        var xr=XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Android);
        if(!xr||!xr.Manager||xr.Manager.activeLoaders.Count!=1||!(xr.Manager.activeLoaders[0] is PXR_Loader))
            throw new Exception("PICO XR must be the Android loader");
        if(!Camera.main||!UnityEngine.Object.FindFirstObjectByType<PXR_Manager>())throw new Exception("Missing XR rig");
        // Use the ordinary local Android debug key for device testing only.
        string key=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".android","debug.keystore");
        if(!File.Exists(key))throw new FileNotFoundException("Missing local Android debug key");
        PlayerSettings.Android.useCustomKeystore=true;
        PlayerSettings.Android.keystoreName=key;
        PlayerSettings.Android.keystorePass="android";
        PlayerSettings.Android.keyaliasName="androiddebugkey";
        PlayerSettings.Android.keyaliasPass="android";
        PlayerSettings.Android.minSdkVersion=AndroidSdkVersions.AndroidApiLevel29;
        PlayerSettings.Android.targetArchitectures=AndroidArchitecture.ARM64;
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android,ScriptingImplementation.IL2CPP);
        PlayerSettings.SetIl2CppCompilerConfiguration(NamedBuildTarget.Android,Il2CppCompilerConfiguration.Release);
        EditorUserBuildSettings.buildAppBundle=false;
        EditorUserBuildSettings.exportAsGoogleAndroidProject=false;
        EditorUserBuildSettings.development=false;
        PlayerSettings.Android.bundleVersionCode=int.Parse(Environment.GetEnvironmentVariable("ROOM_BUILD_NUMBER")??"1");
        Debug.Log($"ROOM_BUILD {viewer.cloud.name} vertices={viewer.cloud.Count} sdk={PlayerSettings.Android.minSdkVersion} package={PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.Android)}");
        var report=BuildPipeline.BuildPlayer(new BuildPlayerOptions{
            scenes=scenes,locationPathName=path,target=BuildTarget.Android,options=BuildOptions.None});
        Debug.Log($"ROOM_BUILD_RESULT {report.summary.result} {report.summary.totalSize} bytes errors={report.summary.totalErrors} warnings={report.summary.totalWarnings}");
        if(report.summary.result!=BuildResult.Succeeded)throw new Exception("Android player build failed");
    }
}
#endif
