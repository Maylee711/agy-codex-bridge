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

    static readonly Dictionary<string,J> Projects=new Dictionary<string,J>();
    static List<J> Nodes(J p){return p["steps"].AsArray();}
    static J Step(J p,string id){return Nodes(p).SingleOrDefault(x=>x.S("id")==id);}
    static J JobOf(J n){return JobId(n.S("job_id"));}
    static J ProjectOf(J j){J p;return Projects.TryGetValue(j.S("project_id"),out p)?p:null;}
    static bool ProjectProtected(J j){
        J p=ProjectOf(j);
        return p!=null&&p.S("state")!="completed"&&p.S("state")!="revoked";
    }
    // A confirmation can outlive a client RPC. Freeze independently of ordinary pause.
    static readonly HashSet<string> ConfirmingRevoke=new HashSet<string>();
    static bool Granted(J j){
        var p=ProjectOf(j);
        return p!=null&&p.GetBool("authorized")&&p.GetInt("revision")==j.GetInt("project_revision")&&
            Step(p,j.S("step_id"))!=null&&!Step(p,j.S("step_id")).GetBool("invalidated")&&Step(p,j.S("step_id")).S("job_id")==j.S("job_id");
    }
    static void CheckProjectContinuation(J j){
        if(j.S("project_id")=="")return;
        var p=ProjectOf(j);
        Check(p!=null&&Granted(j)&&CanDispatch(p)&&!ConfirmingRevoke.Contains(p.S("id")),"PROJECT_NOT_AUTHORIZED_OR_PAUSED");
    }
    static bool Claimed(J p){return p.S("lease")!=""&&Age(p.S("lease_at"))<Setting("handoff_seconds",120);}
    static bool CanDispatch(J p){
        return p.GetBool("authorized")&&!p.GetBool("freeze")&&!p.GetBool("paused")&&
            (p.GetBool("background")&&!Claimed(p)||Claimed(p)&&p.GetBool("foreground_run"));
    }
    static void Persist(J p,string kind="",string message="",string extraSql=""){
        string id=p.S("id");
        p.Set("updated",Now());
        string sql="INSERT OR REPLACE INTO projects VALUES("+Q(id)+","+Q(p.ToJson())+");";
        if(kind!=""){
            sql+="INSERT INTO project_events(project,ts,kind,body) VALUES("+Q(id)+","+Q(Now())+","+Q(kind)+","+Q(Cut(Clean(message),1500))+");";
            sql+="DELETE FROM project_events WHERE project="+Q(id)+" AND seq NOT IN (SELECT seq FROM project_events WHERE project="+Q(id)+" ORDER BY seq DESC LIMIT 1000);";
        }
        Tx(sql+extraSql);Projects[id]=p;
        if(kind!=""&&new[]{"completed","needs_attention","budget","paused","revoked","waiting_approval"}.Contains(kind)&&Settings.GetBool("notifications",true))Notice(id,kind);
    }
    static void LoadProjects(){
        foreach(var body in Sql("SELECT body FROM projects")){
            var p=J.Parse(body);
            Projects.Add(p.S("id"),p);
        }
    }
    static void RestoreProjects(){
        foreach(var p in Projects.Values.ToArray()){
            p.Set("lease","").Set("foreground_run",false);
            if(p.GetBool("authorized")&&(!p.GetBool("background")||!p.GetBool("auto_restore"))){
                p.Set("paused",true).Set("state","paused");
                Persist(p,"paused","Service restarted. Confirm continuation.");
            }
        }
        foreach(var p in Projects.Values.ToArray()){
            foreach(var n in Nodes(p)){
                var match=RequestId(RequestKey(p,n));
                if(match!=null&&n.S("job_id")=="")n.Set("job_id",match.S("job_id"));
            }
        }
        foreach(var j in Jobs.Where(x=>x.S("project_id")!=""&&x.S("status")=="queued")){
            if(!Granted(j)||!CanDispatch(ProjectOf(j)))State(j,"held","Waiting for project continuation");
        }
    }
    static string RequiredText(J a,string name,int max){
        var x=a.S(name).Trim();Check(x!=""&&x.Length<=max,"INVALID_"+name.ToUpperInvariant());
        Check(Clean(x)==x,"REMOVE_CREDENTIALS_FROM_"+name.ToUpperInvariant());return x;
    }
    static int NumberBound(J s,string key,int fallback,int max){
        int n=s.GetInt(key,fallback);Check(n>0&&n<=max,"INVALID_"+key.ToUpperInvariant());return n;
    }
    static J ArrayOf(IEnumerable<string> s){return J.Arr(s.Select(x=>J.Str(x)).ToArray());}
    static IEnumerable<string> Needs(J node){return node["needs"].AsArray().Select(x=>x.AsString());}
    static J NormalizePlan(J s,string ws){
        Check(s!=null&&s.Kind==JsonKind.Object&&s.Has("main")&&s.Has("steps"),"SPEC_MAIN_AND_STEPS_REQUIRED");
        string goal=RequiredText(s,"goal",500);
        var main=Agent(s["main"]);var peer=s.Has("peer")?Agent(s["peer"]):null;
        Check(peer==null||peer.S("backend")!=main.S("backend"),"CROSS_REVIEW_REQUIRES_DIFFERENT_BACKENDS");
        var steps=s["steps"].AsArray();
        Check(steps.Count>=1&&steps.Count<=48&&s.ToJson().Length<=120000,"INVALID_PLAN_SIZE");
        var ids=new HashSet<string>();
        var graph=J.Arr();
        foreach(var a in steps){
            string id=a.S("id"),mode=a.S("mode"),role=a.GetString("role","main"),risk=a.GetString("risk","auto");
            Check(Regex.IsMatch(id,@"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,47}\z")&&ids.Add(id),"INVALID_OR_DUPLICATED_STEP");
            Check(mode=="write"||mode=="read-only","INVALID_STEP_MODE");
            Check(role=="main"||role=="peer"&&peer!=null,"STEP_MODEL_NOT_AUTHORIZED");
            Check(risk=="high"||risk=="auto","INVALID_RISK");
            string kind=a.GetString("kind","task");
            Check(kind=="task"||kind=="coordinate"&&role=="main"&&mode=="read-only","COORDINATOR_MUST_BE_MAIN_READ_ONLY");
            Check(!a.Has("needs")||a["needs"].Kind==JsonKind.Array,"INVALID_DEPENDENCIES");
            string target=a.S("target_file").Replace('\\','/');
            if(target!="")At(ws,target);
            var deps=a.Has("needs")?a["needs"].AsArray().Select(x=>x.AsString()).Distinct().OrderBy(x=>x).ToArray():new string[0];
            var def=J.Obj().Set("kind",kind).Set("id",id).Set("mode",mode).Set("role",role).Set("risk",risk)
                .Set("needs",ArrayOf(deps)).Set("prompt",RequiredText(a,"prompt",12000))
                .Set("target_file",target).Set("parallel",a.GetBool("parallel"))
                .Set("require_changes",mode=="write"&&a.GetBool("require_changes",true));
            if(a.Has("allowed_files")){
                Check(mode=="write","ALLOWLIST_REQUIRES_WRITE");
                var allowed=AllowedFiles(a,ws);
                Check(target==""||allowed.AsArray().Any(x=>Same(x.AsString(),target)),"TARGET_NOT_ALLOWED");
                def.Set("allowed_files",allowed);
            }
            if(!def.Has("allowed_files")&&mode=="write"&&target!="")def.Set("allowed_files",J.Arr(target));
            if(a.Has("independent_files"))def.Set("independent_files",AllowedFiles(J.Obj().Set("allowed_files",a["independent_files"]),ws));
            def.Set("signature",Hash(def.ToJson())).Set("state","pending").Set("attempt",1);
            graph.Add(def);
        }
        var seen=new HashSet<string>();
        while(seen.Count<steps.Count){
            int k=seen.Count;
            foreach(var n in graph.AsArray())if(Needs(n).All(seen.Contains))seen.Add(n.S("id"));
            Check(seen.Count>k,"CYCLE_OR_UNKNOWN_DEPENDENCY");
        }
        bool background=s.GetBool("background"),restore=s.GetBool("auto_restore");
        Check(!restore||background,"RESTORE_REQUIRES_BACKGROUND");
        int estimate=steps.Count+graph.AsArray().Count(n=>n.S("mode")=="write")+
                (peer==null?0:graph.AsArray().Count(n=>n.S("mode")=="write"&&(n.S("risk")=="high"||MediumRisk(new[]{n.S("target_file")})))*3);
        int calls=NumberBound(s,"calls",Math.Min(500,Math.Max(steps.Count+2,estimate)),500);
        int tokens=NumberBound(s,"tokens",250000,50000000);
        return J.Obj().Set("estimated_calls",estimate).Set("goal",goal).Set("workspace",ws).Set("main",main).Set("peer",peer??J.Null()).Set("steps",graph)
            .Set("background",background).Set("auto_restore",restore).Set("call_limit",calls).Set("token_limit",tokens)
            .Set("state","draft").Set("revision",1).Set("phase",1).Set("memory",J.Arr()).Set("history",J.Arr());
    }
    static J Impact(J p,J next){
        var affected=new HashSet<string>();
        bool scope=p.S("goal")!=next.S("goal")||p["main"].ToJson()!=next["main"].ToJson()||p["peer"].ToJson()!=next["peer"].ToJson();
        foreach(var n in Nodes(p)){
            var fresh=Step(next,n.S("id"));
            var previous=JobOf(n);
            bool outstanding=n.S("state")!="completed"&&previous!=null&&NetFiles(previous).AsArray().Count>0;
            if(scope||outstanding||n.GetBool("invalidated")||fresh==null||fresh.S("signature")!=n.S("signature"))affected.Add(n.S("id"));
        }
        foreach(var n in Nodes(next))if(Step(p,n.S("id"))==null)affected.Add(n.S("id"));
        int k;
        do{
            k=affected.Count;
            foreach(var n in Nodes(p).Concat(Nodes(next)))if(Needs(n).Any(affected.Contains))affected.Add(n.S("id"));
        }while(k!=affected.Count);
        foreach(var n in Nodes(next).ToArray()){
            var old=Step(p,n.S("id"));
            if(!affected.Contains(n.S("id"))&&old.S("state")=="completed"){
                var list=Nodes(next);list[list.IndexOf(n)]=Copy(old);
            }
        }
        var written=J.Obj();
        foreach(var n in Nodes(p).Where(x=>affected.Contains(x.S("id"))&&x.S("mode")=="write")){
            var j=JobOf(n);
            if(j==null)continue;
            var files=NetFiles(j);
            if(files.AsArray().Count>0||!j.Has("delivered_files")&&n.S("state")=="completed"&&j.S("last_undo_utc")=="")written.Set(n.S("id"),files);
        }
        return J.Obj().Set("affected",ArrayOf(affected.OrderBy(x=>x)))
            .Set("retained",ArrayOf(Nodes(next).Where(x=>x.S("state")=="completed").Select(x=>x.S("id"))))
            .Set("written_files",written).Set("already_written",ArrayOf(written.AsObjectPairs().Select(x=>x.Key)));
    }
    static J Summary(J p,bool detail){
        var result=J.Obj().Set("project_id",p.S("id")).Set("workspace",p.S("workspace")).Set("goal",p.S("goal"))
            .Set("revision",p.GetInt("revision")).Set("state",p.S("state")).Set("phase",p.GetInt("phase"))
            .Set("archived",p.GetBool("archived")).Set("authorized",p.GetBool("authorized")).Set("paused",p.GetBool("paused"))
            .Set("main",p["main"]).Set("peer",p["peer"]).Set("background",p.GetBool("background")).Set("auto_restore",p.GetBool("auto_restore"))
            .Set("lease_seconds",Setting("handoff_seconds",120)).Set("revocation_pending",ConfirmingRevoke.Contains(p.S("id"))).Set("frozen",p.GetBool("freeze")).Set("control_state",Claimed(p)?"foreground":CanDispatch(p)?"background":"idle")
            .Set("estimated_calls",p.GetInt("estimated_calls")).Set("calls",p.GetInt("calls")).Set("call_limit",p.GetInt("call_limit")).Set("prior_calls",p.GetInt("prior_calls")).Set("tokens",p.GetInt("tokens")).Set("token_limit",p.GetInt("token_limit"))
            .Set("warning_percent",p.GetInt("warning")).Set("unmetered",p.GetInt("unmetered")).Set("completed",Nodes(p).Count(x=>x.S("state")=="completed")).Set("total",Nodes(p).Count)
            .Set("login_recovery",p.GetBool("auto_restore")?loginState:"disabled").Set("updated",p.S("updated")).Set("last_error",p.S("last_error"));
        if(detail){
            var steps=J.Arr();
            foreach(var n in Nodes(p)){
                var x=Copy(n);var j=JobOf(n);
                if(j!=null)x.Set("status",j.S("status")).Set("phase",j.S("phase")).Set("message",j.S("message")).Set("validation",j.S("validation"))
                    .Set("merged",j.GetBool("merged")).Set("has_unmerged",j.GetBool("has_unmerged"))
                    .Set("partial",j.GetBool("partial")).Set("delivered_files",NetFiles(j)).Set("recovery_required",j.GetBool("recovery_required")).Set("cache_hit_rate",j.S("cache_hit_rate"))
                    .Set("changed_files_total",j.GetInt("changed_files_total")).Set("review",j["review"]??J.Null());
                steps.Add(x);
            }
            result.Set("steps",steps).Set("memory",p["memory"]).Set("history",p["history"]);
        }
        return Copy(result);
    }
    static J ProjectEvents(J p,J a){
        var events=J.Arr();
        foreach(string row in Sql("SELECT seq||'|'||ts||'|'||kind||'|'||body FROM project_events WHERE project="+Q(p.S("id"))+" AND seq>"+Math.Max(0,a.GetInt("after_seq"))+" ORDER BY seq LIMIT "+Math.Max(1,Math.Min(100,a.GetInt("limit",40))))){
            var f=row.Split(new[]{'|'},4);
            events.Add(J.Obj().Set("seq",int.Parse(f[0])).Set("at",f[1]).Set("kind",f[2]).Set("message",f[3]));
        }
        return J.Obj().Set("events",events).Set("project_id",p.S("id"));
    }
    static bool MatchesWorkspaceName(string query,string ws){
        string name=Path.GetFileName(ws);
        if(string.IsNullOrEmpty(name))return false;
        if(Same(query,name)||query.IndexOf(ws,StringComparison.OrdinalIgnoreCase)>=0)return true;
        return name.Length>=2&&Regex.IsMatch(query,@"(?<![a-zA-Z0-9_-])"+Regex.Escape(name)+@"(?![a-zA-Z0-9_-])",RegexOptions.IgnoreCase);
    }
    static J LookupProjects(J a,string scope){
        string query=a.S("intent").Trim();
        var pool=Projects.Values.Where(x=>(scope==""||Same(x.S("workspace"),scope))&&(a.S("project_id")==""||a.S("project_id")==x.S("id"))).OrderByDescending(x=>x.S("updated")).ToList();
        bool resolve=a.S("action")=="resolve";
        if(resolve&&query!=""){
            var exact=pool.Where(x=>query.Contains(x.S("id"))||query.Contains(x.S("goal"))||x.S("goal").IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0||
                MatchesWorkspaceName(query,x.S("workspace"))||
                Nodes(x).Any(n=>n.S("job_id")!=""&&query.Contains(n.S("job_id"))||
                    n.S("target_file")!=""&&query.IndexOf(n.S("target_file"),StringComparison.OrdinalIgnoreCase)>=0||
                    n.Has("allowed_files")&&n["allowed_files"].AsArray().Any(f=>query.IndexOf(f.AsString(),StringComparison.OrdinalIgnoreCase)>=0))).ToList();
            if(exact.Count>0)pool=exact;
            else pool.Clear();
        }
        var rows=J.Arr();
        foreach(var p in pool.Take(50))rows.Add(Summary(p,false));
        J r=J.Obj().Set("match",pool.Count==0?"none":pool.Count>1?"ambiguous":"unique").Set("matches",rows).Set("count",pool.Count).Set("ambiguous",pool.Count>1);
        if(resolve&&pool.Count==1){
            var n=Nodes(pool[0]).Where(x=>query!=""&&(x.S("job_id")!=""&&query.Contains(x.S("job_id"))||
                Regex.IsMatch(query,@"(?<![a-zA-Z0-9_-])"+Regex.Escape(x.S("id"))+@"(?![a-zA-Z0-9_-])"))).ToList();
            r.Set("project_id",pool[0].S("id")).Set("step_matches",ArrayOf(n.Select(x=>x.S("id")))).Set("ambiguous",n.Count>1);
            if(n.Count==1)r.Set("step",n[0].S("id")).Set("job_id",n[0].S("job_id"));
        }
        return r;
    }
    static string ModelName(J m){return m.S("model")+" / "+m.S("effort");}
    static string GrantText(J p){
        var b=new StringBuilder("允许桥接按此目标和计划执行？\n"+p.S("goal")+"\n"+p.S("workspace")+
            "\n主模型 "+ModelName(p["main"])+"\n协作模型 "+(p.Has("peer")?ModelName(p["peer"]):"无")+
            "\n本阶段累计上限 "+p.GetInt("call_limit")+" 次，令牌阈值 "+p.GetInt("token_limit")+"。复核和修复均计次。"+
            "\n关闭对话后继续 "+p.GetBool("background")+"，登录后自动恢复 "+p.GetBool("auto_restore")+
            "\n允许将匹配的项目记忆和必要前序摘要交给指定模型。高风险改动使用已授权的两端复核。");
        b.Append("\n计划版本 "+p.GetInt("revision"));
        foreach(var n in Nodes(p))b.Append("\n"+n.S("id")+" ["+n.S("role")+" "+n.S("mode")+" "+n.S("kind")+"] "+
            "风险 "+n.S("risk")+"，并行 "+n.GetBool("parallel")+"，依赖 "+n["needs"].ToJson()+"，目标 "+n.S("target_file")+
            "，可独立交付 "+(n.Has("independent_files")?n["independent_files"].ToJson():"无")+"，允许交付 "+(n.Has("allowed_files")?n["allowed_files"].ToJson():n.S("mode")=="write"?"工作区业务文件":"无")+"\n"+n.S("prompt"));
        if(p.Has("retired_memory"))b.Append("\n继承的记忆 "+p["memory"].ToJson()+"\n已停用的旧记忆 "+p["retired_memory"].ToJson());
        return b.ToString();
    }
    static Timer MaintainDuringConfirm(J p,J args){
        string key=Hash(args.S("control"));
        int ms=Math.Max(300,Setting("handoff_seconds",120)*300);
        return new Timer(delegate{lock(Gate){
            if(!shutdown&&Projects[p.S("id")]==p&&Claimed(p)&&p.S("lease")==key)p.Set("lease_at",Now());
        }},null,ms,ms);
    }
    static void CheckControl(J p,J a){
        Check(p.GetInt("revision")==a.GetInt("revision"),"STALE_REVISION");
        Check(!Claimed(p)||Hash(a.S("control"))==p.S("lease"),"CONTROL_HELD_BY_ANOTHER_CONVERSATION");
    }
    static J MemoryItem(J s){
        string key=RequiredText(s,"key",80),value=RequiredText(s,"value",3000);
        string category=s.GetString("category","decision");
        Check(new[]{"decision","constraint","convention","milestone","lesson"}.Contains(category),"UNKNOWN_MEMORY_TYPE");
        var tags=s.Has("tags")?s["tags"].AsArray().Select(x=>x.AsString().Trim()).ToArray():new string[0];
        Check(tags.Length<=12&&tags.All(x=>x.Length>0&&x.Length<=48&&Clean(x)==x),"INVALID_TAGS");
        return J.Obj().Set("key",key).Set("category",category).Set("tags",ArrayOf(tags)).Set("value",value).Set("at",Now());
    }
    static J CarryMemory(J p,J next,J diff){
        J keep=J.Arr(),retire=J.Arr();bool goal=p.S("goal")!=next.S("goal");
        var affected=diff["affected"].AsArray().Select(x=>x.AsString()).ToArray();
        foreach(var m in p["memory"].AsArray()){
            bool touched=m["tags"].AsArray().Any(tag=>affected.Contains(tag.AsString()));
            bool global=m.S("scope")=="project"&&new[]{"convention","lesson"}.Contains(m.S("category"));
            if(touched||goal&&!global||!global&&affected.Length>0&&m.S("category")=="milestone")retire.Add(Copy(m));else keep.Add(Copy(m));
        }
        next.Set("retired_memory",retire);return keep;
    }
    static J Recall(J p,string key){return p["memory"].AsArray().Find(x=>Same(x.S("key"),key));}
    static void Remember(J p,J m){
        var items=p["memory"].AsArray();
        items.RemoveAll(x=>Same(m.S("key"),x.S("key")));Check(items.Count<80,"PROJECT_MEMORY_FULL");items.Add(m);
    }
    static J ProjectRpc(J a){
        string action=a.S("action"),id=a.S("project_id");
        string ws=a.Has("workspace")?Workspace(a.S("workspace")):"";
        J spec=a["spec"]??J.Obj(),next=null;
        if(action=="create"||action=="impact"||action=="replan"){
            Check(ws!="","WORKSPACE_REQUIRED");
            next=NormalizePlan(spec,ws);
        }
        string question="",stamp="",targetStamp="";J p,dest=null,share=null;
        lock(Gate){
            Check(!shutdown,"SERVICE_STOPPING");
            if(action=="wake"){TickProjects();return J.Obj().Set("success",true).Set("projects",Projects.Count);}
            if(action=="list"||action=="resolve")return LookupProjects(a,ws);
            if(action=="create"){
                string key=RequiredText(a,"request_id",128);
                var old=Projects.Values.FirstOrDefault(x=>x.S("request_id")==key);
                string fingerprint=Hash(next.ToJson());
                if(old!=null){Check(old.S("fingerprint")==fingerprint,"REQUEST_ID_CONFLICT");return Summary(old,true);}
                next.Set("id",ID()).Set("request_id",key).Set("fingerprint",fingerprint).Set("created",Now());
                Persist(next,"draft","Plan prepared. Awaiting project authorization.");
                return Summary(next,true);
            }
            Check(Projects.TryGetValue(id,out p)&&(ws==""||Same(p.S("workspace"),ws)),"PROJECT_NOT_FOUND");
            if(action=="status"){
                if(Claimed(p)&&Hash(a.S("control"))==p.S("lease"))p.Set("lease_at",Now());
                if(p.GetBool("paused"))foreach(var n in Nodes(p))Track(p,n);
                return Summary(p,true);
            }
            if(action=="events")return ProjectEvents(p,a);
            if(action=="impact"){var d=Impact(p,next);var keep=CarryMemory(p,next,d);return d.Set("retained_memory",keep).Set("retired_memory",next["retired_memory"]);}
            CheckControl(p,a);
            Check(p.S("state")!="revoked"||action=="forget","PROJECT_REVOKED");
            Check(!p.GetBool("archived")||action=="forget","PROJECT_ARCHIVED");
            if(ConfirmingRevoke.Contains(id))Check(action=="renew","REVOCATION_PENDING");
            if(p.GetBool("freeze"))Check(action=="revoke"||action=="continue"||action=="renew"||action=="claim","REVOCATION_PENDING");
            if(action=="renew"||action=="claim"&&Claimed(p)){
                Check(Claimed(p),"CLAIM_EXPIRED");
                p.Set("lease_at",Now());
                return Summary(p,true).Set("control",a.S("control")).Set("expires_seconds",Setting("handoff_seconds",120));
            }
            if(action=="claim"){
                string secret=ID();
                p.Set("lease",Hash(secret)).Set("lease_at",Now()).Set("foreground_run",false);
                HoldQueued(p);Persist(p,"claim","Foreground took control at next dispatch boundary");
                return Summary(p,true).Set("control",secret).Set("expires_seconds",Setting("handoff_seconds",120));
            }
            if(action=="handoff"){
                Check(Claimed(p),"NO_ACTIVE_CLAIM");
                p.Set("lease","").Set("foreground_run",false);if(!p.GetBool("background"))HoldQueued(p);
                Persist(p,"handoff","Foreground released control");TickProjects();return Summary(p,true);
            }
            if(action=="pause"){
                Check(p.GetBool("authorized"),"NOT_AUTHORIZED");
                p.Set("paused",true).Set("state","paused");
                HoldQueued(p);Persist(p,"paused","New steps paused. Running work may finish.");
                UpdateLogin();return Summary(p,true);
            }
            if(action=="continue"){
                Check(p.GetBool("authorized"),"NOT_AUTHORIZED");
                Check(Claimed(p)||p.GetBool("background"),"CLAIM_REQUIRED");
                p.Set("paused",false).Set("freeze",false).Set("foreground_run",Claimed(p)).Set("state","running");
                Persist(p,"continue","Continuing authorized plan");UpdateLogin();TickProjects();return Summary(p,true);
            }
            if(action=="remember"){
                var record=MemoryItem(spec).Set("revision",p.GetInt("revision")).Set("scope",spec.S("scope")=="project"?"project":"goal");
                Remember(p,record);Persist(p,"memory","Recorded "+record.S("key"));return Summary(p,true);
            }
            if(action=="forget"){
                string key=RequiredText(spec,"key",80);
                p["memory"].AsArray().RemoveAll(x=>Same(x.S("key"),key));
                Persist(p,"memory","Removed "+key);return Summary(p,true);
            }
            if(action=="authorize"){
                Check(!p.GetBool("authorized")&&p.S("state")=="draft","PLAN_ALREADY_DECIDED");
                Check(p.GetBool("background")||Claimed(p),"CLAIM_REQUIRED");
                question=GrantText(p);
                if(Claimed(p))p.Set("lease_at",Now());
            }else if(action=="extend"){
                Check(p.GetBool("authorized"),"NOT_AUTHORIZED");
                int add=NumberBound(spec,"calls",0,500),tokens=NumberBound(spec,"tokens",0,50000000);
                Check((long)p.GetInt("call_limit")+add<=5000&&(long)p.GetInt("token_limit")+tokens<=1000000000,"BUDGET_OVERFLOW");
                question="追加 "+add+" 次和 "+tokens+" 令牌阈值？\n"+GrantText(p);
            }else if(action=="share"){
                Check(Projects.TryGetValue(spec.S("to"),out dest)&&dest!=p&&dest.S("state")!="revoked"&&!Claimed(dest),"INVALID_DESTINATION");
                share=Recall(p,spec.S("key"));
                Check(share!=null&&share.S("category")=="lesson"&&Recall(dest,share.S("key"))==null,"ONLY_NEW_GENERAL_LESSONS_CAN_BE_SHARED");
                Check(!Regex.IsMatch(share.ToJson(),@"(?i)[a-z]:[\\/]|https?://|\\\\|/users/|/home/|@"),"REMOVE_PROJECT_IDENTIFIERS");
                targetStamp=DecisionStamp(dest,"share");
                question="只共享以下通用经验？\n"+p.S("goal")+" → "+dest.S("goal")+"\n"+dest.S("workspace")+"\n"+share.ToJson();
            }else if(action=="replan"){
                Check(!Jobs.Any(j=>j.S("project_id")==id&&(Active(j)||j.GetBool("recovery_required"))),"PAUSE_AND_WAIT_FOR_RUNNING_STEPS");
                foreach(var n in Nodes(p))Track(p,n);
                var diff=Impact(p,next);
                Check(!Nodes(p).Any(n=>JobOf(n)!=null&&JobOf(n).GetBool("has_unmerged")&&JobOf(n).S("status")!="cancelled"),"RESOLVE_CANDIDATES_FIRST");
                next.Set("id",id).Set("revision",p.GetInt("revision")+1).Set("memory",CarryMemory(p,next,diff))
                    .Set("request_id",p.S("request_id")).Set("fingerprint",p.S("fingerprint")).Set("created",p.S("created"))
                    .Set("history",Copy(p["history"])).Set("prior_calls",p.GetInt("prior_calls")+p.GetInt("calls"));
                next["history"].Add(J.Obj().Set("revision",p.GetInt("revision")).Set("goal",p.S("goal")).Set("retired_memory",next["retired_memory"]).Set("steps",ArrayOf(Nodes(p).Select(x=>x.S("job_id")))).Set("impact",diff));
                if(next["history"].AsArray().Count>20)next["history"].AsArray().RemoveAt(0);
                Persist(next,"replan",diff.ToJson());UpdateLogin();return Summary(next,true).Set("impact",diff);
            }else if(action=="revoke"){
                Check(p.GetBool("authorized"),"NOT_AUTHORIZED");
                Freeze(p);
                question="已冻结新调用与提交。撤销项目授权并请求停止尚未提交的工作？已经交付的文件不会自动撤销。\n"+p.S("goal")+"\n"+p.S("workspace");
            }else if(action=="retry"){
                var n=Step(p,spec.S("step"));
                Check(n!=null&&n.S("mode")=="read-only"&&n.S("state")=="failed"&&p.GetBool("authorized"),"RETRY_REQUIRES_FAILED_READ");
                n.Set("attempt",n.GetInt("attempt")+1).Set("state","pending").Set("job_id","");
                Persist(p,"retry",n.S("id"));TickProjects();return Summary(p,true);
            }else throw new InvalidOperationException("UNKNOWN_PROJECT_ACTION");
            stamp=DecisionStamp(p,action);
            if(action=="revoke")ConfirmingRevoke.Add(id);
        }
        try{
#if TESTBRIDGE
        if((action=="revoke"||action=="extend")&&p.S("goal")=="test-delay-confirm")Thread.Sleep(2450);
#endif
        using(var lease=MaintainDuringConfirm(p,a)){
            Check(Confirm(question),"USER_CONFIRMATION_REQUIRED");
        }
        lock(Gate){
            Check(action=="revoke"||!ConfirmingRevoke.Contains(id)&&!p.GetBool("freeze"),"REVOCATION_PENDING");
            Check(Projects[id]==p&&stamp==DecisionStamp(p,action)&&p.S("state")!="revoked"&&!shutdown,"PROJECT_CHANGED_REVIEW_AGAIN");
            CheckControl(p,a);
            if(action=="authorize"){
                Check(p.GetBool("background")||Claimed(p),"CLAIM_EXPIRED");
                p.Set("authorized",true).Set("paused",false).Set("foreground_run",Claimed(p)).Set("state","running").Set("granted_at",Now());
            }else if(action=="revoke"){
                p.Set("authorized",false).Set("paused",true).Set("freeze",false).Set("state","revoked").Set("lease","");
                foreach(var j in Jobs.Where(x=>x.S("project_id")==id&&(Active(x)||new[]{"held","budget_hold","waiting_approval"}.Contains(x.S("status")))).ToArray()){
                    if(!Active(j)||j.S("status")=="queued"){Pending.Remove(j);j.Set("cancelled",true).Set("pending_merge",false);State(j,"cancelled","Project revoked");Track(p,Step(p,j.S("step_id")));}
                    else if(j.S("phase")!="committing")Stopping.Add(j.S("job_id"));
                }
            }else if(action=="extend"){
                Check(p.GetBool("authorized"),"NOT_AUTHORIZED");
                p.Set("warning",0).Set("phase",p.GetInt("phase")+1).Set("call_limit",p.GetInt("call_limit")+spec.GetInt("calls"))
                 .Set("token_limit",p.GetInt("token_limit")+spec.GetInt("tokens"));
            }else{
                Check(dest==Projects[dest.S("id")]&&targetStamp==DecisionStamp(dest,"share")&&!Claimed(dest),"DESTINATION_CHANGED");
                Remember(dest,Copy(share));Persist(dest,"import","Approved lesson "+share.S("key"));
            }
            Persist(p,action=="revoke"?"revoked":action,"Confirmed by user: "+action+" revision "+p.GetInt("revision"));
            UpdateLogin();TickProjects();
            return Summary(p,true).Set("in_flight",Jobs.Count(x=>x.S("project_id")==id&&Active(x))).Set("revocation_pending",false);
        }
        }finally{
            if(action=="revoke")lock(Gate)ConfirmingRevoke.Remove(id);
        }
    }
}
}
