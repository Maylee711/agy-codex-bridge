using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using J = AgyCodexBridge.JsonNode;
namespace AgyCodexBridge {
internal static partial class Bridge {

    class PausedWork:Exception {public PausedWork():base("Project held before next operation"){}}
    static void CheckBoundary(J j){
        if(IsSettingsBootCorrupt())
            throw new BridgeException("SETTINGS_BOOT_CORRUPT_RESTART_REQUIRED","SETTINGS_BOOT_CORRUPT_RESTART_REQUIRED: startup settings.json was invalid; fix settings.json and restart the bridge service.");
        if(Stopping.Contains(j.S("job_id"))||j.S("project_id")!=""&&!Granted(j))throw new OperationCanceledException();
        var p=ProjectOf(j);
        if(p!=null&&(p.GetBool("paused")||!CanDispatch(p)))throw new PausedWork();
    }
    static void RecoverMeter(){
        foreach(string row in Sql("SELECT id||'|'||project||'|'||job FROM model_calls WHERE body=''")){
            var keys=row.Split('|');
            string finish="UPDATE model_calls SET body='{\"unknown\":true,\"status\":\"interrupted\"}' WHERE id="+Q(keys[0]);
            J p;var j=JobId(keys[2]);
            if(Projects.TryGetValue(keys[1],out p)&&j!=null&&j.GetInt("project_revision")==p.GetInt("revision")){
                p.Set("unmetered",p.GetInt("unmetered")+1);
                Persist(p,"usage_unknown","Interrupted model call, usage unavailable",finish);
            }else Tx(finish);
        }
    }
    static readonly Dictionary<string,int> PendingUnlaunchedCalls=new Dictionary<string,int>(StringComparer.Ordinal);
    static int GetPendingUnlaunched(string projectId){
        int n;return !string.IsNullOrEmpty(projectId)&&PendingUnlaunchedCalls.TryGetValue(projectId,out n)?Math.Max(0,n):0;
    }
    static void AdjustPendingUnlaunched(string projectId,int delta){
        if(string.IsNullOrEmpty(projectId))return;
        int next=Math.Max(0,GetPendingUnlaunched(projectId)+delta);
        if(next==0)PendingUnlaunchedCalls.Remove(projectId);else PendingUnlaunchedCalls[projectId]=next;
    }
    static void WarnBudget(J p){
        // P1-R2-06: Exclude concurrent not-yet-launched reservations so an unlaunched step that fails pre-launch never triggers a premature budget warning!
        int effectiveCalls=Math.Max(0,p.GetInt("calls")-GetPendingUnlaunched(p.S("id")));
        double used=Math.Max((double)effectiveCalls/p.GetInt("call_limit"),(double)p.GetInt("tokens")/p.GetInt("token_limit"));
        int level=used>=1?100:used>=0.8?80:0;
        if(level>p.GetInt("warning")){
            p.Set("warning",level);
            Persist(p,"budget_warning","Stage usage reached "+level+"% of calls or reported tokens.");
            if(Settings.GetBool("notifications",true))Notice(p.S("id"),"budget");
        }
    }
    static Outcome Execute(J j,string dir,string prompt,Stopwatch watch,string purpose="execute"){
        J p;string id=ID();string projId="";
        lock(Gate){CheckBoundary(j);}
        // P1-R2-06: Verify backend executable availability outside Gate and BEFORE inserting model_calls or deducting project call budget.
        EnsureBackendExecutableReady(j.S("backend"));
        lock(Gate){
            CheckBoundary(j);p=ProjectOf(j);projId=p!=null?p.S("id"):"";
            string start="INSERT INTO model_calls VALUES("+Q(id)+","+Q(j.S("job_id"))+","+Q(j.S("project_id"))+","+Q(j.S("model"))+","+Q(purpose)+","+Q(Now())+",'');";
            if(p!=null){
                if(!HasBudget(p))throw new QuotaException();
                p.Set("calls",p.GetInt("calls")+1);
                AdjustPendingUnlaunched(projId,1);
                Persist(p,"call",j.S("step_id")+" "+j.S("model")+" "+purpose,start);
            }else Tx(start);
        }
        Outcome result=null;
        bool launched=false;
        bool unlaunchedTracked=(projId!="");
        try{
            result=RunBackend(j,dir,prompt,watch,()=>{
                lock(Gate){
                    launched=true;
                    if(unlaunchedTracked){AdjustPendingUnlaunched(projId,-1);unlaunchedTracked=false;}
                    if(p!=null)WarnBudget(p);
                }
            });
            return result;
        }
        finally{
            lock(Gate){
                if(unlaunchedTracked){AdjustPendingUnlaunched(projId,-1);unlaunchedTracked=false;}
                if(result==null&&!launched){
                    // P1-R2-06: Release reserved call budget & delete uncommitted call row when pre-launch validation fails before any backend process starts.
                    string rollback="DELETE FROM model_calls WHERE id="+Q(id);
                    if(p!=null){
                        p.Set("calls",Math.Max(0,p.GetInt("calls")-1));
                        Persist(p,"","",rollback);
                    }else Tx(rollback);
                }else{
                    int input=result==null?-1:result.Input,output=result==null?-1:result.Output,cached=result==null?-1:result.Cached;
                    bool unknown=input<0||output<0;
                    var entry=J.Obj().Set("input_tokens",Math.Max(0,input)).Set("output_tokens",Math.Max(0,output)).Set("cached_tokens",Math.Max(0,cached))
                        .Set("unknown",unknown).Set("cache_unknown",cached<0).Set("ms",result==null?0:result.Ms)
                        .Set("status",result==null?"interrupted":result.Ok?"completed":"failed");
                    string finish="UPDATE model_calls SET body="+Q(entry.ToJson())+" WHERE id="+Q(id);
                    if(p!=null){
                        if(unknown)p.Set("unmetered",p.GetInt("unmetered")+1);
                        p.Set("tokens",Math.Min(2000000000L,p.GetInt("tokens")+(long)Math.Max(0,input)+Math.Max(0,output)));
                        Persist(p,"","",finish);WarnBudget(p);
                    }else Tx(finish);
                }
            }
        }
    }
    static J UsageReport(J args){
        string ws=args.Has("workspace")?Workspace(args.S("workspace")):"";
        var entries=new List<J>();var seen=new HashSet<string>();
        var durations=new Dictionary<string,int>();
        lock(Gate){
            string where=ws==""?"":" WHERE job IN (SELECT id FROM job_index WHERE ws="+Q(ws.ToUpperInvariant())+")";
            foreach(var r in Sql("SELECT job||'|'||model||'|'||purpose||'|'||body FROM model_calls"+where)){
                var col=r.Split(new[]{'|'},4);
                var b=col[3]==""?J.Obj().Set("unknown",true).Set("status","in_progress"):J.Parse(col[3]);
                entries.Add(b.Set("job",col[0]).Set("model",col[1]).Set("purpose",col[2]));seen.Add(col[0]);
            }
            foreach(var j in Jobs.Where(x=>ws==""||Same(x.S("workspace"),ws))){
                durations[j.S("job_id")]=j.GetInt("duration_seconds");
                if(!seen.Contains(j.S("job_id"))&&(j.Has("input_tokens")||j.Has("output_tokens")))
                    entries.Add(J.Obj().Set("job",j.S("job_id")).Set("purpose","legacy_summary").Set("model",j.S("model"))
                        .Set("input_tokens",j.GetInt("input_tokens")).Set("cached_tokens",j.GetInt("cached_tokens")).Set("output_tokens",j.GetInt("output_tokens"))
                        .Set("cache_unknown",!j.Has("cached_tokens")).Set("unknown",!j.Has("input_tokens")||!j.Has("output_tokens")));
            }
        }
        var arr=J.Arr();
        foreach(var g in entries.GroupBy(x=>x.S("model"))){
            var ids=g.Select(x=>x.S("job")).Distinct().ToList();
            long input=g.Sum(x=>(long)x.GetInt("input_tokens")),cached=g.Sum(x=>(long)x.GetInt("cached_tokens"));
            var purposes=J.Obj();
            foreach(var group in g.GroupBy(x=>x.S("purpose")))purposes.Set(group.Key,group.Count());
            arr.Add(J.Obj().Set("model",g.Key).Set("jobs",ids.Count).Set("calls",g.Count(x=>x.S("purpose")!="legacy_summary"))
                .Set("purposes",purposes).Set("unknown",g.Count(x=>x.GetBool("unknown"))).Set("input_tokens",input).Set("cached_tokens",cached)
                .Set("output_tokens",g.Sum(x=>(long)x.GetInt("output_tokens"))).Set("cache_hit_rate",input>0&&!g.Any(x=>x.GetBool("cache_unknown")||x.GetBool("unknown"))?FormatPercent(cached,input):"unavailable")
                .Set("seconds",ids.Where(durations.ContainsKey).Sum(x=>(long)durations[x])));
        }
        return J.Obj().Set("usage",arr).Set("memory_hits",hits).Set("memory_misses",misses);
    }
}
}
