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

    class Snapshot {
        public string Dir,Root;
        public bool Isolated;
        public Dictionary<string,string> Before;
        public long Bytes;
    }
    static readonly HashSet<string> Ignore=new HashSet<string>(new[]{".git",".bridge","node_modules",".vs",".venv","venv","__pycache__",".next",".nuxt","obj","bin","build","target","dist",".cache","coverage",".aws",".ssh",".gnupg",".codex",".gemini",".dsh",".agents",".env",".npmrc",".netrc",".pypirc",".git-credentials",".gitconfig"},StringComparer.OrdinalIgnoreCase);
    static bool Sensitive(string name){
        if(Ignore.Contains(name)||Regex.IsMatch(name,@"(?i)^\.env($|\.)|\.(pem|p12|pfx|key|kdbx|crt|jks)$|^id_(rsa|ed25519|ecdsa|dsa)(\.|$)|^.*service[-_]?account.*\.json$|^\.bridge-"))return true;
        if(Regex.IsMatch(name,@"(?i)\.(tsx?|jsx?|mjs|cjs|css|scss|less|py|rb|go|rs|java|cs|cpp|h|php|vue|svelte|kt|swift|dart|html|sql|md)$"))return false;
        return Regex.IsMatch(name,@"(?i)(^|[_.-])(credentials?|secrets?|tokens?|passwords?|api[-_]?keys?|private[-_]?keys?)(\.|[-_]|$)|^\.?auth(\.|[-_])|^\.?authentication\.json$");
    }
    static string Digest(string f){
        for(int tries=0;;tries++){
            try{
                using(var file=new FileStream(f,FileMode.Open,FileAccess.Read,FileShare.Read))
                using(var sha=SHA256.Create())return Hex(sha.ComputeHash(file));
            }catch(IOException e){
                if(tries==3)throw new IOException("FILE_UNAVAILABLE "+f+" "+e.Message,e);
                Thread.Sleep(60*(tries+1));
            }
        }
    }
    static string At(string root,string relative){
        Check(!string.IsNullOrEmpty(relative)&&relative.IndexOf(':')<0&&!Path.IsPathRooted(relative)&&
            !relative.Split('/','\\').Any(x=>x==""||x=="."||x==".."||x.EndsWith(" ")||x.EndsWith(".")),"INVALID_RELATIVE_PATH");
        var full=Path.GetFullPath(Path.Combine(root,relative.Replace('/','\\')));
        Check(full.StartsWith(root.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase)&&Same(full,BinaryLocator.ResolveRealPath(full)),"PATH_OUTSIDE_SCOPE");
        for(string p=full;p!=null&&p.Length>=root.Length;p=Path.GetDirectoryName(p))
            if(File.Exists(p)||Directory.Exists(p))Check(!File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint),"LINK_IN_PATH");
        return full;
    }
    static string Val(Dictionary<string,string> d,string key){string x;return d.TryGetValue(key,out x)?x:"";}
    static Dictionary<string,string> Map(){return new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);}
    static J Manifest(Dictionary<string,string> map){
        J hashes=J.Obj();foreach(var kv in map.OrderBy(x=>x.Key,StringComparer.OrdinalIgnoreCase))hashes.Set(kv.Key,kv.Value);
        return hashes;
    }
    static bool EqualMap(Dictionary<string,string> a,Dictionary<string,string> b){
        return a.Count==b.Count&&a.All(x=>Val(b,x.Key)==x.Value);
    }
    static Dictionary<string,string> Scan(string path,out long size,List<string> excluded=null,BaselineWatch cache=null){
        Check(Directory.Exists(path)&&Same(path,BinaryLocator.ResolveRealPath(path)),"WORKSPACE_CHANGED");
        var map=Map();size=0;
        var dirs=new Stack<DirectoryInfo>();dirs.Push(new DirectoryInfo(path));
        while(dirs.Count>0){
            var dir=dirs.Pop();
            foreach(var info in dir.EnumerateFileSystemInfos()){
                string rel=info.FullName.Substring(path.Length+1).Replace('\\','/');
                if(IsGenerated(info))continue;
                if(Sensitive(info.Name)||info.Attributes.HasFlag(FileAttributes.ReparsePoint)||info is FileInfo&&Same(info.Name,"auth")){
                    if(excluded!=null)excluded.Add(rel);
                    continue;
                }
                if(info is DirectoryInfo){dirs.Push((DirectoryInfo)info);continue;}
                var f=(FileInfo)info;
                Check(map.Count<Setting("max_snapshot_files",60000),"SNAPSHOT_INCOMPLETE");
                size+=f.Length;
                map.Add(rel,cache==null?Digest(f.FullName):cache.ReadDigest(f));
            }
        }
        return map;
    }
    static void CopyChecked(string source,string target,string digest){
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        File.Copy(source,target,false);Check(Digest(target)==digest,"WORKSPACE_CHANGED_DURING_COPY");
    }
    static Snapshot Prepare(J j,Stopwatch watch){
        string ws=Workspace(j.S("workspace"));
        Check(Same(ws,j.S("workspace"))&&Same(j.S("root"),Root(ws)),"WORKSPACE_CHANGED");
        var snap=new Snapshot{Dir=ws,Root=ws,Isolated=j.S("isolation")=="isolated"&&j.S("mode")=="write"};
        if(j.S("mode")=="read-only")return snap;
        string manifest=PathFor(j,"baseline.json");
        if(snap.Isolated&&j.GetBool("has_unmerged")){
            Check(j.GetBool("snapshot_ready"),"INCOMPLETE_SNAPSHOT: inspect the copy and submit a fresh task");
            snap.Dir=j.S("copy");
            Check(Same(snap.Dir,PathFor(j,"copy"))&&!Overlap(ws,snap.Dir),"UNEXPECTED_WORKSPACE_COPY");
            Check(Directory.Exists(snap.Dir)&&Same(BinaryLocator.ResolveRealPath(snap.Dir),snap.Dir),"MISSING_WORKSPACE_COPY");
            snap.Before=Map();
            foreach(var p in J.Parse(Read(manifest)).AsObjectPairs())snap.Before.Add(p.Key,p.Value.AsString());
            Event(j,"resume","Rechecking candidate against current workspace");
            return snap;
        }
        var excluded=new List<string>();
        var cache=snap.Isolated?Observe(ws):null;
        int previous=cache==null?0:cache.Hits;
        snap.Before=Scan(ws,out snap.Bytes,excluded,cache);
        lock(Gate)j.Set("incremental_hits",cache==null?0:cache.Hits-previous);
        CheckStop(j,watch);
        Check(snap.Bytes<=(long)Setting("max_snapshot_mb",1024)*1048576,"SNAPSHOT_CAPACITY: task stopped before launching backend");
        Capacity(snap.Bytes*(snap.Isolated?3:1));
        Atomic(manifest,Manifest(snap.Before).ToJson());
        if(snap.Isolated){
            snap.Dir=PathFor(j,"copy");
            Check(!Directory.Exists(snap.Dir),"EXISTING_COPY");
            Directory.CreateDirectory(snap.Dir);
            Check(!Overlap(ws,snap.Dir)&&Same(BinaryLocator.ResolveRealPath(snap.Dir),snap.Dir),"UNEXPECTED_WORKSPACE_COPY");
            lock(Gate){j.Set("copy",snap.Dir).Set("worktree",false).Set("has_unmerged",true).Set("snapshot_ready",false);Save(j);}
        }
        if(snap.Isolated){
            try{Materialize(j,snap,watch,cache);}
            catch(IOException e){
                if(cache==null||!e.Message.StartsWith("BASELINE_CHANGED_DURING_COPY"))throw;
                CleanCopy(snap.Dir);Directory.CreateDirectory(snap.Dir);excluded.Clear();
                snap.Before=Scan(ws,out snap.Bytes,excluded);
                Check(snap.Bytes<=(long)Setting("max_snapshot_mb",1024)*1048576,"SNAPSHOT_CAPACITY");
                Capacity(snap.Bytes*3);Atomic(manifest,Manifest(snap.Before).ToJson());
                Materialize(j,snap,watch,null);
                lock(Gate)j.Set("full_rescan",true);
            }
        }else foreach(var kv in snap.Before){
            CheckStop(j,watch);
            Archive(j,At(ws,kv.Key),kv.Value);
        }
        CheckStop(j,watch);
        lock(Gate){
            j.Set("excluded_inputs",excluded.Count).Set("snapshot_ready",true).Set("diff_source","working_files_sha256");Save(j);
        }
        return snap;
    }
    static string[] Changes(J j,Snapshot snap,Dictionary<string,string> after){
        var changes=snap.Before.Keys.Union(after.Keys,StringComparer.OrdinalIgnoreCase).Where(k=>Val(after,k)!=Val(snap.Before,k)).OrderBy(k=>k).ToArray();
        J delta=J.Obj(),created=J.Arr(),modified=J.Arr(),removed=J.Arr();
        foreach(string rel in changes){
            if(!after.ContainsKey(rel))removed.Add(rel);
            else if(!snap.Before.ContainsKey(rel))created.Add(rel);
            else modified.Add(rel);
            delta.Set(rel,J.Obj().Set("before",Val(snap.Before,rel)).Set("after",Val(after,rel)));
        }
        Atomic(PathFor(j,"delta.json"),delta.ToJson());
        Atomic(PathFor(j,"changes.json"),J.Obj().Set("total",changes.Length).Set("created",created).Set("modified",modified).Set("deleted",removed).ToJson());
        lock(Gate){j.Set("diff_complete",true).Set("changed_files_total",changes.Length);}
        return changes;
    }
    static void ThreeWay(string current,string ancestor,string candidate,string dest,string file){
        foreach(var f in new[]{current,ancestor,candidate}){
            Check(new FileInfo(f).Length<=4194304,"CONFLICT large file "+file);
            var bytes=File.ReadAllBytes(f);
            Check(Array.IndexOf(bytes,(byte)0)<0,"CONFLICT binary "+file);
            try{new UTF8Encoding(false,true).GetCharCount(bytes);}catch{throw new IOException("CONFLICT encoding "+file);}
        }
        var psi=new ProcessStartInfo(BinaryLocator.ResolveGitBinary(),BuildArgumentString(new[]{"merge-file","-p","--",current,ancestor,candidate})){
            WorkingDirectory=Path.GetDirectoryName(dest),UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardError=true,RedirectStandardOutput=true};
        using(var p=StartProcessLocked(psi))using(var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write)){
            p.StandardInput.Close();
            var o=p.StandardOutput.BaseStream.CopyToAsync(output);var e=p.StandardError.ReadToEndAsync();
            if(!p.WaitForExit(30000)){p.Kill();throw new TimeoutException("git merge timeout");}
            o.Wait();Check(p.ExitCode==0,"CONFLICT "+file+" "+Cut(e.Result,150));
        }
    }
    class InvalidCandidate:Exception{public InvalidCandidate(string why):base(why){}}
    static bool HasValidator(J j){return Settings["validation"]!=null&&Settings["validation"].Has(j.S("workspace"));}
    static void CheckCandidate(string dir,J j,Stopwatch watch,string[] changes,Dictionary<string,string> after,bool isolated){
        long n;
        lock(Gate)j.Set("validation","checking");
        foreach(var k in changes){
            CheckStop(j,watch);
            if(!after.ContainsKey(k))continue;
            string file=At(dir,k);
            Check(Digest(file)==after[k],"CANDIDATE_CHANGED "+k);
            if(k.EndsWith(".json",StringComparison.OrdinalIgnoreCase)){
                J parsed;
                if(!J.TryParse(Read(file),out parsed))throw new InvalidCandidate("INVALID_JSON "+k);
            }
        }
        if(HasValidator(j)){
            lock(Gate)CheckBoundary(j);
            Validate(dir,j,watch);
            var ignored=new List<string>();
            var verified=Scan(dir,out n,ignored);
            Check(EqualMap(after,verified)&&(!isolated||ignored.Count==0),"VALIDATOR_CHANGED_FILES");
        }
        lock(Gate)j.Set("validation",HasValidator(j)?"project_passed":"file_checks_only");
    }
    static bool HighRisk(string[] changes,Dictionary<string,string> after){
        return changes.Length>10||changes.Any(k=>!after.ContainsKey(k)||Regex.IsMatch(k,@"(?i)(^|/)(auth|security|migrations?|deploy|\.github|\.vscode|\.idea|infra|permissions?)([./_-]|$)|(^|/)(package(-lock)?\.json|Dockerfile|Makefile|Cargo\.toml|.*\.csproj)$|\.(exe|dll|cmd|bat|ps1|sh|sql|msi|reg|sys|lnk)$"));
    }
    static void Premerge(J j,Snapshot snap,Stopwatch watch,string[] changes,Dictionary<string,string> after,ref string end,ref string msg){
        long len;
        var current=Scan(snap.Root,out len);
        Check(len<=(long)Setting("max_snapshot_mb",1024)*1048576,"SNAPSHOT_CAPACITY");
        Capacity(len);
        bool risky=HighRisk(changes,after)||j.GetBool("tool_warning")||j.S("declared_risk")=="high";
        bool medium=!risky&&MediumRisk(changes);
        bool cross=risky||medium&&ProjectOfSafe(j);
        bool full=cross||HasValidator(j);
        var conflicts=J.Arr();
        string review=Hash(ReviewManifest(j,changes,current)+"\n"+Manifest(after).ToJson());
        bool approved=j.S("approval_hash")==review;
        J choices=j["choices"]??J.Obj();
        lock(Gate){
            j.Set("conflicts",J.Arr()).Set("detected_stacks",ArrayOf(ChecksFor(after))).Set("validation_plan",VerificationPlan(j,after)).Set("review_hash",review).Set("approval_hash","").Set("pending_merge",false);
            Save(j);
        }
        string stage=PathFor(j,"scratch");
        CleanCopy(stage);Directory.CreateDirectory(stage);
        var ops=J.Arr();
        int merged=0;
        var plan=Map();
        var affected=new HashSet<string>(changes,StringComparer.OrdinalIgnoreCase);
        if(full)foreach(var kv in current){
            CheckStop(j,watch);
            if(affected.Contains(kv.Key))continue;
            CopyChecked(At(snap.Root,kv.Key),At(stage,kv.Key),kv.Value);plan.Add(kv.Key,kv.Value);
        }
        foreach(var k in changes){
            CheckStop(j,watch);
            string old=Val(current,k),next=Val(after,k),original=Val(snap.Before,k);
            string target=At(snap.Root,k),dest=At(stage,k),source=At(snap.Dir,k);
            Check(ValueAt(target)==old&&ValueAt(source)==next,"WORKSPACE_CHANGED "+k);
            Archive(j,target,old);
            string stamp=ChangeKey(k,original,old,next);
            if(old!=original&&old!=next&&choices.S(k)!=stamp){
                try{
                    Check(old!=""&&original!=""&&next!="","CONFLICT "+k);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    ThreeWay(Blob(j,old),Ancestor(j,original),source,dest,k);
                    next=Digest(dest);merged++;
                }catch(Exception ex){
                    if(!ex.Message.StartsWith("CONFLICT"))throw;
                    conflicts.Add(J.Obj().Set("file",k).Set("stamp",stamp));continue;
                }
            }else if(next!="")CopyChecked(source,dest,next);
            if(next!="")plan.Add(k,next);
            if(old!=next){
                Archive(j,dest,next);
                ops.Add(Operation(k,old,next));
            }
        }
        if(conflicts.AsArray().Count>0){
            lock(Gate){
                AssertWorkspaceExitVerified(snap.Root,j);
                j.Set("conflicts",conflicts);Save(j);
            }
            DeliverIndependent(j,snap,watch,changes,current,after,ops);
            throw new IOException("CONFLICT "+string.Join(", ",conflicts.AsArray().Select(x=>x.S("file"))));
        }
        lock(Gate)CheckBoundary(j);
        lock(Gate)j.Set("three_way_files",merged).Set("risk",risky?"high":medium?"medium":HasValidator(j)?"project":"standard");
        try{CheckCandidate(stage,j,watch,changes,plan,true);}
        catch(InvalidCandidate e){
            if(!EqualMap(current,snap.Before))throw new IOException("MERGED_VALIDATION_FAILED "+e.Message);
            throw;
        }
        string candidate=Hash(ReviewManifest(j,changes,plan));
        approved=approved&&j.S("reviewed_candidate")==candidate;
        bool manual=cross&&ReviewChanges(j,stage,changes,plan,watch,approved&&j.GetBool("review_seen"));
        if(manual||(risky||medium&&!cross)&&!HasValidator(j)&&!approved){
            end="waiting_approval";msg=(manual?"Review requires user decision. Inspect evidence and files. ":"No trusted project validator. Inspect files and approve delivery or authorize checks. ")+Cut(string.Join(", ",changes),220);
            lock(Gate)j.Set("pending_merge",true).Set("review_seen",true).Set("reviewed_candidate",candidate);
            return;
        }
        lock(Gate)AssertWorkspaceExitVerified(snap.Root,j);
        CommitChecked(j,snap,watch,current,after,ops,false);
    }
    static void Collect(J j,Snapshot snap,Stopwatch watch,ref string end,ref string msg){
        if(j.S("mode")=="read-only")return;
        Retire(j.S("task_chain_id"));
        WaitPendingRetirements(snap.Root,j.S("task_chain_id"));
        lock(Gate){
            if(j.GetBool("exit_unverified"))return;
            AssertWorkspaceExitVerified(snap.Root,j);
        }
        while(true){
            long len;
            var excluded=new List<string>();
            var after=Scan(snap.Dir,out len,excluded);
            var changes=Changes(j,snap,after);
            if(j.GetBool("partial")){
                J receipt=J.Parse(Read(PathFor(j,"receipt.json")));
                foreach(var op in receipt.AsObjectPairs()){
                    Check(Val(after,op.Key)==op.Value.S("after")&&ValueAt(At(snap.Root,op.Key))==op.Value.S("after"),"DELIVERED_GROUP_CHANGED");
                }
                changes=changes.Where(f=>!receipt.Has(f)).ToArray();
            }
            if(snap.Isolated&&excluded.Count>0){
                lock(Gate)j.Set("withheld",J.Arr(excluded.Take(50).Select(x=>J.Str(x)).ToArray())).Set("withheld_count",excluded.Count);
                throw new IOException("PROTECTED_OR_GENERATED_OUTPUT: retained for review "+Cut(string.Join(", ",excluded),350));
            }
            if(end=="completed"&&!j.GetBool("partial")&&(changes.Length==0&&j.GetBool("require_changes")||j.S("target_file")!=""&&!changes.Contains(j.S("target_file"),StringComparer.OrdinalIgnoreCase))){
                end="failed";msg="NO_VERIFIED_CHANGES";
            }
            if(snap.Isolated&&end=="completed"){
                lock(Gate)j.Set("withheld",J.Arr()).Set("withheld_count",0);
                CheckScope(j,changes,after);
            }
            if(!snap.Isolated){
                lock(Gate)j.Set("attribution","observed_only").Set("workspace_changed",changes.Length>0);
                if(changes.Length>0){
                    J receipt=J.Obj();
                    foreach(var k in changes)receipt.Set(k,Operation(k,Val(snap.Before,k),Val(after,k)));
                    Atomic(PathFor(j,"receipt.json"),receipt.ToJson());
                    lock(Gate)j.Set("undo_available",j.S("target_file")==""||changes.Any(k=>Same(k,j.S("target_file")))).Set("observed_files",ArrayOf(changes));
                }
                if(end=="completed"){
                    try{CheckCandidate(snap.Dir,j,watch,changes,after,false);}
                    catch(Exception e){
                        lock(Gate)j.Set("validation","failed");throw new IOException("SHARED_VALIDATION_FAILED "+e.Message);
                    }
                    if(j.GetBool("require_changes")&&j.S("target_file")==""){end="failed";msg="SHARED_ATTRIBUTION_UNVERIFIED: provide target_file or use smart isolation";}
                }
                CompactObjects(j);return;
            }
            if(end!="completed"&&(changes.Length>0||end=="waiting_approval"||end=="interrupted"))return;
            if(end=="completed"&&changes.Length>0){
                lock(Gate){CheckBoundary(j);Stage(j,"merging");}
                string failure="";
                try{
                    try{Premerge(j,snap,watch,changes,after,ref end,ref msg);}
                    catch(InvalidOperationException ex){
                        if(ex.Message!="WORKSPACE_CHANGED_DURING_VALIDATION"||j.GetBool("partial")||j.GetBool("review_seen")||j.Has("review"))throw;
                        lock(Gate){Merging.Remove(j.S("job_id"));Monitor.PulseAll(Gate);CheckBoundary(j);}
                        Event(j,"revalidate","Workspace changed before commit. Checking the combined result once.");
                        Premerge(j,snap,watch,changes,after,ref end,ref msg);
                    }
                }
                catch(InvalidCandidate e){
                    lock(Gate){
                        j.Set("validation","failed");
                        if(!j.Has("repair_rounds"))j.Set("repair_rounds",0);
                    }
                    int maxAutoRepair=SettingNonNegative("max_auto_repair_rounds",2);
                    if(j.GetBool("local_merge")||j.GetInt("repair_rounds")>=maxAutoRepair)throw new IOException("MAIN_REVIEW_REQUIRED "+e.Message);
                    failure=e.Message;
                }finally{
                    lock(Gate){Merging.Remove(j.S("job_id"));Monitor.PulseAll(Gate);}
                }
                if(failure!=""){
                    CheckStop(j,watch);
                    Check(EqualMap(snap.Before,Scan(snap.Root,out len)),"WORKSPACE_CHANGED_BEFORE_REPAIR");
                    Stage(j,"recovering");
                    lock(Gate){
                        if(j.S("project_id")!=""&&!CanDispatch(ProjectOf(j))){j.Set("repair_pending",true);throw new PausedWork();}
                        if(j.S("project_id")!=""&&!HasBudget(ProjectOf(j))){j.Set("repair_pending",true);throw new QuotaException();}
                        j.Set("repair_pending",false);
                        j.Set("repair_rounds",j.GetInt("repair_rounds")+1);Save(j);}
                    Event(j,"repair",failure);
                    string original=J.Parse(Read(PathFor(j,"input.json"))).S("prompt");
                    var r=Execute(j,snap.Dir,"# 跨模型委托任务 (Antigravity <-> Codex Bridge)\n只在当前隔离副本修复以下校验错误，不得调用桥接、转派、访问其他目录、密钥或联网。不得重做原任务或绕过检查。需要额外权限时仅回复 [APPROVAL_REQUIRED] 及理由。\n"+failure+"\n原始目标 "+Cut(original,5000),watch,"repair");
                    Atomic(PathFor(j,"response.txt"),Clean(r.Text));
                    lock(Gate){
                        if(r.Session!="")j.Set("session_id",r.Session);
                        bool wasComplete=!j.GetBool("usage_incomplete")&&j.Has("input_tokens")&&j.Has("output_tokens")&&j.Has("cached_tokens");
                        bool curComplete=r.Input>=0&&r.Output>=0&&r.Cached>=0;
                        long nextIn=(long)j.GetInt("input_tokens",0)+Math.Max(0,r.Input);
                        long nextCached=(long)j.GetInt("cached_tokens",0)+Math.Max(0,r.Cached);
                        long nextOut=(long)j.GetInt("output_tokens",0)+Math.Max(0,r.Output);
                        bool overflow=nextIn>int.MaxValue||nextCached>int.MaxValue||nextOut>int.MaxValue;
                        if(r.Input>=0&&!overflow)j.Set("input_tokens",(int)nextIn);
                        if(r.Cached>=0&&!overflow)j.Set("cached_tokens",(int)nextCached);
                        if(r.Output>=0&&!overflow)j.Set("output_tokens",(int)nextOut);
                        if(!wasComplete||!curComplete||overflow){
                            j.Set("usage_incomplete",true).Set("cache_hit_rate","unavailable");
                        }else{
                            j.Set("cache_hit_rate",nextIn>0?(FormatPercent(nextCached,nextIn)??"unavailable"):"unavailable");
                        }
                    }
                    if(!r.Ok||r.Approval){end=r.Approval?"waiting_approval":"interrupted";msg=Cut(Clean(r.Error+" "+r.Text),400);}
                    continue;
                }
                if(end=="waiting_approval")return;
            }
            lock(Gate)j.Set("has_unmerged",false).Set("merged",end=="completed");
            try{CleanCopy(snap.Dir);CleanCopy(PathFor(j,"scratch"));CompactObjects(j);}
            catch(Exception e){Event(j,"cleanup",e.Message);}
            return;
        }
    }
    static void CleanCopy(string folder){
        if(!Directory.Exists(folder))return;
        Check(folder.StartsWith(Path.Combine(Home,"jobs")+"\\",StringComparison.OrdinalIgnoreCase)&&Same(BinaryLocator.ResolveRealPath(folder),folder),"Invalid cleanup target");
        foreach(var item in new DirectoryInfo(folder).GetFileSystemInfos()){
            Check(!item.Attributes.HasFlag(FileAttributes.ReparsePoint),"Link retained for review");
            if(item is DirectoryInfo)CleanCopy(item.FullName);else item.Delete();
        }
        Directory.Delete(folder);
    }
    static void Validate(string dir,J j,Stopwatch watch){
        J rules=Settings["validation"];
        if(rules==null||!rules.Has(j.S("workspace")))return;
        var command=rules[j.S("workspace")].AsArray().Select(v=>v.AsString()).ToArray();
        Check(command.Length>0&&Path.IsPathRooted(command[0])&&File.Exists(command[0]),"Invalid trusted validator");
        string artifacts=PathFor(j,"build-"+ID());
        try{
            Managed process=null;
            try{
                process=new Managed(command[0],command.Skip(1).ToList(),dir,artifacts);
                process.CloseInput();
                while(!process.Proc.WaitForExit(100)){
                    CheckStop(j,watch);
                    string output;
                    for(int i=0;i<1024&&process.Lines.TryTake(out output);i++){}
                }
                if(process.Proc.ExitCode!=0)throw new InvalidCandidate("VALIDATION_FAILED exit="+process.Proc.ExitCode);
            }finally{
                if(process!=null)DisposeManagedSafely(process,j,true);
            }
        }finally{try{CleanCopy(artifacts);}catch(Exception e){Event(j,"cleanup",e.Message);}}
    }

}
}
