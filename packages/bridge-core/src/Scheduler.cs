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

    static readonly HashSet<string> Owners=new HashSet<string>();
    static readonly HashSet<string> Stopping=new HashSet<string>();
    static readonly HashSet<string> Merging=new HashSet<string>();
    static string Workspace(string path){
        Check(!string.IsNullOrWhiteSpace(path)&&Regex.IsMatch(path,@"^[a-zA-Z]:[\\/]")&&Directory.Exists(path),"WORKSPACE_MUST_EXIST_LOCAL_ABSOLUTE");
        string real=BinaryLocator.ResolveRealPath(path).TrimEnd('\\','/');
        Check(real.Length>3&&!Overlap(real,Production?BaseDir:Home),"INVALID_WORKSPACE");
        return real;
    }
    static bool Overlap(string x,string y){return (x+"\\").StartsWith(y+"\\",StringComparison.OrdinalIgnoreCase)||(y+"\\").StartsWith(x+"\\",StringComparison.OrdinalIgnoreCase);}
    static string Root(string path){
        for(var d=new DirectoryInfo(path);d!=null;d=d.Parent){
            string p=Path.Combine(d.FullName,".git");if(File.Exists(p)||Directory.Exists(p))return d.FullName;
        }return path;
    }
    static bool Confirm(string message){
        if(InteractiveConfirm!=null){
            bool? user=InteractiveConfirm(message);
            if(user.HasValue)return user.Value;
        }
#if TESTBRIDGE
        return true;
#else
        if(!Environment.UserInteractive)return false;
        return System.Windows.Forms.MessageBox.Show(message,"Bridge v3.3 • 用户确认",System.Windows.Forms.MessageBoxButtons.YesNo,System.Windows.Forms.MessageBoxIcon.Warning,System.Windows.Forms.MessageBoxDefaultButton.Button2,System.Windows.Forms.MessageBoxOptions.DefaultDesktopOnly)==System.Windows.Forms.DialogResult.Yes;
#endif
    }
    static J Submit(J a,string tool,J project=null,J step=null){
        string mode=a.S("mode"),ws=Workspace(a.S("workspace")),prompt=a.S("prompt");
        Check(mode=="read-only"||mode=="write","INVALID_MODE");
        Check(!string.IsNullOrWhiteSpace(prompt)&&prompt.Length<=500000&&a.S("context").Length<=100000,"INVALID_PROMPT");
        int timeout=a.GetInt("timeout_seconds",Setting("timeout_seconds",3600));
        Check(timeout>0&&timeout<=86400,"INVALID_TIMEOUT");
        string requested=a.GetString("isolation","smart");
        string iso=requested=="smart"?(mode=="write"?"isolated":"shared"):requested;
        string target=a.S("target_file").Replace('\\','/');
        if(target!="")At(ws,target);
        var independent=a.Has("independent_files")?AllowedFiles(J.Obj().Set("allowed_files",a["independent_files"]),ws):J.Arr();
        var allowed=AllowedFiles(a,ws);
        if(a.Has("allowed_files")){
            Check(mode=="write"&&iso=="isolated","ALLOWLIST_REQUIRES_ISOLATION");
            Check(target==""||allowed.AsArray().Any(x=>Same(x.AsString(),target)),"TARGET_NOT_ALLOWED");
        }
        Check(iso=="shared"||iso=="isolated","INVALID_ISOLATION");
        Check(new[]{"auto","sync","async"}.Contains(a.GetString("execution","auto")),"INVALID_EXECUTION");
        string key=a.S("request_id"),session=a.S("session_id"),chain=a.S("task_chain_id");
        Check(key.Length<=128 && (chain==""||Regex.IsMatch(chain,"^[0-9a-f]{32}$")),"INVALID_ID");
        Check(session==""||Regex.IsMatch(session,"^[a-zA-Z0-9][a-zA-Z0-9_-]{4,150}$"),"INVALID_SESSION");
        Check(project!=null||!key.StartsWith("project:",StringComparison.OrdinalIgnoreCase),"RESERVED_REQUEST_ID");
        var j=project==null?Agent(a):Copy(project[step.S("role")]);string backend=j.S("backend");
        string fingerprint=Hash(J.Arr(backend,ws,j.S("model"),j.S("effort"),mode,prompt,chain,session,a.S("context"),iso,timeout.ToString(),a.S("allow_concurrent_write"),a.S("require_changes"),target,requested).ToJson());
        string legacyFingerprint=Hash(J.Arr(ws,j.S("model"),j.S("effort"),mode,prompt,chain,session,a.S("context"),iso,timeout.ToString(),a.S("allow_concurrent_write"),a.S("require_changes"),target,requested).ToJson());
        if(a.Has("independent_files")){fingerprint=Hash(fingerprint+independent.ToJson());legacyFingerprint=Hash(legacyFingerprint+independent.ToJson());}
        if(a.Has("allowed_files")){fingerprint=Hash(fingerprint+allowed.ToJson());legacyFingerprint=Hash(legacyFingerprint+allowed.ToJson());}
        bool overrideLock=mode=="write"&&a.GetBool("allow_concurrent_write")&&iso=="shared";
        if(overrideLock)Check(Confirm("允许同一工作区并发写入？\n"+ws+"\n"+Cut(Clean(prompt),250)),"CONCURRENT_WRITE_NOT_APPROVED");
        string wsRoot=Root(ws);
        if(mode=="write")WaitPendingRetirements(wsRoot,chain);
        lock(Gate){
            Check(!shutdown,"SERVICE_STOPPING");
            if(mode=="write")AssertWorkspaceExitVerified(wsRoot);
            var prior=RequestId(key);
            if(prior!=null){
                bool fpMatch=prior.S("fingerprint")==fingerprint||(prior.S("backend")==backend&&prior.S("fingerprint")==legacyFingerprint);
                Check(fpMatch,"REQUEST_ID_CONFLICT");
                return View(prior,true).Set("started",true).Set("deduplicated",true);
            }
            if(session!=""){
                prior=Jobs.LastOrDefault(x=>x.S("backend")==backend&&x.S("session_id")==session);
                if(prior==null){
                    var old=Legacy(J.Obj().Set("workspace",ws));
                    Check(old.S("session_id")==session&&Same(old.S("workspace"),ws)&&old.S("mode")==mode&&old.S("backend")==backend,"UNBOUND_SESSION");
                }else{
                    Check(Same(prior.S("workspace"),ws)&&prior.S("mode")==mode&&prior.S("model")==j.S("model")&&prior.S("effort")==j.S("effort")&&(chain==""||chain==prior.S("task_chain_id")),"SESSION_SCOPE_MISMATCH");
                    chain=prior.S("task_chain_id");
                    if(prior.S("dsh_session_cwd")!="")j.Set("dsh_session_cwd",prior.S("dsh_session_cwd"));
                }
            }
            prior=Jobs.LastOrDefault(x=>x.S("task_chain_id")==chain);
            if(chain!="")Check(prior!=null&&Same(prior.S("workspace"),ws),"CHAIN_SCOPE_MISMATCH");
            if(chain=="")chain=ID();
            string summary=Clean(a.S("context"));
            if(prior!=null)j.Set("predecessor",prior.S("job_id"));
            string id=ID();
            j.Set("job_id",id).Set("task_chain_id",chain).Set("context_version",prior==null?1:prior.GetInt("context_version")+1)
             .Set("mode",mode).Set("workspace",ws).Set("root",Root(ws)).Set("session_id",session).Set("requested_session",session!="")
             .Set("agent",backend+"("+j.S("model")+"@"+j.S("effort")+")")
             .Set("request_id",key).Set("fingerprint",fingerprint).Set("created_at_utc",Now()).Set("timeout_seconds",timeout)
             .Set("isolation",iso).Set("policy",requested).Set("target_file",target).Set("concurrent",overrideLock).Set("foreground_seconds",Math.Min(800,Setting("foreground_seconds",180)))
             .Set("require_changes",a.GetBool("require_changes"))
             .Set("background",tool=="bridge_start"||a.S("execution")=="async").Set("cache_hit_rate","unavailable");
            if(a.Has("independent_files"))j.Set("independent_files",independent);
            if(a.Has("allowed_files"))j.Set("allowed_files",allowed);
            else if(mode=="write"&&iso=="isolated"&&target!="")j.Set("allowed_files",J.Arr(target));
            if(project!=null)j.Set("project_id",project.S("id")).Set("project_revision",project.GetInt("revision")).Set("step_id",step.S("id")).Set("declared_risk",step.S("risk"));
            Atomic(PathFor(j,"input.json"),J.Obj().Set("prompt",prompt).Set("context",summary).Set("caller_context",summary).ToJson());
            var initCtx=J.Obj().Set("summary",summary).Set("version",j.GetInt("context_version"));
            if(summary!="")initCtx.Set("authorized_boundary",true);
            Atomic(PathFor(j,"context.json"),initCtx.ToJson());
            if(project!=null)step.Set("job_id",id);
            State(j,"queued","Accepted");IndexJob(j);Enqueue(j);
            return View(j,false).Set("started",true);
        }
    }
    static bool Blocks(J x,J j){
        if(x==j)return false;
        if(x.GetBool("exit_unverified")&&x.S("mode")=="write"&&j.S("mode")=="write"&&Overlap(x.S("root"),j.S("root")))return true;
        if(!Active(x))return false;
        if(x.S("task_chain_id")==j.S("task_chain_id"))return true;
        if(x.S("mode")!="write"||j.S("mode")!="write"||!Overlap(x.S("root"),j.S("root")))return false;
        return !j.GetBool("concurrent")&&(j.S("policy")=="smart"&&x.S("policy")=="smart"||j.S("isolation")!="isolated"||x.S("isolation")!="isolated");
    }
    static bool Ready(J j){
        if(IsSettingsBootCorrupt())return false;
        if(j.GetBool("exit_unverified"))return false;
        if(j.S("mode")=="write"&&(RetiringWorkspaces.Keys.Any(r=>Overlap(r,j.S("root")))||Jobs.Any(x=>x.GetBool("exit_unverified")&&x.S("mode")=="write"&&Overlap(x.S("root"),j.S("root")))))return false;
        if(j.S("project_id")!=""&&(!Granted(j)||!CanDispatch(ProjectOf(j))))return false;
        if(Owners.Count>=Slots())return false;
        foreach(var x in Pending){
            if(x==j)break;
            if(Blocks(x,j))return false;
        }
        return !Jobs.Any(x=>Owners.Contains(x.S("job_id"))&&Blocks(x,j));
    }
    static readonly List<J> Pending=new List<J>();
    static void Enqueue(J j){
        Check(!j.GetBool("exit_unverified"),"PROCESS_EXIT_UNVERIFIED");
        j.Set("queue_seq",DateTime.UtcNow.Ticks.ToString());Save(j);
        Pending.Add(j);Schedule();
    }
    static void Schedule(){
        foreach(var j in FairQueue()){
            if(!Active(j)){Pending.Remove(j);continue;}
            if(!Ready(j))continue;
            Pending.Remove(j);Owners.Add(j.S("job_id"));
            j.Set("started_at_utc",Now()).Set("finished_at_utc","");
            State(j,"starting","Starting worker");
            Task.Factory.StartNew(()=>{
                try{Run(j);}
                catch(Exception e){
                    lock(Gate){
                        try{State(j,"interrupted","Worker stopped. Inspect checkpoint before resuming. "+Clean(e.Message));}catch{j.Set("status","interrupted");}
                    }
                }finally{
                    lock(Gate){
                        string id=j.S("job_id");
                        Merging.Remove(id);Owners.Remove(id);Stopping.Remove(id);
                        last=DateTime.UtcNow;Monitor.PulseAll(Gate);Schedule();TickProjects();
                    }
                }
            },TaskCreationOptions.LongRunning);
        }
    }
    static J Cancel(J j){
        if(!Active(j)){
            if(j.GetBool("exit_unverified"))return Err("PROCESS_EXIT_UNVERIFIED","Process tree exit was not verified; inspect active OS processes before cancelling");
            if(j.GetBool("recovery_required")||j.GetBool("delivery_pending"))return Err("RECOVERY_PENDING","Check committed files before making changes");
            if(new[]{"waiting_approval","interrupted","budget_hold","held","conflict","timed_out","failed"}.Contains(j.S("status"))){
                j.Set("cancelled",true).Set("pending_merge",false).Set("repair_pending",false).Set("budget_merge",false);
                State(j,"cancelled","Pending continuation cancelled");SyncStep(j);
                return View(j,false).Set("already_finished",false).Set("cancelled",true);
            }
            return View(j,false).Set("already_finished",true).Set("cancelled",j.S("status")=="cancelled");
        }
        if(j.S("phase")=="committing"||j.GetBool("delivery_pending"))return Err("MERGE_IN_PROGRESS","Atomic apply already in progress. Inspect final status.");
        if(j.S("status")=="queued"){Pending.Remove(j);State(j,"cancelled","Cancelled before launch");Schedule();}
        else{
            Stopping.Add(j.S("job_id"));State(j,"stopping","Waiting for process exit");
            var wait=Stopwatch.StartNew();
            while(Active(j)&&wait.ElapsedMilliseconds<6000)Monitor.Wait(Gate,100);
        }
        return View(j,false).Set("cancelled",j.S("status")=="cancelled");
    }
    static string ApprovalStamp(J j){
        return Hash(J.Arr(j.S("review_hash"),j.S("reviewed_candidate"),j.S("updated_at_utc"),
            j.Has("review")?j["review"].ToJson():"",j.GetBool("pending_merge").ToString()).ToJson());
    }
    static J Decide(J a){
        J j;string question,stamp,chainToRetire="",wsRoot="";
        lock(Gate){
            j=Find(a);Check(j!=null&&a.Has("job_id")&&j.S("status")=="waiting_approval","NOT_WAITING_APPROVAL");
            chainToRetire=j.S("task_chain_id");wsRoot=j.S("root");
        }
        if(chainToRetire!="")Retire(chainToRetire);
        WaitPendingRetirements(wsRoot,chainToRetire);
        lock(Gate){
            j=Find(a);Check(j!=null&&a.Has("job_id")&&j.S("status")=="waiting_approval","NOT_WAITING_APPROVAL");
            AssertWorkspaceExitVerified(j.S("mode")=="write"?j.S("root"):"",j);
            if(a.S("action")=="approve"&&!j.GetBool("pending_merge"))
                Check(!string.IsNullOrWhiteSpace(a.S("prompt")),"Provide explicit resume instructions after reviewing checkpoint.");
            CheckFileControl(j,a);CheckProjectContinuation(j);
            stamp=ApprovalStamp(j);
            question=(j.Has("review")?Cut(j["review"].ToJson(),6000)+"\n":"")+"任务 "+j.S("job_id")+"\n"+j.S("workspace")+"\n"+j.S("message")+"\n"+Cut(Clean(a.S("prompt")),500)+"\n确认 "+a.S("action")+"？权限边界不自动扩大。";
        }
        Check(Confirm(question),"USER_CONFIRMATION_REQUIRED");
        if(chainToRetire!="")Retire(chainToRetire);
        WaitPendingRetirements(wsRoot,chainToRetire);
        lock(Gate){
            Check(j.S("status")=="waiting_approval"&&stamp==ApprovalStamp(j),"APPROVAL_EXPIRED");
            AssertWorkspaceExitVerified(j.S("mode")=="write"?j.S("root"):"",j);
            CheckFileControl(j,a);CheckProjectContinuation(j);
            if(a.S("action")=="approve"&&ProjectOf(j)!=null)Check(CanDispatch(ProjectOf(j)),"RECLAIM_OR_CONTINUE_BEFORE_APPROVAL");
            J result;
            if(a.S("action")=="reject"){State(j,"cancelled","Rejected by user");result=View(j,false);}
            else if(j.GetBool("pending_merge"))result=QueueMerge(j,j.S("review_hash"));
            else result=Resume(j,a,true);
            Sql("INSERT INTO approvals VALUES("+Q(j.S("job_id"))+","+Q(Now())+","+Q(a.S("action"))+","+Q(Cut(Clean(a.S("prompt")),500))+");");
            return result;
        }
    }
    static J Resume(J j,J args,bool approval){
        AssertWorkspaceExitVerified(j.S("mode")=="write"?j.S("root"):"",j);
        CheckFileControl(j,args);CheckProjectContinuation(j);
        // P1-R4-01 & P1-R5-01: Allow explicit manual resume for standalone historical jobs held strictly due to corrupt boot settings
        // once settings are repaired and restarted, EXCEPT queued local_merge jobs (which must recover via bridge_artifacts retry_merge with 0 model calls).
        bool bootHeldStandalone=j.S("status")=="held"&&j.GetBool("boot_corrupt_held")&&!j.GetBool("boot_corrupt_local_merge")&&!j.GetBool("local_merge")&&string.IsNullOrEmpty(j.S("project_id"))&&!IsSettingsBootCorrupt();
        Check(approval||bootHeldStandalone||new[]{"interrupted","conflict","timed_out","failed"}.Contains(j.S("status")),"NOT_RESUMABLE");
        Check(!string.IsNullOrWhiteSpace(args.S("prompt")),"Provide explicit resume instructions after reviewing checkpoint.");
        Check(!Owners.Contains(j.S("job_id"))&&!j.GetBool("delivery_pending"),"JOB_BUSY");
        Check(!j.GetBool("has_unmerged")||j.GetBool("snapshot_ready"),"INCOMPLETE_SNAPSHOT: inspect the copy and submit a fresh task");
        Check(Same(Workspace(j.S("workspace")),j.S("workspace")),"WORKSPACE_CHANGED");
        Check(!j.GetBool("recovery_required")&&!File.Exists(PathFor(j,"journal.json")),"RECOVERY_PENDING");
        string file=PathFor(j,"input.json");
        var input=J.Parse(Read(file));
        input.Set("prompt",Cut(input.S("prompt"),400000)+"\n已完成的部分不要重做。先核对当前目录与任务检查点，再按以下指示继续。\n"+Cut(args.S("prompt"),100000));
        Atomic(file,input.ToJson());
        string previous=PathFor(j,"attempts\\"+ID());
        Directory.CreateDirectory(previous);
        foreach(var name in new[]{"response.txt","changes.json","checkpoint.json","delta.json"}){
            var original=PathFor(j,name);
            if(File.Exists(original))File.Move(original,Path.Combine(previous,name));
        }
        j.Set("diff_complete",false).Set("changed_files_total",0).Set("local_merge",false).Set("choices",J.Obj()).Set("conflicts",J.Arr()).Set("repair_pending",false).Set("budget_merge",false).Set("review_seen",false).Set("approval_hash","").Set("pending_merge",false)
            .Set("validation","").Set("repair_rounds",0).Set("tool_warning",false).Set("usage_incomplete",false).Set("cache_hit_rate","unavailable").Set("error_code","").Set("boot_corrupt_held",false)
            .Set("input_tokens",J.Null()).Set("cached_tokens",J.Null()).Set("output_tokens",J.Null());
        j.Set("resumes",j.GetInt("resumes")+1).Set("timed_out",false).Set("cancelled",false);
        if(!approval)j.Set("spent",0);
        State(j,"queued","Resume requested");Enqueue(j);
        return View(j,false).Set("started",true);
    }
    static void CheckStop(J j,Stopwatch watch){
        lock(Gate){
            if(j.S("mode")=="write")AssertWorkspaceExitVerified(j.S("root"),j);
            if(Stopping.Contains(j.S("job_id")))throw new OperationCanceledException();
            if(j.S("project_id")!=""&&!Granted(j))throw new OperationCanceledException();
            if(watch.Elapsed.TotalSeconds+j.GetInt("spent")>=j.GetInt("timeout_seconds"))throw new TimeoutException();
        }
    }
    static void Stage(J j,string phase){
        lock(Gate){
            if(Stopping.Contains(j.S("job_id")))throw new OperationCanceledException();
            j.Set("quiet_alert",false);State(j,phase,phase);
        }
    }
    static string ExpectedRunDir(J j){
        return j.S("mode")=="write"&&j.S("isolation")=="isolated"?PathFor(j,"copy"):j.S("workspace");
    }
    static bool CanResumeNatively(J j,string dir){
        string sid=j.S("session_id");
        if(sid=="")return false;
        if(j.S("backend")=="dsh")return j.S("dsh_session_cwd")!=""&&string.Equals(j.S("dsh_session_cwd"),dir,StringComparison.Ordinal);
        return true;
    }
    static void BindContext(J j){
        string runDir=ExpectedRunDir(j);
        if(j.S("predecessor")==""){
            if(j.S("backend")=="dsh"&&j.S("session_id")!=""&&!CanResumeNatively(j,runDir))
                lock(Gate){j.Set("session_id","");Save(j);}
            return;
        }
        lock(Gate){
            var prior=JobId(j.S("predecessor"));
            Check(prior!=null&&prior.S("status")=="completed"&&prior.S("last_undo_utc")=="","PREDECESSOR_NOT_COMPLETED: inspect earlier job first");
            bool nativeResume=CanResumeNatively(j,runDir);
            bool same=prior.S("backend")==j.S("backend")&&nativeResume&&j.S("session_id")==prior.S("session_id");
            if(!nativeResume&&j.S("backend")=="dsh"&&j.S("session_id")!=""){
                j.Set("session_id","");Save(j);
            }
            j.Set("context_mode",same?"incremental":"handoff");
            string file=PathFor(j,"input.json");
            var input=J.Parse(Read(file));
            var c=J.Parse(Read(PathFor(prior,"context.json")));
            string delta="\n前序差异 "+c.S("changes");
            string callerCtx=input.Has("caller_context")?input.S("caller_context"):input.S("context");
            bool sameBackend=prior.S("backend")==j.S("backend");
            bool dshCross=!sameBackend&&(prior.S("backend")=="dsh"||j.S("backend")=="dsh");
            bool hasAuthorizedSummary=callerCtx!=""||c.GetBool("manual")||c.GetBool("authorized_boundary");
            if(hasAuthorizedSummary||dshCross){
                string authorizedBase=callerCtx!=""?callerCtx:(c.GetBool("manual")||c.GetBool("authorized_boundary"))?c.S("summary"):"";
                // R07 / B06: Propagate authorized_boundary across multi-hop chains and forbid un-authorized cross-backend outcome/changes expansion.
                // Only supplement same-backend native-session fallback when the caller explicitly requested session_id continuation.
                string effectiveCtx=authorizedBase;
                if(!same&&sameBackend&&j.GetBool("requested_session")){
                    effectiveCtx=Cut(authorizedBase,92000)+"\n前序结果 "+Cut(c.S("outcome"),1500)+Cut(delta,3000);
                    effectiveCtx=Cut(effectiveCtx,100000);
                }
                Atomic(file,input.Set("caller_context",callerCtx).Set("context",effectiveCtx).ToJson());
                string ctxExisting=PathFor(j,"context.json");
                var nextCtxObj=J.Parse(Read(ctxExisting)).Set("summary",authorizedBase).Set("predecessor",prior.S("job_id"));
                if(hasAuthorizedSummary)nextCtxObj.Set("authorized_boundary",true);
                Atomic(ctxExisting,nextCtxObj.ToJson());
                Save(j);
                return;
            }
            // Preserves byte-identical v3.3.1 queued legacy codex<->agy chain contract (Transactions.cjs:107-110) when no explicit boundary was set
            string summary=c.S("summary");
            if(!same)summary=Cut(summary,92000)+"\n前序结果 "+c.S("outcome")+delta;
            else summary=delta;
            Atomic(file,input.Set("context",summary).ToJson());
            string ctx=PathFor(j,"context.json");
            Atomic(ctx,J.Parse(Read(ctx)).Set("summary",same?c.S("summary"):summary).Set("predecessor",prior.S("job_id")).ToJson());
            Save(j);
        }
    }
    static void Run(J j){
        var watch=Stopwatch.StartNew();string id=j.S("job_id");
        string end="failed",msg="Execution failed",errorCode="";Snapshot snap=null;
        try{
            CheckStop(j,watch);
            if(j.S("mode")=="write"){
                Retire(j.S("task_chain_id"));
                WaitPendingRetirements(j.S("root"),j.S("task_chain_id"));
                lock(Gate)AssertWorkspaceExitVerified(j.S("root"),j);
            }
            BindContext(j); 
            if(j.S("project_id")!="")BindProject(j);
            snap=Prepare(j,watch);
            if(j.GetBool("local_merge")||j.GetBool("repair_pending")){
                lock(Gate){
                    if(j.GetBool("boot_corrupt_held")||j.GetBool("boot_corrupt_local_merge"))
                        j.Set("boot_corrupt_held",false).Set("boot_corrupt_local_merge",false);
                }
                Stage(j,"validating");end="completed";msg="Revalidated local result";
            }else{
            Stage(j,"running");
            var input=J.Parse(Read(PathFor(j,"input.json")));
            string prompt="# 跨模型委托任务 (Antigravity <-> Codex Bridge)\n当前目录为授权项目。仅在该目录内独立完成任务。不可调用任何桥接工具或转派，不得访问任何凭据、密钥，不得提交、推送、扩大授权或操作其他项目。"+
                (j.S("mode")=="read-only"?"严格只读。禁止修改文件和外部状态。":"允许在当前目录内编辑业务文件并验证。")+
                "如必须额外授权或缺少登录，停止并以 [APPROVAL_REQUIRED] 开头说明具体需求。\n"+
                (j.Has("allowed_files")?"仅修改这些相对路径 "+j["allowed_files"].ToJson()+"\n":"")+
                (input.S("context")==""?"":"相关背景（仅供参考）\n"+input.S("context")+"\n")+"当前任务\n"+input.S("prompt");
            Outcome result=null;
            for(int attempt=0;;attempt++){
                CheckStop(j,watch);
                result=Execute(j,snap.Dir,prompt,watch,attempt==0?"execute":"retry");
                if(result.Ok||result.Approval||!result.Transient||attempt>=Setting("read_retries",2)||j.S("mode")=="write"&&result.Sent)break;
                Stage(j,"recovering");Event(j,"retry","Retrying transient failure");
                for(int t=0;t<(attempt+1)*10;t++){CheckStop(j,watch);Thread.Sleep(100);}
                Stage(j,"running");
            }
            Atomic(PathFor(j,"response.txt"),Clean(result.Text));
            lock(Gate){
                if(result.Session!="")j.Set("session_id",result.Session);
                bool initUsageOk=result.Input>=0&&result.Output>=0;
                bool initCacheOk=initUsageOk&&result.Cached>=0;
                j.Set("usage_incomplete",!initCacheOk);
                j.Set("cache_hit_rate",initCacheOk?result.Rate:"unavailable").Set("backend_ms",result.Ms);
                if(result.Input>=0)j.Set("input_tokens",result.Input);
                if(result.Cached>=0)j.Set("cached_tokens",result.Cached);
                if(result.Output>=0)j.Set("output_tokens",result.Output);
            }
            CheckStop(j,watch);
            if(result.Approval){end="waiting_approval";msg=Cut(Clean(result.Text+" "+result.Error),400);}
            else if(result.Ok){
                Stage(j,"validating");
                end="completed";msg="Completed";
            }else {msg=Cut(Clean(result.Error),700);errorCode=ExtractControlledErrorCode("BACKEND_FAILED",msg);if(j.S("mode")=="write"&&result.Sent)end="interrupted";}
            }
        }catch(PausedWork){end="held";msg="Paused before model call";snap=null;}
        catch(QuotaException){end="budget_hold";msg="Budget exhausted before model call";errorCode="BUDGET_EXHAUSTED";snap=null;}
        catch(OperationCanceledException){end="cancelled";msg="Stopped";}
        catch(TimeoutException){end="timed_out";msg="Execution deadline reached";errorCode="EXECUTION_TIMEOUT";}
        catch(BridgeException be){
            errorCode=be.Code;msg=Clean(be.Message);
            if(be.Code=="BACKEND_NOT_INSTALLED"||be.Code=="TRUSTED_DSH_BINARY_UNAVAILABLE"){
                end="failed";
                if(snap!=null){
                    if(snap.Isolated&&j.GetInt("resumes")==0){
                        CleanCopy(snap.Dir);
                        lock(Gate){j.Set("has_unmerged",false).Set("has_copy",false).Set("copy","");}
                    }
                    snap=null;
                }
            }else if(j.S("mode")=="write"&&snap!=null)end="interrupted";
        }
        catch(Exception e){msg=Clean(e.Message);errorCode=ExtractControlledErrorCode("EXECUTION_FAILED",msg);if(j.S("mode")=="write"&&snap!=null)end="interrupted";}
        try{
            if(snap!=null&&!j.GetBool("exit_unverified")){
                if(j.S("mode")=="write"){GuardedMutationWorkspaceRoot=j.S("root");GuardedMutationTargetJob=j;PreMutationExitGuard=false;}
                try{Collect(j,snap,watch,ref end,ref msg);}
                finally{ClearGuardedMutation();}
                if(end!="completed"&&end!="cancelled"&&end!="held"&&end!="waiting_approval"&&errorCode=="")
                    errorCode=ExtractControlledErrorCode("VALIDATION_FAILED",msg);
            }
        }catch(Exception e){
            if(e is PausedWork){end="held";j.Set("local_merge",!j.GetBool("repair_pending"));}
            else if(e is QuotaException){end="budget_hold";errorCode="BUDGET_EXHAUSTED";j.Set("budget_merge",!j.GetBool("repair_pending"));}
            else if(end!="cancelled"&&end!="timed_out")end=e is OperationCanceledException?"cancelled":e is TimeoutException?"timed_out":"conflict";
            msg=Clean(e.Message);
            if(e is BridgeException)errorCode=((BridgeException)e).Code;
            else if(e is TimeoutException)errorCode="EXECUTION_TIMEOUT";
            else if(!(e is PausedWork)&&!(e is OperationCanceledException)&&!(e is QuotaException))errorCode=ExtractControlledErrorCode("DELIVERY_ERROR",msg);
            lock(Gate){
                if(snap.Isolated)j.Set("has_unmerged",!j.GetBool("delivery_pending"));
                else {end="interrupted";msg="SHARED_WORKSPACE_MAY_HAVE_CHANGED "+msg;if(errorCode=="")errorCode="SHARED_WORKSPACE_MAY_HAVE_CHANGED";}
            }
        }
        lock(Gate){
            if(j.GetBool("delivery_pending")&&!j.GetBool("recovery_required"))end="completed";
            if(j.GetBool("exit_unverified")){Stopping.Remove(id);end="interrupted";msg="PROCESS_EXIT_UNVERIFIED";errorCode="PROCESS_EXIT_UNVERIFIED";}
            else if(Stopping.Remove(id)&&end!="completed"){end="cancelled";msg="Cancellation confirmed";errorCode="";}
            Merging.Remove(id);
            if(end!="completed")Retire(j.S("task_chain_id"));
            if(end=="completed"||end=="cancelled"||end=="held")j.Set("error_code","");
            else if(errorCode!="")j.Set("error_code",errorCode);
            j.Set("cancelled",end=="cancelled").Set("timed_out",end=="timed_out").Set("duration_seconds",Math.Round(watch.Elapsed.TotalSeconds,2)).Set("spent",j.GetInt("spent")+(int)watch.Elapsed.TotalSeconds);
            try{
                Atomic(PathFor(j,"checkpoint.json"),Copy(j).Set("status",end).Set("message",msg).ToJson());
                var ctx=J.Parse(Read(PathFor(j,"context.json")));
                Atomic(PathFor(j,"context.json"),ctx.Set("status",end).Set("outcome",Cut(Clean(Read(PathFor(j,"response.txt"))),1500)).Set("changes",Cut(Read(PathFor(j,"changes.json")),3000)).ToJson());
            }catch(Exception e){msg+=" Checkpoint warning: "+e.Message;}
            State(j,end,msg);
            Monitor.PulseAll(Gate);
        }
    }

}
}
