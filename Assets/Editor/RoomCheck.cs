using System;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;
using System.IO;
using System.Linq;
using RoomXR;
using Unity.XR.CoreUtils;
using Unity.XR.PXR;
using UnityEditor.XR.Management;
using Object=UnityEngine.Object;

public static class RoomCheck
{
    public static void CheckMobile(){
        EditorSceneManager.OpenScene(RoomSetup.ScenePath);
        var v=Object.FindFirstObjectByType<GaussianViewer>();
        var cam=Camera.main;
        Require(v && cam && v.cloud && v.mobilePass,"Expected built mobile scene");
        Capture(v,cam,"mobile");
        cam.transform.rotation=Quaternion.Euler(12,130,0);
        Capture(v,cam,"mobile-side");
        Require(!ShaderUtil.ShaderHasError(v.shader),"mobile shader");
        Debug.Log("ROOM_MOBILE_OK");
    }
    static void Require(bool test,string message){
        if(!test)throw new Exception("Room check: "+message);
    }
    public static void Check(){
        EditorSceneManager.OpenScene(RoomSetup.ScenePath);
        var v=Object.FindFirstObjectByType<GaussianViewer>();
        var cam=Camera.main;
        Require(v && cam && v.cloud && v.cloud.Count>0,"PLY in scene");
        Require(v.shader && v.shader.isSupported,"shader support");
        var xr=XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Android);
        Require(xr!=null && xr.Manager!=null && xr.Manager.activeLoaders.Count==1 && xr.Manager.activeLoaders[0] is PXR_Loader,"PICO loader");
        Require(Object.FindObjectsByType<XROrigin>(FindObjectsSortMode.None).Length==1,"one origin");
        Require(Object.FindObjectsByType<Camera>(FindObjectsSortMode.None).Length==1,"one camera");
        Require(Object.FindObjectsByType<AudioListener>(FindObjectsSortMode.None).Length==1,"one listener");
        Require(Object.FindObjectsByType<PXR_Manager>(FindObjectsSortMode.None).Length==1,"one PXR manager");
        Debug.Log($"ROOM_CLOUD {v.cloud.name} {v.cloud.Count} {v.cloud.Degree} {v.SceneBounds} camera={cam.transform.position}");
        Vector3 p=cam.transform.position;
        Capture(v,cam,"room");
        cam.transform.position=p-cam.transform.right*.032f;
        Capture(v,cam,"left");
        cam.transform.position=p+cam.transform.right*.032f;
        Capture(v,cam,"right");
        cam.transform.position=p;
        string probe=Environment.GetEnvironmentVariable("ROOM_PLY_PROBE");
        if(!string.IsNullOrEmpty(probe)){
            var asset=v.cloud;
            var test=GaussianPly.Load(probe);
            Require(test.Count>0 && test.Count!=asset.Count,"second PLY");
            v.Load(test,true);
            Capture(v,cam,"alternate-fit");
            cam.transform.SetPositionAndRotation(v.transform.position,v.transform.rotation);
            Capture(v,cam,"alternate");
            v.Load(asset,false);
            Object.DestroyImmediate(test);
        }
        var binaryPath=AssetDatabase.GetAssetPath(v.cloud);
        Debug.Log("ROOM_SOURCE "+binaryPath);
        var fromFile=GaussianPly.Load(binaryPath);
        Require(fromFile.Count==v.cloud.Count && fromFile.Degree==v.cloud.Degree,"file/asset consistency");
        Object.DestroyImmediate(fromFile);
        foreach(var m in ShaderUtil.GetShaderMessages(v.shader))Debug.Log("ROOM_SHADER "+m.message);
        Require(!ShaderUtil.ShaderHasError(v.shader),"shader compile");
        Debug.Log("ROOM_AUTO_IMPORT "+v.autoLoadSingleImport);
        SyntheticPLY();
        Debug.Log("ROOM_CHECK_OK");
    }
    static void SyntheticPLY(){
        // Change property order and number of vertices independently of the bundled model.
        foreach(int b in new[]{0,1,2,3}){
            int rest=3*((b+1)*(b+1)-1);
            var h=new System.Text.StringBuilder("ply\nformat ascii 1.0\nelement vertex 2\n");
            string[] fields={"rot_0","rot_1","rot_2","rot_3","scale_0","scale_1","scale_2","opacity","y","x","z","f_dc_0","f_dc_2","f_dc_1"};
            foreach(var k in fields)h.AppendLine("property float "+k);
            for(int j=rest-1;j>=0;j--)h.AppendLine("property float f_rest_"+j);
            h.AppendLine("end_header");
            for(int i=0;i<2;++i){
                h.Append("1 0 0 0 -3 -3 -3 0 2 "+i+" 3 0 0 0");
                for(int j=0;j<rest;j++)h.Append(" 0");
                h.AppendLine();
            }
            using var f=new MemoryStream(System.Text.Encoding.ASCII.GetBytes(h.ToString()));
            var a=GaussianPly.Read(f);
            Require(a.Count==2 && a.Degree==b && a.Centers[1]==new Vector4(1,2,3,.5f),"SH format "+b);
            Object.DestroyImmediate(a);
        }
        bool rejected=false;
        try{GaussianPly.Read(new MemoryStream(System.Text.Encoding.ASCII.GetBytes("ply\nformat ascii 1.0\nelement vertex 1\nproperty float x\nend_header\n0\n")));}
        catch(InvalidDataException){rejected=true;}
        Require(rejected,"XYZ-only PLY should be rejected");
        Debug.Log("ROOM_FORMAT_OK SH 0-3, reordered ASCII fields, invalid PLY rejection");
    }
    public static void Capture(GaussianViewer v, Camera cam,string file){
        var rt=new RenderTexture(1200,680,24,RenderTextureFormat.ARGB32);
        var tex=new Texture2D(1200,680,TextureFormat.RGB24,false);
        var old=RenderTexture.active;
        var target=cam.targetTexture;
        try{
            cam.targetTexture=rt;
            cam.Render();cam.Render();
            RenderTexture.active=rt;
            tex.ReadPixels(new Rect(0,0,1200,680),0,0);tex.Apply();
            Directory.CreateDirectory("Evidence");
            File.WriteAllBytes("Evidence/"+file+".png",tex.EncodeToPNG());
            var rgb=tex.GetPixels32();long bright=0;
            foreach(var k in rgb)if(k.r>40||k.g>40||k.b>40)bright++;
            Debug.Log($"ROOM_RENDER {file} {v.VisibleCount} visible / {v.cloud.Count} total, {bright} lit");
            Require(bright>1000&&v.VisibleCount>0,file+" no rendered splats");
        }finally{cam.targetTexture=target;RenderTexture.active=old;rt.Release();Object.DestroyImmediate(rt);Object.DestroyImmediate(tex);}
    }
}
