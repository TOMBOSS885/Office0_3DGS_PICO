using System;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using RoomXR;

[InitializeOnLoad]
public static class RoomPreview
{
    const string key="RoomXR.verify";
    static double deadline;
    static int stage;
    static int fromFrame;
    static Keyboard testKeys;
    static Vector3 initial;
    static int applied;
    static void SimulateGameInput(){
        if(testKeys==null||!testKeys.added||stage!=1||InputState.currentUpdateType!=InputUpdateType.Dynamic)return;
        InputState.Change(testKeys,new KeyboardState(Key.W,Key.D));
        testKeys.MakeCurrent();applied++;
    }
    static RoomPreview(){
        if(Application.isBatchMode && SessionState.GetBool(key,false))EditorApplication.update+=Tick;
        EditorApplication.playModeStateChanged+=OnPlayState;
    }
    public static void CheckPlay(){
        EditorSceneManager.OpenScene(RoomSetup.ScenePath);
        SessionState.SetBool(key,true);
        EditorApplication.EnterPlaymode();
    }
    static void OnPlayState(PlayModeStateChange state){
        if(!Application.isBatchMode || !SessionState.GetBool(key,false))return;
        if(state==PlayModeStateChange.EnteredPlayMode){
            stage=0;
            deadline=EditorApplication.timeSinceStartup+1.5;
            EditorApplication.update-=Tick;
            EditorApplication.update+=Tick;
        }
        if(state==PlayModeStateChange.EnteredEditMode){
            SessionState.EraseBool(key);
            EditorApplication.Exit(SessionState.GetInt(key+".exit",1));
        }
    }
    static void Tick(){
        if(!Application.isPlaying||!EditorApplication.isPlaying||EditorApplication.timeSinceStartup<deadline||Time.frameCount<5)return;
        EditorApplication.update-=Tick;
        try{
            var v=UnityEngine.Object.FindFirstObjectByType<GaussianViewer>();
            var walk=UnityEngine.Object.FindFirstObjectByType<RoomNavigation>();
            var cam=Camera.main;
            if(!v||!walk||!cam||!v.cloud)throw new Exception("Missing viewer components");
            if(stage==0){
                initial=cam.transform.position;
                RoomCheck.Capture(v,cam,"play");
                testKeys=InputSystem.AddDevice<Keyboard>();
                testKeys.MakeCurrent();
                InputSystem.onAfterUpdate+=SimulateGameInput;
                fromFrame=Time.frameCount;
                Debug.Log($"ROOM_KEY_TEST {testKeys.wKey.ReadValue()} current={testKeys==Keyboard.current} XR={walk.IsXR} active={walk.isActiveAndEnabled}");
                deadline=EditorApplication.timeSinceStartup+.38;
                stage=1;
                EditorApplication.update+=Tick;
                return;
            }
            if(Time.frameCount<fromFrame+6){
                InputState.Change(testKeys,new KeyboardState(Key.W,Key.D));
                EditorApplication.update+=Tick;
                return;
            }
            InputSystem.onAfterUpdate-=SimulateGameInput;
            Debug.Log($"ROOM_KEY_TEST_END {testKeys.wKey.ReadValue()} frames={Time.frameCount-fromFrame} delta={Time.unscaledDeltaTime} updates={applied} camera={cam.transform.position}");
            InputSystem.RemoveDevice(testKeys);
            float travelled=Vector3.Distance(initial,cam.transform.position);
            if(travelled<.005f)throw new Exception("Movement input not applied");
            RoomCheck.Capture(v,cam,"moved");
            walk.ResetView();
            if(Vector3.Distance(initial,cam.transform.position)>.025f)throw new Exception("Reset did not restore camera");
            Debug.Log($"ROOM_PLAY_OK {v.Status} start={initial} moved={travelled:F3}m isXR={walk.IsXR}");
            SessionState.SetInt(key+".exit",0);
        }catch(Exception e){Debug.LogException(e);SessionState.SetInt(key+".exit",1);}
        EditorApplication.ExitPlaymode();
    }
    // Called explicitly when opening this workspace for preview.
    public static void Show(){
        if(SceneManager.GetActiveScene().path!=RoomSetup.ScenePath){
            if(SceneManager.GetActiveScene().isDirty)return;
            EditorSceneManager.OpenScene(RoomSetup.ScenePath);
        }
        EditorApplication.delayCall+=()=>{
            var v=UnityEngine.Object.FindFirstObjectByType<GaussianViewer>();
            if(v)Selection.activeGameObject=v.gameObject;
            RoomSetup.AlignSceneView(Camera.main);
            var gameType=typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            if(gameType!=null)EditorWindow.GetWindow(gameType).Focus();
            EditorApplication.QueuePlayerLoopUpdate();
            SceneView.RepaintAll();
        };
    }
}
