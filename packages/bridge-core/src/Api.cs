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

    const string Common="model effort mode workspace prompt session_id task_chain_id request_id timeout_seconds isolation context execution allow_concurrent_write require_changes target_file allowed_files independent_files";
    static readonly Dictionary<string,string> Definitions=new Dictionary<string,string>{
        {"bridge_project","项目协作。create 提交 spec，status、list、resolve、events、claim、renew、handoff、authorize、pause、continue、extend、revoke、impact、replan、remember、forget、share、retry。修改必须指定项目号和 revision。|action workspace project_id revision request_id control intent spec after_seq limit"},
        {"bridge_models","查询模型、可选思考强度与缓存|force_refresh"},
        {"bridge_submit","提交已获用户确认的模型、强度与权限。execution 为 auto 或 async，isolation 默认为 smart，可选 shared 或 isolated。写入目标可传 target_file。|"+Common},
        {"bridge_status","按任务号查实时状态和增量进度|job_id workspace wait_seconds after_seq tail_lines"},
        {"bridge_list","查询队列及历史|workspace status limit task_chain_id"},
        {"bridge_cancel","请求停止并核验受管进程退出|workspace job_id"},
        {"bridge_resume","从检查点继续，需明确续接指令|workspace job_id prompt execution project_id revision control"},
        {"bridge_context","action 为 get、history、handoff、pin、unpin。交接摘要由主模型提供|job_id workspace task_chain_id action context"},
        {"bridge_approval","查询待审批事项，或通过本机确认转交 approve、reject 决定|workspace job_id action prompt execution project_id revision control"},
        {"bridge_artifacts","查看差异 preview、仅重试合并 retry_merge、确认采用候选 resolve、撤销 undo（file 为单个相对路径）、保留当前 keep_current、放弃未交付内容 discard、请求范围扩展 expand、复核综合稿 propose、恢复核验 recovery_preview、确认保留当前内容结案 close_recovery (传 recovery_digest)。共享撤销必须逐文件|workspace job_id action file proposal project_id revision control recovery_digest"},
        {"bridge_system","action 为 health、usage、events、ack、prune、verify_runtime、storage、diagnostics。已读用 event_seq 单条或 workspace + through_seq|action after_seq through_seq limit workspace event_seq"},
        {"bridge_list_models","兼容旧版模型目录|force_refresh"},
        {"bridge_invoke","同步提交，超出前台等待时限转后台|"+Common},
        {"bridge_start","独立后台提交|"+Common},
        {"bridge_poll","查询旧版兼容任务状态|workspace job_id wait_seconds tail_lines"},
        {"bridge_last_session","查看最近可续接会话|workspace invocation_id"}
    };
    static J Tools(bool legacy){
        J arr=J.Arr();
        foreach(var kv in Definitions){
            var n=kv.Key;
            bool old=new[]{"bridge_list_models","bridge_invoke","bridge_start","bridge_poll","bridge_last_session"}.Contains(n);
            if(n!="bridge_cancel"&&legacy!=old)continue;
            string[] info=kv.Value.Split('|');
            J props=J.Obj(),required=J.Arr();
            foreach(string k in info[1].Split(' ')){
                bool num=new[]{"timeout_seconds","wait_seconds","after_seq","tail_lines","limit","through_seq","event_seq","revision"}.Contains(k);
                J field=J.Obj().Set("type",num?"integer":k=="force_refresh"||k=="allow_concurrent_write"||k=="require_changes"?"boolean":"string");
                if(k=="spec")field.Set("type","object").Set("description","create/replan/impact: {goal,main:{model,effort},peer:{model,effort},steps:[{id,prompt,mode,role,kind:task或coordinate,needs:[],risk,parallel,target_file,allowed_files,independent_files}],calls,tokens,background,auto_restore}。extend: {calls,tokens} 增量。记忆: {key,value,category,tags:[],to}。retry: {step}。");
                if(k=="allowed_files"||k=="independent_files")field.Set("type","array").Set("items",J.Obj().Set("type","string")).Set("description",k=="allowed_files"?"允许交付的相对路径，超出需批准":"主模型确认可独立交付的文件，仍需静态检查和验证");
                if(k=="control")field.Set("description","前台 claim 返回的控制令牌，禁止转交模型");
                if(k=="require_changes")field.Set("description","只有实际观察到业务文件变化才成功");
                if(k=="mode")field.Set("enum",J.Arr("write","read-only"));
                if(k=="execution")field.Set("enum",J.Arr("auto","async","sync"));
                if(k=="isolation")field.Set("enum",J.Arr("smart","shared","isolated"));
                if(k=="workspace")field.Set("description","已授权的现有工作区绝对路径");
                if(k=="context")field.Set("description","仅传递已获授权的摘要或 JSON 文本，不含凭据");
                if(k=="model")field.Set("description","用户选定的模型 ID 或模型族，不能自动更换");
                if(k=="effort")field.Set("description","用户指定的思考强度，固定档免填");
                if(k=="allow_concurrent_write")field.Set("description","须获用户单独确认，优先使用隔离工作区");
                props.Set(k,field);
            }
            if(n=="bridge_project")required=J.Arr("action");
            else if(info[1]==Common)required=J.Arr("model","mode","workspace","prompt");
            else if(n=="bridge_cancel"||n=="bridge_status"||n=="bridge_resume"||n=="bridge_artifacts")required=J.Arr("job_id");
            else if(n=="bridge_last_session"||n=="bridge_poll")required=J.Arr("workspace");
            arr.Add(J.Obj().Set("name",n).Set("description",info[0]).Set("inputSchema",J.Obj().Set("type","object").Set("properties",props).Set("required",required).Set("additionalProperties",false)));
        }
        return arr;
    }
    static readonly object CatalogLock=new object();
    static J catalog;
    static J codexHiddenCatalog=J.Arr();
    static string catalogStamp="";
    static DateTime fetched=DateTime.MinValue;
    static int hits,misses;
    static J Catalog(bool refresh){
        J hiddenOut;
        return Catalog(refresh,out hiddenOut);
    }
    static J Catalog(bool refresh,out J hiddenCodex){
        lock(CatalogLock){
            string curStamp=ModelCatalog.CurrentDshStamp()+"|"+ModelCatalog.CurrentCodexStamp();
            if(refresh||catalog==null||catalogStamp!=curStamp||(DateTime.UtcNow-fetched).TotalSeconds>Setting("catalog_ttl_seconds",600)){
                misses++;
                J nextHidden;
                catalog=BinaryLocator.BuildDoctorReport(refresh,out nextHidden);
                codexHiddenCatalog=nextHidden??J.Arr();
                fetched=DateTime.UtcNow;catalogStamp=curStamp;
                Sql("INSERT OR REPLACE INTO catalog VALUES('active',"+Q(Now())+","+Q(catalog.ToJson())+");");
            }else hits++;
            hiddenCodex=J.Parse(codexHiddenCatalog.ToJson());
            return J.Parse(catalog.ToJson()).Set("memory_hits",hits).Set("memory_misses",misses);
        }
    }
    static string FormatEffortList(J m){
        if(m==null||!m.Has("supported_efforts"))return "[]";
        return "["+string.Join(", ",m["supported_efforts"].AsArray().Select(e=>e.AsString()))+"]";
    }
    static J Agent(J a){
        string id=a.S("model").Trim().ToLowerInvariant(),effort=a.S("effort").Trim().ToLowerInvariant();
        Check(id.Length>0,"MISSING_MODEL");
        int at=id.LastIndexOf('@');
        if(at>=0){Check(effort==""||id.Substring(at+1)==effort,"EFFORT_CONFLICT");effort=id.Substring(at+1);id=id.Substring(0,at);}
#if TESTBRIDGE
        if((id=="test-codex"||id=="test-agy"||id=="test-dsh")&&effort=="low")return J.Obj().Set("backend",id.Substring(5)).Set("model",id).Set("effort",effort);
#endif
        bool onlyCodex=id.StartsWith("codex:");
        bool onlyAgy=id.StartsWith("agy:");
        bool onlyDsh=id.StartsWith("dsh:")||id.StartsWith("deepseek:");
        Check(!(onlyCodex&&onlyDsh)&&!(onlyAgy&&onlyDsh)&&!(onlyCodex&&onlyAgy),"UNKNOWN_MODEL");
        bool explicitPrefix=onlyCodex||onlyAgy||onlyDsh;
        id=Regex.Replace(id,"^(codex|agy|dsh|deepseek):","");
        J hiddenCodex;
        J snap=Catalog(false,out hiddenCodex);
        var matches=new List<Func<J>>();
        if(!onlyAgy&&!onlyDsh){
            J codex=snap["codex"];
            J m=codex["models"].AsArray().FirstOrDefault(x=>string.Equals(x.S("id"),id,StringComparison.OrdinalIgnoreCase));
            if(m==null&&hiddenCodex!=null)
                m=hiddenCodex.AsArray().FirstOrDefault(x=>string.Equals(x.S("id"),id,StringComparison.OrdinalIgnoreCase));
            if(m!=null){
                J codexMatch=m;
                matches.Add(delegate{
                    Check(codexMatch.Has("supported_efforts")&&codexMatch["supported_efforts"].AsArray().Any(e=>string.Equals(e.AsString(),effort,StringComparison.OrdinalIgnoreCase)),
                        "MISSING_OR_INVALID_EFFORT: "+id+" supported_efforts (low->high)="+FormatEffortList(codexMatch));
                    return J.Obj().Set("backend","codex").Set("model",codexMatch.S("id")).Set("effort",effort);
                });
            }
        }
        if(!onlyCodex&&!onlyDsh){
            J agy=snap["agy"];
            foreach(J m in agy["model_families"].AsArray()){
                string family=m.S("id");bool fixedTier=!m.GetBool("effort_configurable");
                string resolvedEffort=effort;
                if(family!=id){
                    if(fixedTier||!id.StartsWith(family+"-"))continue;
                    string tier=id.Substring(family.Length+1);
                    if(!m["supported_efforts"].AsArray().Any(e=>e.AsString()==tier))continue;
                    string tierCopy=tier;
                    J famMatch=m;string famId=family;
                    matches.Add(delegate{
                        Check(resolvedEffort==""||resolvedEffort==tierCopy,"EFFORT_CONFLICT");
                        Check(famMatch["supported_efforts"].AsArray().Any(e=>e.AsString()==tierCopy),
                            "MISSING_OR_INVALID_EFFORT: "+famId+" supported_efforts (low->high)="+FormatEffortList(famMatch));
                        return J.Obj().Set("backend","agy").Set("model",famId+"-"+tierCopy).Set("effort",tierCopy);
                    });
                    break;
                }
                J exactFam=m;string exactId=family;bool exactFixed=fixedTier;
                matches.Add(delegate{
                    string eff=exactFixed&&resolvedEffort==""?"default":resolvedEffort;
                    Check(exactFam["supported_efforts"].AsArray().Any(e=>e.AsString()==eff),
                        "MISSING_OR_INVALID_EFFORT: "+exactId+" supported_efforts (low->high)="+FormatEffortList(exactFam));
                    return J.Obj().Set("backend","agy").Set("model",exactFixed?exactId:exactId+"-"+eff).Set("effort",eff);
                });
                break;
            }
        }
        if(!onlyCodex&&!onlyAgy){
            J dsh=snap["dsh"];
            if(dsh!=null&&dsh.GetBool("installed")&&dsh["models"].AsArray().Any(x=>string.Equals(x.S("id"),id,StringComparison.OrdinalIgnoreCase))){
                J m=dsh["models"].AsArray().First(x=>string.Equals(x.S("id"),id,StringComparison.OrdinalIgnoreCase));
                matches.Add(delegate{
                    bool fixedDsh=!m.GetBool("effort_configurable",true);
                    string eff=fixedDsh&&effort==""?"default":effort;
                    Check(m.Has("supported_efforts")&&m["supported_efforts"].AsArray().Any(e=>string.Equals(e.AsString(),eff,StringComparison.OrdinalIgnoreCase)),
                        "MISSING_OR_INVALID_EFFORT: "+id+" supported_efforts (low->high)="+FormatEffortList(m));
                    return J.Obj().Set("backend","dsh").Set("model",m.S("id")).Set("effort",eff);
                });
            }
        }
        if(matches.Count==0)throw new ArgumentException("UNKNOWN_MODEL");
        Check(explicitPrefix||matches.Count==1,"AMBIGUOUS_MODEL_BACKEND: specify codex:, agy:, or dsh: prefix");
        return matches[0]();
    }
    static readonly List<J> Jobs=new List<J>();
    static bool IsActiveState(string s){return new[]{"queued","starting","running","recovering","stopping","validating","merging"}.Contains(s);}
    static bool Active(J j){return IsActiveState(j.S("status"));}
    static J Copy(J j){return J.Parse(j.ToJson());}
    static bool Same(string a,string b){return string.Equals(a,b,StringComparison.OrdinalIgnoreCase);}
    static J Find(J args,bool session=false){
        string id=args.GetString("job_id",args.S("invocation_id"));
        var q=(id==""?(IEnumerable<J>)Jobs:new[]{JobId(id)}.Where(x=>x!=null)).Where(j=>(id==""||id==j.S("job_id"))&&(!args.Has("workspace")||Same(j.S("workspace"),Workspace(args.S("workspace"))))&&(!args.Has("task_chain_id")||args.S("task_chain_id")==j.S("task_chain_id")));
        if(id==""&&session)return q.Where(j=>!Active(j)&&j.S("session_id")!="").Reverse().OrderByDescending(j=>j.S("finished_at_utc")).FirstOrDefault();
        return q.LastOrDefault();
    }
    static J Legacy(J args){
        var dir=Path.Combine(Workspace(args.S("workspace")),".bridge","invocations");
        string id=args.GetString("invocation_id",args.S("job_id"));
        if(Directory.Exists(dir)&&Same(BinaryLocator.ResolveRealPath(dir),dir)){
            foreach(var sub in new DirectoryInfo(dir).GetDirectories().OrderByDescending(d=>d.LastWriteTimeUtc)){
                if(!Regex.IsMatch(sub.Name,@"^\d{8}-\d{6}-[a-f0-9]{6}$")||(id!=""&&id!=sub.Name)||sub.Attributes.HasFlag(FileAttributes.ReparsePoint))continue;
                var file=new FileInfo(Path.Combine(sub.FullName,"result.json"));
                if(!file.Exists||file.Length>4194304||file.Attributes.HasFlag(FileAttributes.ReparsePoint))continue;
                J value;if(J.TryParse(Read(file.FullName),out value)&&value.Kind==JsonKind.Object&&(id!=""||value.S("session_id")!=""))return value.Set("legacy",true).Set("found",true);
            }
        }
        return Err("NOT_FOUND","No matching job").Set("found",false);
    }
    static J View(J j,bool details){
        var r=Copy(j).Set("found",true);
        if(Active(j))r.Set("elapsed_seconds",Math.Round(Age(j.S("started_at_utc")),1));
        else r.Set("success",j.S("status")=="completed");
        if(details){
            if(!Active(j))r.Set("response",Read(PathFor(j,"response.txt")));
            J delta;
            if(J.TryParse(Read(PathFor(j,"changes.json")),out delta))r.Set("changed_files",delta);
            r.Set("invocation_dir",Path.GetDirectoryName(PathFor(j,"response.txt")));
        }
        return r;
    }
    static J Status(J a,bool legacy){
        var j=Find(a,legacy);
        if(j==null)return legacy?Legacy(a):Err("NOT_FOUND","Unknown job").Set("found",false);
        if(a.GetInt("wait_seconds")>0&&Active(j))Monitor.Wait(Gate,1000*Math.Min(30,a.GetInt("wait_seconds")));
        var r=View(j,true);
        J ev=Events(j.S("job_id"),a.GetInt("after_seq"),a.GetInt("tail_lines",20),false);
        var lines=J.Arr();
        foreach(var e in ev.AsArray()){lines.Add(e.S("message"));r.Set("last_seq",e.GetInt("seq"));}
        return r.Set("events",ev).Set("recent_log_tail",lines);
    }
    static string Scope(J a){
        if(!a.Has("workspace")&&!a.Has("task_chain_id")&&!a.Has("status"))return "";
        string ws=a.Has("workspace")?Workspace(a.S("workspace")):"";
        return " AND id IN (SELECT id FROM job_index WHERE 1"+
            (ws==""?"":" AND ws="+Q(ws.ToUpperInvariant()))+
            (a.Has("task_chain_id")?" AND chain="+Q(a.S("task_chain_id")):"")+
            (a.Has("status")?" AND status="+Q(a.S("status")):"")+")";
    }
    [ThreadStatic] internal static string GuardedMutationWorkspaceRoot;
    [ThreadStatic] internal static J GuardedMutationTargetJob;
    [ThreadStatic] internal static bool PreMutationExitGuard;
    static void EnsureExitVerifiedForFileAction(J a,bool retireChain){
        string chainToRetire="",wsRoot="";
        lock(Gate){
            var t=Find(a);
            if(t!=null){
                wsRoot=t.S("root");
                if(retireChain&&!Active(t))chainToRetire=t.S("task_chain_id");
            }
        }
        if(chainToRetire!="")Retire(chainToRetire);
        WaitPendingRetirements(wsRoot,chainToRetire);
        lock(Gate){
            var t=Find(a);
            if(t!=null){
                AssertWorkspaceExitVerified(t.S("root"),t);
                GuardedMutationWorkspaceRoot=t.S("root");
                GuardedMutationTargetJob=t;
                PreMutationExitGuard=true;
            }
        }
    }
    static void ClearGuardedMutation(){
        GuardedMutationWorkspaceRoot=null;
        GuardedMutationTargetJob=null;
        PreMutationExitGuard=false;
    }
    static J Dispatch(string tool,J a){
        string action=a.S("action");
        if(tool=="bridge_project")return ProjectRpc(a);
        if(tool=="bridge_models"||tool=="bridge_list_models")return Catalog(a.GetBool("force_refresh"));
        if(tool=="bridge_submit"||tool=="bridge_start"||tool=="bridge_invoke")return Submit(a,tool);
        if(tool=="bridge_approval"&&(action=="approve"||action=="reject"))return Decide(a);
        if(tool=="bridge_artifacts"&&(action=="recovery_preview"||action=="close_recovery")){
            if(action=="close_recovery"){
                try{EnsureExitVerifiedForFileAction(a,true);return ReviewRecovery(a);}
                finally{ClearGuardedMutation();}
            }
            return ReviewRecovery(a);
        }
        if(tool=="bridge_artifacts"&&new[]{"undo","retry_merge","resolve","keep_current","discard","expand","propose"}.Contains(action)){
            try{EnsureExitVerifiedForFileAction(a,true);return ManageFiles(a);}
            finally{ClearGuardedMutation();}
        }
        if(tool=="bridge_system"&&action=="storage")return StorageReport();
        if(tool=="bridge_system"&&action=="usage")return UsageReport(a);
        if(tool=="bridge_system"&&action=="prune")Prune();
        if(tool=="bridge_system"&&action=="diagnostics")return Diagnostics();
        if(tool=="bridge_system"&&action=="verify_runtime"&&Settings.GetBool("use_configured_windows_sandbox",false))CheckCodexProfile(BinaryLocator.ResolveCodexBinary());
        if(new[]{"bridge_cancel","bridge_resume"}.Contains(tool)){
            string preChain="",preRoot="";
            lock(Gate){var t=Find(a);if(t!=null&&!Active(t)){preChain=t.S("task_chain_id");preRoot=t.S("root");}}
            if(preChain!="")Retire(preChain);
            if(preRoot!=""||preChain!="")WaitPendingRetirements(preRoot,preChain);
        }
        lock(Gate){
            if(new[]{"bridge_cancel","bridge_resume","bridge_status","bridge_artifacts"}.Contains(tool))Check(a.S("job_id")!="","MISSING_JOB_ID");
            if(tool=="bridge_context")Check(a.S("job_id")!=""||a.S("task_chain_id")!="","MISSING_CONTEXT_ID");
            var j=Find(a);
            var arr=J.Arr();
            switch(tool){
                case "bridge_status":case "bridge_poll":return Status(a,false);
                case "bridge_last_session":return Status(a,true);
                case "bridge_cancel":
                    Check(a.S("job_id")!=""&&j!=null,"JOB_NOT_FOUND");
                    return Cancel(j);
                case "bridge_resume":
                    Check(a.S("job_id")!=""&&j!=null,"JOB_NOT_FOUND");
                    return Resume(j,a,false);
                case "detach":
                    Check(j!=null,"JOB_NOT_FOUND");
                    if(Active(j)){j.Set("background",true);State(j,"background","Foreground wait ended. Monitor this job by ID.");}
                    return View(j,true).Set("started",true);
                case "bridge_list":case "bridge_approval":
                    foreach(var x in Jobs.AsEnumerable().Reverse().Where(x=>
                        (tool!="bridge_approval"||x.S("status")=="waiting_approval")&&
                        (!a.Has("status")||x.S("status")==a.S("status"))&&(!a.Has("task_chain_id")||x.S("task_chain_id")==a.S("task_chain_id"))&&
                        (!a.Has("workspace")||Same(Workspace(a.S("workspace")),x.S("workspace")))).Take(Math.Min(200,a.GetInt("limit",30))))arr.Add(View(x,false));
                    return J.Obj().Set("jobs",arr).Set("unread",Events("",0,10,true,Scope(a)));
                case "bridge_artifacts":
                    Check(j!=null&&a.Has("job_id"),"JOB_NOT_FOUND");
                    if(action=="preview")return Preview(j);
                    return View(j,true).Set("artifacts",J.Arr(Directory.GetFiles(Path.GetDirectoryName(PathFor(j,"input.json"))).Where(f=>!f.EndsWith("input.json")).Select(f=>J.Str(Path.GetFileName(f))).ToArray()));
                case "bridge_context":
                    Check(j!=null&&(a.Has("job_id")||a.Has("task_chain_id")),"JOB_NOT_FOUND");
                    if(action=="pin"||action=="unpin"){
                        foreach(var x in Jobs.Where(x=>x.S("task_chain_id")==j.S("task_chain_id")))Save(x.Set("pinned",action=="pin"));
                    }
                    if(action=="handoff"){Check(!Active(j)&&a.S("context").Length>0&&a.S("context").Length<=100000,"Missing summary or job still active");Atomic(PathFor(j,"context.json"),J.Parse(Read(PathFor(j,"context.json"))).Set("summary",Clean(a.S("context"))).Set("manual",true).Set("updated_at_utc",Now()).ToJson());}
                    foreach(var x in Jobs.Where(x=>x.S("task_chain_id")==j.S("task_chain_id")).Reverse().Take(30))
                        arr.Add(View(x,false).Set("context",Read(PathFor(x,"context.json"))));
                    return J.Obj().Set("history",arr).Set("task_chain_id",j.S("task_chain_id"));
                case "bridge_system":
                    if(action=="events")return J.Obj().Set("unread",Events("",a.GetInt("after_seq"),a.GetInt("limit",50),true,Scope(a)));
                    if(action=="ack"){
                        int seq=a.GetInt("event_seq");
                        Check(seq>0||a.Has("workspace")&&a.GetInt("through_seq")>0,"SPECIFY_EVENT_OR_WORKSPACE");
                        Sql("UPDATE events SET unread=0 WHERE "+(seq>0?"seq="+seq:"seq<="+a.GetInt("through_seq"))+Scope(a));
                        return J.Obj().Set("success",true);
                    }
                    return J.Obj().Set("bridge_version",Version).Set("executable",Exe).Set("use_configured_windows_sandbox",Settings.GetBool("use_configured_windows_sandbox",false)).Set("max_auto_repair_rounds",SettingNonNegative("max_auto_repair_rounds",2)).Set("notifications_enabled",false).Set("pid",Process.GetCurrentProcess().Id).Set("home",Home).Set("database",Sql("PRAGMA quick_check").First()).Set("active",Jobs.Count(Active)).Set("jobs",Jobs.Count).Set("login_recovery",loginState).Set("projects",Projects.Count).Set("authorized_projects",Projects.Values.Count(x=>x.GetBool("authorized"))).Set("codex",BinaryLocator.ResolveCodexBinary()).Set("codex_home",BinaryLocator.ResolveCodexHome()).Set("agy",BinaryLocator.ResolveAgyBinary()).Set("dsh",BinaryLocator.ResolveDshBinary()).Set("dsh_home",BinaryLocator.ResolveDshHome()).Set("unread",Events("",0,10,true));
                case "shutdown":Check(!Jobs.Any(Active),"ACTIVE_TASKS");shutdown=true;return J.Obj().Set("success",true);
                default:throw new InvalidOperationException("Unsupported tool");
            }
        }
    }

}
}
