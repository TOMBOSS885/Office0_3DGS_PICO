using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using RoomXR;

[ScriptedImporter(1, "ply")]
public sealed class GaussianCloudImporter : ScriptedImporter
{
    [Min(1)] public int vertexLimit=3000000;
    public override void OnImportAsset(AssetImportContext ctx)
    {
        try {
            var cloud=GaussianPly.Load(ctx.assetPath,vertexLimit);
            ctx.AddObjectToAsset("cloud",cloud);
            ctx.SetMainObject(cloud);
        } catch(System.Exception e) {ctx.LogImportError(e.Message);}
    }
}

[CustomEditor(typeof(GaussianCloud))]
public sealed class GaussianCloudInfo : Editor
{
    public override void OnInspectorGUI(){
        var c=(GaussianCloud)target;
        EditorGUILayout.LabelField("Gaussians",c.Count.ToString("N0"));
        EditorGUILayout.LabelField("SH degree",c.Degree.ToString());
        EditorGUILayout.LabelField("Local bounds",c.Bounds.size.ToString("F2"));
        if(GUILayout.Button("Load in active viewer")) RoomSetup.Use(c);
    }
}
