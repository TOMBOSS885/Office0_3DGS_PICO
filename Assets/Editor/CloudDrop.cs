using System;
using UnityEditor;
using UnityEngine;
using RoomXR;

// Only auto-open newly added files in the *active* single-viewer scene.
// Track imports for this editor session so reimport does not change the scene.
public sealed class CloudDrop : AssetPostprocessor
{
    static string Key(string guid)=>"RoomXR.Seen."+guid;
    public static bool suppress;
    static void OnPostprocessAllAssets(string[] imported,string[] deleted,string[] moved,string[] from)
    {
        if(Application.isBatchMode || suppress)return;
        string added=null;int n=0;
        foreach(string path in imported)
        {
            if(!path.StartsWith("Assets/",StringComparison.Ordinal) ||
               !path.EndsWith(".ply",StringComparison.OrdinalIgnoreCase))continue;
            var id=AssetDatabase.AssetPathToGUID(path);
            if(string.IsNullOrEmpty(id)||SessionState.GetBool(Key(id),false))continue;
            SessionState.SetBool(Key(id),true);
            added=path;n++;
        }
        if(n!=1)return;
        EditorApplication.delayCall+=()=>{
            var v=UnityEngine.Object.FindObjectsByType<GaussianViewer>(FindObjectsSortMode.None);
            if(v.Length!=1||!StaticGaussianSource.Selected(v[0])||!v[0].autoLoadSingleImport||EditorApplication.isCompiling)return;
            try{
                int count=RoomSetup.CheckFile(v[0],added);
                var data=AssetDatabase.LoadAssetAtPath<GaussianCloud>(added);
                if(!data)RoomSetup.CheckImportLimit(v[0],count,added);
                else if(v[0].cloud!=data && v[0].stagedCloud!=data)RoomSetup.Use(v[0],data);
            }catch(Exception e){Debug.LogWarning($"未自动加载 {added}。{e.Message}",v[0]);}
        };
    }
}
