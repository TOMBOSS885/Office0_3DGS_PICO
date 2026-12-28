#if UNITY_EDITOR_WIN
using System;

namespace RoomXR
{
    // Keep references only. The original PLY and Inspector options belong
    // to the static scene and must survive cancellation before the first map.
    internal struct StaticMapState<T> where T:class
    {
        T original;
        bool frame,import,scene,active;
        public void Enter(ref T cloud,ref bool autoFrame,ref bool autoImport,ref bool drawScene){
            if(active)throw new InvalidOperationException("已经在实时建图模式");
            original=cloud;frame=autoFrame;import=autoImport;scene=drawScene;active=true;
            cloud=null;autoFrame=autoImport=drawScene=false;
        }
        public void Restore(ref T cloud,ref bool autoFrame,ref bool autoImport,ref bool drawScene){
            if(!active)return;
            cloud=original;autoFrame=frame;autoImport=import;drawScene=scene;
            this=default;
        }
    }

    // Per Play, main thread only. A map version is the source RGB-D frame number,
    // whereas updates is the producer's contiguous publication ordinal.
    internal sealed class LiveMapFlow
    {
        readonly int total;
        readonly bool requireStereo;
        int submittedAt=-1,submittedMap;
        double lastTick=-1;
        public int Current {get;private set;}
        public int Drawn {get;private set;}
        public int DrawCount {get;private set;}
        public int Applied {get;private set;}
        public int Undrawn=>Applied-DrawCount;
        public int Superseded {get;private set;}
        public bool ManualPause {get;private set;}
        public bool EditorPause {get;private set;}
        public bool Pause=>ManualPause || EditorPause;
        public string Session {get;private set;}
        public bool FinalDrawn=>Current==total && Drawn==total;
        public bool Recovering=>recoveryStart>=0;
        public double RecoveryMs {get;private set;}=-1;
        public string RecoveryReason {get;private set;}
        double recoveryStart=-1;
        int recoveryTarget;
        bool focus=true;
        bool replaceOnce;

        public LiveMapFlow(int frames,bool stereo){total=frames;requireStereo=stereo;}
        public void ToggleManual()=>ManualPause=!ManualPause;
        public void SetEditorPause(bool paused)=>EditorPause=paused;

        public void Recover(string reason,double now,int latest){
            recoveryStart=now;recoveryTarget=Math.Max(Current,latest);
            if(reason=="input")recoveryTarget=Math.Min(total,Math.Max(Current,latest)+1);
            RecoveryReason=reason;RecoveryMs=-1;replaceOnce=true;
        }
        public double Tick(double now,bool focused,int latest){
            double gap=lastTick<0?0:now-lastTick;
            lastTick=now;
            if(focused && !focus && !(Recovering && RecoveryReason=="input"))Recover("focus",now,latest);
            else if(gap>=250 && !Recovering)Recover("tick",now,latest);
            focus=focused;
            return gap;
        }
        // Prefer a fresh back buffer on recovery. Under steady overload let the
        // current upload finish, otherwise a faster producer could starve display.
        public bool CanReplace=>replaceOnce;
        public void Replaced(){Superseded++;replaceOnce=false;}

        public void Apply(string session,int version){
            if(string.IsNullOrEmpty(session) || (Session!=null && Session!=session) || version<=Current || version>total)
                throw new InvalidOperationException("会话或地图版本不连续");
            Session=session;Current=version;Applied++;submittedMap=0;
            if(Current>=recoveryTarget)replaceOnce=false;
        }
        public void Submit(int frame,int version,int visible){
            if(version<=0 || version!=Current || visible<=0)return;
            submittedAt=frame;submittedMap=version;
        }
        public bool Post(int frame,bool stereo,double now,out bool recovered){
            recovered=false;
            if(submittedMap==0 || submittedMap!=Current || submittedAt!=frame || (requireStereo && !stereo))return false;
            submittedMap=0;
            if(Recovering && Current>=recoveryTarget){
                RecoveryMs=Math.Max(0,now-recoveryStart);
                recoveryStart=-1;replaceOnce=false;recovered=true;
            }
            if(Drawn==Current)return false;
            Drawn=Current;DrawCount++;
            return true;
        }
        public bool Verified(LiveMapPipe.Report report){
            return FinalDrawn && report!=null && report.id==Session && report.state=="done" &&
                   report.captured==total && report.step==total && report.mapped==total && report.total==total;
        }
    }
}
#endif
