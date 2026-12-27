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
    sealed class CatalogSnapshot{
        public J Catalog;
        public J HiddenCodex;
        public string Stamp;
        public DateTime FetchedUtc;
        public long Gen;
        public bool Abandoned;
    }
    static readonly object CatalogLock=new object();
    static readonly object CatalogPersistLock=new object();
    static J catalog;
    static J codexHiddenCatalog=J.Arr();
    static string catalogStamp="";
    static long catalogGen;
    static bool catalogDegraded;
    static DateTime fetched=DateTime.MinValue;
    static int hits,misses;
    static long refreshGen;
    static Task<CatalogSnapshot> inflightRefresh;
    static string inflightStamp="";
    static bool inflightForce;
    static volatile bool catalogShuttingDown;
    static int activeRefreshCount;
    internal static bool IsCatalogShuttingDown(){return catalogShuttingDown;}
    static void WaitCatalogShutdown(){
        catalogShuttingDown=true;
        var sw=Stopwatch.StartNew();
        while(sw.ElapsedMilliseconds<9500){
            lock(CatalogLock){if(activeRefreshCount<=0)return;}
            Thread.Sleep(25);
        }
    }
    static bool IsCatalogDegraded(J snap){
        if(snap==null)return true;
        string agySrc=snap.Has("agy")?snap["agy"].S("models_source"):"";
        string dshSrc=snap.Has("dsh")?snap["dsh"].S("models_source"):"";
        return agySrc=="error"||agySrc=="cache_stale"||dshSrc=="builtin_fallback"||dshSrc=="error"||dshSrc=="cache_stale";
    }
    static J Catalog(bool refresh){
        J hiddenOut;
        return Catalog(refresh,out hiddenOut);
    }
    static Task<CatalogSnapshot> StartOrJoinRefresh(bool forceRefresh,string expectedStamp){
        Task<CatalogSnapshot> task;
        lock(CatalogLock){
            if(catalogShuttingDown){
                return Task.FromResult(new CatalogSnapshot{
                    Catalog=catalog??J.Obj().Set("bridge_version",Version),
                    HiddenCodex=codexHiddenCatalog??J.Arr(),
                    Stamp=catalogStamp,
                    FetchedUtc=fetched,
                    Gen=catalogGen
                });
            }
            if(inflightRefresh!=null&&!inflightRefresh.IsCompleted&&inflightStamp==expectedStamp&&(!forceRefresh||inflightForce))
                return inflightRefresh;
            long myGen=++refreshGen;
            inflightStamp=expectedStamp;
            inflightForce=forceRefresh;
            activeRefreshCount++;
            task=Task.Run(()=>{
                try{
                    Func<bool> isCurrent=()=>!catalogShuttingDown
                        &&Interlocked.Read(ref refreshGen)==myGen
                        &&string.Equals(expectedStamp,ModelCatalog.CurrentDshStamp()+"|"+ModelCatalog.CurrentCodexStamp()+"|"+ModelCatalog.CurrentAgyStamp(),StringComparison.Ordinal);
                    J nextHidden;
                    J nextCat=BinaryLocator.BuildDoctorReport(forceRefresh,out nextHidden,isCurrent);
                    string postStamp=catalogShuttingDown?expectedStamp:(ModelCatalog.CurrentDshStamp()+"|"+ModelCatalog.CurrentCodexStamp()+"|"+ModelCatalog.CurrentAgyStamp());
                    // P1-R3-05: If the environment/settings stamp changed mid-probe, ABANDON committing the mixed-time snapshot
                    // so neither memory nor SQLite stores stale/mixed data under any stamp!
                    bool stampChanged=!string.Equals(expectedStamp,postStamp,StringComparison.Ordinal);
                    var snap=new CatalogSnapshot{
                        Catalog=nextCat,
                        HiddenCodex=nextHidden??J.Arr(),
                        Stamp=postStamp,
                        FetchedUtc=DateTime.UtcNow,
                        Gen=myGen,
                        Abandoned=stampChanged||catalogShuttingDown
                    };
                    bool committed=false;
                    if(!snap.Abandoned){
                        lock(CatalogLock){
                            if(myGen==refreshGen&&!catalogShuttingDown){
                                misses++;
                                catalog=snap.Catalog;
                                codexHiddenCatalog=snap.HiddenCodex;
                                fetched=snap.FetchedUtc;
                                catalogStamp=snap.Stamp;
                                catalogGen=myGen;
                                catalogDegraded=IsCatalogDegraded(snap.Catalog);
                                committed=true;
                            }
                        }
                    }
                    if(committed){
                        // P1-R3-05: Hold CatalogPersistLock -> Gate -> CatalogLock across BOTH the final generation check and
                        // the single-row SQLite catalog commit so no newer refresh generation can be allocated between check and write.
                        lock(CatalogPersistLock){
                            string persistStamp=ModelCatalog.CurrentDshStamp()+"|"+ModelCatalog.CurrentCodexStamp()+"|"+ModelCatalog.CurrentAgyStamp();
                            if(string.Equals(persistStamp,snap.Stamp,StringComparison.Ordinal)){
                                string payloadJson=snap.Catalog.ToJson();
                                string nowTs=Now();
                                lock(Gate){
                                    lock(CatalogLock){
                                        bool stillLatest=(!catalogShuttingDown&&myGen==catalogGen&&myGen==refreshGen&&string.Equals(catalogStamp,snap.Stamp,StringComparison.Ordinal));
                                        if(stillLatest&&db!=IntPtr.Zero){
                                            try{Sql("INSERT OR REPLACE INTO catalog VALUES('active',"+Q(nowTs)+","+Q(payloadJson)+");");}catch{}
                                        }
                                    }
                                }
                            }
                        }
                    }
                    return snap;
                }finally{
                    lock(CatalogLock){
                        if(myGen==refreshGen)inflightRefresh=null;
                        activeRefreshCount--;
                    }
                }
            });
            inflightRefresh=task;
        }
        return task;
    }
    static J Catalog(bool refresh,out J hiddenCodex){
        string curStamp=ModelCatalog.CurrentDshStamp()+"|"+ModelCatalog.CurrentCodexStamp()+"|"+ModelCatalog.CurrentAgyStamp();
        int ttl=Setting("catalog_ttl_seconds",600);
        Task<CatalogSnapshot> awaitTask=null;
        lock(CatalogLock){
            int effTtl=catalogDegraded?Math.Min(ttl,30):ttl;
            bool hasFreshBase=(catalog!=null&&catalogStamp==curStamp);
            bool expired=(DateTime.UtcNow-fetched).TotalSeconds>effTtl;
            if(!refresh&&hasFreshBase&&!expired){
                hits++;
                hiddenCodex=J.Parse(codexHiddenCatalog.ToJson());
                return J.Parse(catalog.ToJson()).Set("memory_hits",hits).Set("memory_misses",misses);
            }
            if(!refresh&&hasFreshBase&&expired&&!catalogShuttingDown){
                // Stale-while-revalidate: return same-stamp snapshot immediately without blocking concurrent callers,
                // while coalescing a single background refresh outside CatalogLock.
                hits++;
                J staleHidden=J.Parse(codexHiddenCatalog.ToJson());
                J staleCopy=J.Parse(catalog.ToJson()).Set("memory_hits",hits).Set("memory_misses",misses);
                StartOrJoinRefresh(false,curStamp);
                hiddenCodex=staleHidden;
                return staleCopy;
            }
            awaitTask=StartOrJoinRefresh(refresh,curStamp);
        }
        CatalogSnapshot completed=awaitTask.GetAwaiter().GetResult();
        // P1-R3-05: If our refresh was abandoned due to mid-probe stamp change OR superseded by a newer refresh,
        // converge onto the latest matching generation (up to 6 hops); never silently return an abandoned/superseded snapshot!
        for(int hop=0;hop<6&&!catalogShuttingDown;hop++){
            bool needRetry=completed.Abandoned;
            Task<CatalogSnapshot> nextTask=null;
            lock(CatalogLock){
                if(!needRetry&&catalog!=null&&catalogGen>=completed.Gen&&catalogGen==refreshGen)break;
                if(inflightRefresh!=null&&inflightRefresh!=awaitTask&&refreshGen>completed.Gen){
                    nextTask=inflightRefresh;
                }else if(needRetry){
                    string latestStamp=ModelCatalog.CurrentDshStamp()+"|"+ModelCatalog.CurrentCodexStamp()+"|"+ModelCatalog.CurrentAgyStamp();
                    nextTask=StartOrJoinRefresh(refresh,latestStamp);
                }else break;
            }
            if(nextTask==null)break;
            awaitTask=nextTask;
            completed=awaitTask.GetAwaiter().GetResult();
        }
        if(completed.Abandoned&&!catalogShuttingDown){
            lock(CatalogLock){
                if(catalog==null||catalogGen<completed.Gen)
                    throw new BridgeException("CATALOG_REFRESH_CONTENDED","CATALOG_REFRESH_CONTENDED: catalog environment changed continuously during refresh; retry bridge_models.");
            }
        }
        lock(CatalogLock){
            // P1-R3-05: Check superseded refreshGen BEFORE returning cached catalog so continuous contention never returns a stale generation.
            if(!catalogShuttingDown&&catalogGen<refreshGen){
                throw new BridgeException("CATALOG_REFRESH_CONTENDED","CATALOG_REFRESH_CONTENDED: superseded by continuous refreshes; retry bridge_models.");
            }
            if(catalog!=null&&catalogGen>=completed.Gen){
                hiddenCodex=J.Parse((codexHiddenCatalog??J.Arr()).ToJson());
                return J.Parse(catalog.ToJson()).Set("memory_hits",hits).Set("memory_misses",misses);
            }
            hiddenCodex=J.Parse((completed.HiddenCodex??J.Arr()).ToJson());
            return J.Parse(completed.Catalog.ToJson()).Set("memory_hits",hits).Set("memory_misses",misses);
        }
    }
    static string FormatEffortList(J m){
        if(m==null||!m.Has("supported_efforts"))return "[]";
        return "["+string.Join(", ",m["supported_efforts"].AsArray().Select(e=>e.AsString()))+"]";
    }
    static string FormatAvailableBackends(J snap){
        if(snap==null||!snap.Has("available_backends"))return "[]";
        return "["+string.Join(", ",snap["available_backends"].AsArray().Select(e=>e.AsString()))+"]";
    }
    static J Agent(J a){
        string id=a.S("model").Trim().ToLowerInvariant(),effort=a.S("effort").Trim().ToLowerInvariant();
        Check(id.Length>0,"MISSING_MODEL");
        int at=id.LastIndexOf('@');
        if(at>=0){Check(effort==""||id.Substring(at+1)==effort,"EFFORT_CONFLICT");effort=id.Substring(at+1);id=id.Substring(0,at);}
#if TESTBRIDGE
        if((id=="test-codex"||id=="test-agy"||id=="test-dsh")&&effort=="low"&&!BinaryLocator.IsTestBackendDisabled(id.Substring(5)))
            return J.Obj().Set("backend",id.Substring(5)).Set("model",id).Set("effort",effort);
#endif
        bool onlyCodex=id.StartsWith("codex:");
        bool onlyAgy=id.StartsWith("agy:");
        bool onlyDsh=id.StartsWith("dsh:")||id.StartsWith("deepseek:");
        Check(!(onlyCodex&&onlyDsh)&&!(onlyAgy&&onlyDsh)&&!(onlyCodex&&onlyAgy),"UNKNOWN_MODEL");
        bool explicitPrefix=onlyCodex||onlyAgy||onlyDsh;
        id=Regex.Replace(id,"^(codex|agy|dsh|deepseek):","");
        J hiddenCodex;
        J snap=Catalog(false,out hiddenCodex);
        bool codexInstalled=snap.Has("codex")&&snap["codex"].GetBool("installed");
        bool agyInstalled=snap.Has("agy")&&snap["agy"].GetBool("installed");
        bool dshInstalled=snap.Has("dsh")&&snap["dsh"].GetBool("installed");
        if(onlyCodex&&!codexInstalled)throw new BridgeException("BACKEND_NOT_INSTALLED","BACKEND_NOT_INSTALLED: codex 未安装，当前可用后端="+FormatAvailableBackends(snap));
        if(onlyAgy&&!agyInstalled)throw new BridgeException("BACKEND_NOT_INSTALLED","BACKEND_NOT_INSTALLED: agy 未安装，当前可用后端="+FormatAvailableBackends(snap));
        if(onlyDsh&&!dshInstalled)throw new BridgeException("BACKEND_NOT_INSTALLED","BACKEND_NOT_INSTALLED: dsh 未安装，当前可用后端="+FormatAvailableBackends(snap));
        var matches=new List<Func<J>>();
        if(!onlyAgy&&!onlyDsh&&codexInstalled){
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
        if(!onlyCodex&&!onlyDsh&&agyInstalled){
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
        if(!onlyCodex&&!onlyAgy&&dshInstalled){
            J dsh=snap["dsh"];
            if(dsh!=null&&dsh["models"].AsArray().Any(x=>string.Equals(x.S("id"),id,StringComparison.OrdinalIgnoreCase))){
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
        if(matches.Count==0){
            if(!explicitPrefix){
                if(!codexInstalled&&(id.StartsWith("gpt-")||id.StartsWith("codex-")||id=="test-codex"))
                    throw new BridgeException("BACKEND_NOT_INSTALLED","BACKEND_NOT_INSTALLED: codex 未安装，当前可用后端="+FormatAvailableBackends(snap));
                if(!agyInstalled&&(id.StartsWith("gemini-")||id.StartsWith("claude-")||id.StartsWith("orchestrator")||id.StartsWith("test-agy")))
                    throw new BridgeException("BACKEND_NOT_INSTALLED","BACKEND_NOT_INSTALLED: agy 未安装，当前可用后端="+FormatAvailableBackends(snap));
                if(!dshInstalled&&(id.StartsWith("deepseek-")||id=="test-dsh"))
                    throw new BridgeException("BACKEND_NOT_INSTALLED","BACKEND_NOT_INSTALLED: dsh 未安装，当前可用后端="+FormatAvailableBackends(snap));
            }
            throw new BridgeException("UNKNOWN_MODEL","UNKNOWN_MODEL");
        }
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
        // P0-R3-02 / P1-R2-01: When startup settings.json was corrupt, block ALL model dispatch, approval resume/merge,
        // and mutating artifact/project actions until repaired and daemon restarted, while keeping diagnostics/cancel/pause/revoke available.
        if(IsSettingsBootCorrupt()&&(
            tool=="bridge_submit"||tool=="bridge_start"||tool=="bridge_invoke"||tool=="bridge_resume"||
            (tool=="bridge_approval"&&action=="approve")||
            (tool=="bridge_artifacts"&&new[]{"resolve","propose","expand","undo","close_recovery","retry_merge","discard","keep_current"}.Contains(action))||
            (tool=="bridge_project"&&new[]{"authorize","continue","replan","retry","claim"}.Contains(action)))){
            throw new BridgeException("SETTINGS_BOOT_CORRUPT_RESTART_REQUIRED","SETTINGS_BOOT_CORRUPT_RESTART_REQUIRED: startup settings.json was invalid; fix settings.json and restart the bridge service so boot-time policies take effect.");
        }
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
        if(tool=="bridge_artifacts"&&action=="retry_merge"){
            // P1-R5-01: Recover a boot-corrupt-held queued local_merge job via pure local merge (0 model calls, preserving choices & approval_hash).
            try{
                EnsureExitVerifiedForFileAction(a,true);
                lock(Gate){
                    var hj=Find(a);
                    if(hj!=null&&a.S("job_id")!=""&&hj.S("status")=="held"&&hj.GetBool("boot_corrupt_local_merge")&&!IsSettingsBootCorrupt()){
                        Check(!Active(hj)&&!Owners.Contains(hj.S("job_id"))&&!hj.GetBool("recovery_required")&&!File.Exists(PathFor(hj,"journal.json")),"JOB_BUSY_OR_RECOVERY_PENDING");
                        Check(Same(Workspace(hj.S("workspace")),hj.S("workspace")),"WORKSPACE_CHANGED");
                        CheckFileControl(hj,a);
                        string savedApproval=hj.S("approval_hash");
                        bool prevBootHeld=hj.GetBool("boot_corrupt_held");
                        bool prevBootLm=hj.GetBool("boot_corrupt_local_merge");
                        bool prevLocalMerge=hj.GetBool("local_merge");
                        bool prevPendingMerge=hj.GetBool("pending_merge");
                        int prevSpent=hj.GetInt("spent");
                        try{
                            hj.Set("boot_corrupt_held",false).Set("boot_corrupt_local_merge",false);
                            return QueueMerge(hj,savedApproval);
                        }catch{
                            hj.Set("boot_corrupt_held",prevBootHeld).Set("boot_corrupt_local_merge",prevBootLm)
                              .Set("local_merge",prevLocalMerge).Set("approval_hash",savedApproval)
                              .Set("pending_merge",prevPendingMerge).Set("spent",prevSpent);
                            throw;
                        }
                    }
                }
                return ManageFiles(a);
            }finally{ClearGuardedMutation();}
        }
        if(tool=="bridge_artifacts"&&new[]{"undo","resolve","keep_current","discard","expand","propose"}.Contains(action)){
            try{EnsureExitVerifiedForFileAction(a,true);return ManageFiles(a);}
            finally{ClearGuardedMutation();}
        }
        if(tool=="bridge_system"&&action=="storage")return StorageReport();
        if(tool=="bridge_system"&&action=="usage")return UsageReport(a);
        if(tool=="bridge_system"&&action=="prune")Prune();
        if(tool=="bridge_system"&&action=="diagnostics")return Diagnostics();
        if(tool=="bridge_system"&&action=="verify_runtime"&&BootSettingBool("use_configured_windows_sandbox",false)){
            string verifyCodex=BinaryLocator.ResolveCodexBinary();
            if(!string.IsNullOrEmpty(verifyCodex))CheckCodexProfile(verifyCodex);
        }
        J preSyncStatus=null;
        string preAgyBin=null,preCodexBin=null,preDshBin=null;
        if(tool=="bridge_system"&&action!="events"&&action!="ack"){
#if TESTBRIDGE
            string fixBinSys=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fixture.exe");
            preAgyBin=BinaryLocator.IsTestBackendDisabled("agy")?null:fixBinSys;
            preCodexBin=BinaryLocator.IsTestBackendDisabled("codex")?null:fixBinSys;
            preDshBin=BinaryLocator.IsTestBackendDisabled("dsh")?null:fixBinSys;
#else
            preAgyBin=BinaryLocator.ResolveAgyBinary();
            preCodexBin=BinaryLocator.ResolveCodexBinary();
            preDshBin=BinaryLocator.ResolveDshBinary();
#endif
            preSyncStatus=BinaryLocator.InspectHostSyncStatus(preAgyBin,preCodexBin,preDshBin);
        }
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
                    var availSys=J.Arr();
                    var unavailSys=J.Arr();
                    if(!string.IsNullOrEmpty(preAgyBin))availSys.Add(J.Str("agy")); else unavailSys.Add(J.Str("agy"));
                    if(!string.IsNullOrEmpty(preCodexBin))availSys.Add(J.Str("codex")); else unavailSys.Add(J.Str("codex"));
                    if(!string.IsNullOrEmpty(preDshBin))availSys.Add(J.Str("dsh")); else unavailSys.Add(J.Str("dsh"));
                    var activeBridgesSys=J.Arr();
                    var availArr=availSys.AsArray();
                    for(int bi=0;bi<availArr.Count;bi++)
                        for(int bj=bi+1;bj<availArr.Count;bj++)
                            activeBridgesSys.Add(J.Str(availArr[bi].AsString()+"<->"+availArr[bj].AsString()));
                    J sdiag=SettingsDiagnostics();
                    return J.Obj().Set("bridge_version",Version).Set("executable",Exe).Set("base_dir",BaseDir).Set("settings_hot_reload",true).Set("settings_status",sdiag.S("status")).Set("settings_boot_corrupt",sdiag.GetBool("boot_corrupt")).Set("restart_required",sdiag.GetBool("restart_required")).Set("settings_last_good_utc",sdiag.S("last_good_utc")).Set("settings_error",sdiag.S("error")).Set("hot_reload_keys",sdiag["hot_reload_keys"]).Set("selection_policy",BinaryLocator.BuildSelectionPolicy()).Set("use_configured_windows_sandbox",BootSettingBool("use_configured_windows_sandbox",false)).Set("max_auto_repair_rounds",SettingNonNegative("max_auto_repair_rounds",0)).Set("notifications_enabled",false).Set("available_backends",availSys).Set("unavailable_backends",unavailSys).Set("active_bridges",activeBridgesSys).Set("sync_status",preSyncStatus??J.Obj()).Set("pid",Process.GetCurrentProcess().Id).Set("home",Home).Set("database",Sql("PRAGMA quick_check").First()).Set("active",Jobs.Count(Active)).Set("jobs",Jobs.Count).Set("login_recovery",loginState).Set("projects",Projects.Count).Set("authorized_projects",Projects.Values.Count(x=>x.GetBool("authorized"))).Set("codex",preCodexBin).Set("codex_home",BinaryLocator.ResolveCodexHome()).Set("agy",preAgyBin).Set("dsh",preDshBin).Set("dsh_home",BinaryLocator.ResolveDshHome()).Set("unread",Events("",0,10,true));
                case "shutdown":Check(!Jobs.Any(Active),"ACTIVE_TASKS");shutdown=true;return J.Obj().Set("success",true);
                default:throw new InvalidOperationException("Unsupported tool");
            }
        }
    }

}
}
