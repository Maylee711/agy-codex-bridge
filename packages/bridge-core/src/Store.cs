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

    public const string Version="3.4.1";
    static readonly UTF8Encoding Utf=new UTF8Encoding(false);
    internal static readonly string BaseDir=Path.GetFullPath(
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BRIDGE_V3_BASE"))
            ?Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"AgyCodexBridge","v3")
            :Environment.GetEnvironmentVariable("BRIDGE_V3_BASE"));
    static readonly string LegacyHome=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"AgyCodexBridge","v3");
    internal static readonly bool Production=string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BRIDGE_V3_HOME"));
    internal static readonly string Home=Path.GetFullPath(Production?Path.Combine(BaseDir,"data"):Environment.GetEnvironmentVariable("BRIDGE_V3_HOME"));
    static readonly object Gate=new object();
    static readonly J Settings=Config();
    static J Config(){
        string file=Path.Combine(Production?Path.Combine(BaseDir,"config"):Home,"settings.json");
        return File.Exists(file)?J.Parse(File.ReadAllText(file,Utf)):J.Obj();
    }
    internal static int Setting(string name,int value){int v=Settings.GetInt(name,value);return v<=0?value:v;}
    internal static int SettingNonNegative(string name,int value){
        if(Settings==null||!Settings.Has(name))return value;
        int v=Settings.GetInt(name,value);
        return v<0?value:v;
    }
    internal static JsonNode SettingNode(string name){return Settings!=null&&Settings.Has(name)?Settings[name]:null;}
    internal static string SettingString(string name,string fallback=""){return Settings.GetString(name,fallback).Trim();}
    internal static string ComputeFileSha256(string path){return Digest(path);}
    static string Now(){return DateTime.UtcNow.ToString("o");}
    static string ID(){return Guid.NewGuid().ToString("N");}
    static double Age(string stamp){
        DateTime d;
        return DateTime.TryParse(stamp,null,DateTimeStyles.RoundtripKind,out d)?Math.Max(0,(DateTime.UtcNow-d.ToUniversalTime()).TotalSeconds):0;
    }
    static string S(this J n,string k){return n.GetString(k,"");}
    static string Hex(byte[] b){return BitConverter.ToString(b).Replace("-","").ToLowerInvariant();}
    static string Hash(string s){using(var h=SHA256.Create())return Hex(h.ComputeHash(Utf.GetBytes(s)));}
    static string Cut(string s,int max){return s.Length<=max?s:s.Substring(0,max)+"…";}
    static string Clean(string s){
        s=Regex.Replace(s??"", @"(?i)(Bearer\s+|(?:access[_-]?token|authorization|token|password|api[_-]?key|secret|refresh[_-]?token)[""']?\s*[:=]\s*[""']?)(?:Bearer\s+)?[^\s,;""'&]+","$1[redacted]");
        return Regex.Replace(s,@"(?i)\b(?:sk-[a-zA-Z0-9_-]{12,}|gh[pousr]_[a-zA-Z0-9]{12,}|AIza[a-zA-Z0-9_-]{20,})","[redacted]");
    }
    static J Err(string code,string message){return J.Obj().Set("success",false).Set("error",code).Set("message",Cut(Clean(message),1200));}
    static void Check(bool ok,string msg){if(!ok)throw new InvalidOperationException(msg);}
    static string PathFor(J job,string name){
        if(PreMutationExitGuard&&GuardedMutationTargetJob!=null){
            lock(Gate)AssertWorkspaceExitVerified(GuardedMutationWorkspaceRoot,GuardedMutationTargetJob);
        }
        return Path.Combine(Home,"jobs",job.S("job_id"),name);
    }
    static void Atomic(string path,string value){
        bool isPreCommitGate=false;
        if(GuardedMutationTargetJob!=null){
            string leaf=Path.GetFileName(path);
            isPreCommitGate=(string.Equals(leaf,"journal.json",StringComparison.OrdinalIgnoreCase)&&!File.Exists(path))||
                            string.Equals(leaf,"recovery-review.json",StringComparison.OrdinalIgnoreCase);
            if(isPreCommitGate)lock(Gate)AssertWorkspaceExitVerified(GuardedMutationWorkspaceRoot,GuardedMutationTargetJob);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var tmp=path+"."+ID()+".temp";
        try{
            using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                var b=Utf.GetBytes(value);f.Write(b,0,b.Length);f.Flush(true);
            }
            if(File.Exists(path))File.Replace(tmp,path,null);else File.Move(tmp,path);
            if(isPreCommitGate)PreMutationExitGuard=false;
        }finally{
            if(File.Exists(tmp)){try{File.Delete(tmp);}catch{}}
        }
    }
    static string Read(string path){return File.Exists(path)?File.ReadAllText(path,Utf):"";}
    static string Q(string value){return "'"+(value??"").Replace("'","''").Replace("\0","")+"'";}
    static IntPtr db;
    const string Sqlite="winsqlite3.dll";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int ResultCallback(IntPtr state,int count,IntPtr fields,IntPtr names);
    [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_open16([MarshalAs(UnmanagedType.LPWStr)] string path,out IntPtr database);
    [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_exec(IntPtr database,byte[] sql,ResultCallback cb,IntPtr state,out IntPtr error);
    [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl)]static extern void sqlite3_free(IntPtr p);
    [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_close(IntPtr database);
    static string Unpack(IntPtr ptr){
        if(ptr==IntPtr.Zero)return "";
        int n=0;while(Marshal.ReadByte(ptr,n)!=0)n++;
        var buf=new byte[n];Marshal.Copy(ptr,buf,0,n);return Utf.GetString(buf);
    }
    static List<string> Sql(string sql){
        lock(Gate){
            var rows=new List<string>();
            IntPtr err;
            ResultCallback cb=delegate(IntPtr _,int count,IntPtr items,IntPtr names){
                if(count>0)rows.Add(Unpack(Marshal.ReadIntPtr(items)));return 0;
            };
            int rc=sqlite3_exec(db,Utf.GetBytes(sql+"\0"),cb,IntPtr.Zero,out err);
            if(rc!=0){string message=Unpack(err);sqlite3_free(err);throw new IOException("SQLite "+rc+" "+message);}
            return rows;
        }
    }
    static void Tx(string sql){
        lock(Gate){try{Sql("BEGIN IMMEDIATE;"+sql+";COMMIT;");}catch{try{Sql("ROLLBACK;");}catch{}throw;}}
    }
    static void PrivateDirectory(string path){
        var sid=WindowsIdentity.GetCurrent().User;
        var acl=new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        if(!Directory.Exists(path))Directory.CreateDirectory(path,acl);
        Check((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,"Invalid storage root");
    }
    static void Open(){
        if(Production){
            Check(Directory.Exists(BaseDir)&&Same(BinaryLocator.ResolveRealPath(BaseDir),BaseDir)&&File.Exists(Path.Combine(BaseDir,"config","settings.json")),"BRIDGE_DATA_NOT_MOUNTED");
            Check(File.Exists(Path.Combine(Home,"bridge.sqlite3")),"BRIDGE_STORE_MISSING");
        }
        PrivateDirectory(Home);
        Check(Same(BinaryLocator.ResolveRealPath(Home),Home),"INVALID_DATA_DIRECTORY");
        Check(sqlite3_open16(Path.Combine(Home,"bridge.sqlite3"),out db)==0,"Cannot open local SQLite");
        Sql("pragma busy_timeout=5000;pragma journal_mode=WAL;pragma synchronous=FULL;");
        Check(Sql("pragma user_version;").Single()=="0" || Sql("pragma user_version;").Single()=="1","Unknown storage version");
        Tx(@"CREATE TABLE IF NOT EXISTS jobs(ord INTEGER PRIMARY KEY AUTOINCREMENT,id TEXT UNIQUE,body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS events(seq INTEGER PRIMARY KEY AUTOINCREMENT,id TEXT,ts TEXT,kind TEXT,msg TEXT,unread INTEGER);
        CREATE INDEX IF NOT EXISTS events_job ON events(id,seq);
        CREATE TABLE IF NOT EXISTS catalog(name TEXT PRIMARY KEY,ts TEXT,body TEXT);
        CREATE TABLE IF NOT EXISTS approvals(id TEXT,ts TEXT,decision TEXT,reason TEXT);
        CREATE TABLE IF NOT EXISTS projects(id TEXT PRIMARY KEY,body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS project_events(seq INTEGER PRIMARY KEY AUTOINCREMENT,project TEXT,ts TEXT,kind TEXT,body TEXT);
        CREATE INDEX IF NOT EXISTS project_id_seq ON project_events(project,seq);
        CREATE TABLE IF NOT EXISTS job_index(id TEXT PRIMARY KEY,ws TEXT,chain TEXT,project TEXT,status TEXT,updated TEXT);
        CREATE INDEX IF NOT EXISTS by_workspace ON job_index(ws,status,updated);
        CREATE INDEX IF NOT EXISTS by_chain ON job_index(chain,updated);
        CREATE INDEX IF NOT EXISTS by_project ON job_index(project,status);
        CREATE INDEX IF NOT EXISTS by_status ON job_index(status,updated);
        CREATE TABLE IF NOT EXISTS deliveries(id TEXT PRIMARY KEY,job TEXT,ts TEXT,undo INTEGER,receipt TEXT);
        CREATE INDEX IF NOT EXISTS by_delivery_job ON deliveries(job);
        CREATE TABLE IF NOT EXISTS model_calls(id TEXT PRIMARY KEY,job TEXT,project TEXT,model TEXT,purpose TEXT,ts TEXT,body TEXT);
        CREATE INDEX IF NOT EXISTS by_call_job ON model_calls(job);
        CREATE INDEX IF NOT EXISTS by_call_project ON model_calls(project,ts);
        CREATE INDEX IF NOT EXISTS by_model ON model_calls(model,ts);
        PRAGMA user_version=1");
        LoadProjects();
        var indexSql=new StringBuilder();
        foreach(string row in Sql("SELECT body FROM jobs ORDER BY ord")){
            var job=J.Parse(row);IndexJob(job);
            string jobDir=Path.Combine(Home,"jobs",job.S("job_id"));
            if(!job.GetBool("exit_unverified")&&Directory.Exists(jobDir)){
                try{
                    Check((File.GetAttributes(jobDir)&FileAttributes.ReparsePoint)==0,"ReparsePoint in job directory");
                    foreach(var f in Directory.GetFiles(jobDir,"dsh-overlay-*")){
                        File.SetAttributes(f,FileAttributes.Normal);File.Delete(f);
                    }
                    foreach(var d in Directory.GetDirectories(jobDir,"dsh-temp-*")){
                        CleanCopy(d);
                    }
                }catch(Exception ex){HealthError="Startup cleanup warning: "+Cut(Clean(ex.Message),160);}
            }
            if(job.GetBool("exit_unverified")){
                if(job.S("status")!="interrupted"||job.GetBool("cancelled")){
                    job.Set("status","interrupted").Set("phase","interrupted").Set("cancelled",false).Set("message","PROCESS_EXIT_UNVERIFIED");
                    Save(job);
                }
            }else if(Active(job) && job.S("status")!="queued"){
                if(job.S("mode")=="read-only" && job.S("phase")!="stopping" && job.GetInt("restart_count")<1)
                    job.Set("status","queued").Set("restart_count",1);
                else job.Set("status","interrupted").Set("message","Service restarted. Inspect checkpoint before resuming.");
                Save(job);
            }
            indexSql.Append(IndexSql(job));
        }
        if(indexSql.Length>0)Tx(indexSql.ToString());
        foreach(var job in Jobs){
            if(job.GetBool("exit_unverified")||Jobs.Any(x=>x.GetBool("exit_unverified")&&x.S("mode")=="write"&&Overlap(x.S("root"),job.S("root"))))continue;
            Recover(job);ReconcileDelivery(job);ReconcilePartial(job);
        }
        foreach(var job in Jobs.Where(x=>x.S("last_undo_utc")!=""&&!x.GetBool("exit_unverified")&&!Jobs.Any(y=>y.GetBool("exit_unverified")&&y.S("mode")=="write"&&Overlap(y.S("root"),x.S("root")))))InvalidateDelivery(job);
        RecoverMeter();
        RestoreProjects();
        foreach(var job in Jobs.Where(j=>j.S("status")=="queued"&&!j.GetBool("exit_unverified")).OrderBy(j=>j.S("queue_seq")).ToList())Enqueue(job);
    }
    static readonly Dictionary<string,J> ByJob=new Dictionary<string,J>();
    static readonly Dictionary<string,J> ByRequest=new Dictionary<string,J>();
    static void IndexJob(J j){
        Jobs.Add(j);ByJob.Add(j.S("job_id"),j);
        if(j.S("request_id")!="")ByRequest[j.S("request_id")]=j;
    }
    static J JobId(string id){J j;return ByJob.TryGetValue(id,out j)?j:null;}
    static J RequestId(string id){J j;return ByRequest.TryGetValue(id,out j)?j:null;}
    static string IndexSql(J j){
        return "INSERT OR REPLACE INTO job_index VALUES("+Q(j.S("job_id"))+","+Q(j.S("workspace").ToUpperInvariant())+","+Q(j.S("task_chain_id"))+","+Q(j.S("project_id"))+","+Q(j.S("status"))+","+Q(j.S("updated_at_utc"))+");";
    }
    static string SaveSql(J job){
        return "INSERT OR IGNORE INTO jobs(id,body) VALUES("+Q(job.S("job_id"))+",'{}'); UPDATE jobs SET body="+Q(job.ToJson())+" WHERE id="+Q(job.S("job_id"))+";"+IndexSql(job);
    }
    static void Save(J job){if(job.GetBool("reviewer"))return;Tx(SaveSql(job));}
    static string EventSql(J j,string kind,string message,bool alert){
        return "INSERT INTO events(id,ts,kind,msg,unread) VALUES("+Q(j.S("job_id"))+","+Q(Now())+","+Q(kind)+","+Q(Cut(Clean(message),450))+","+(alert?1:0)+");";
    }
    static void Event(J j,string kind,string message){Sql(EventSql(j,kind,message,false));}
    static J Events(string id,int after,int count,bool unread,string scope=""){
        var arr=J.Arr();
        string cond=scope+(id.Length>0?" AND id="+Q(id):"")+(unread?" AND unread=1":"");
        var rows=Sql("SELECT seq||'|'||ts||'|'||id||'|'||kind||'|'||msg FROM events WHERE seq>"+Math.Max(0,after)+cond+" ORDER BY seq "+(after>0||unread?"ASC":"DESC")+" LIMIT "+Math.Max(1,Math.Min(100,count)));
        if(after<=0&&!unread)rows.Reverse();
        foreach(var row in rows){var p=row.Split(new[]{'|'},5);arr.Add(J.Obj().Set("seq",int.Parse(p[0])).Set("at",p[1]).Set("job_id",p[2]).Set("kind",p[3]).Set("message",p[4]));}
        return arr;
    }
    static void State(J j,string state,string message){
        lock(Gate){
            if(GuardedMutationTargetJob!=null)AssertWorkspaceExitVerified(GuardedMutationWorkspaceRoot,GuardedMutationTargetJob);
            if(j.GetBool("exit_unverified")&&state!="interrupted"&&state!="background")throw new InvalidOperationException("PROCESS_EXIT_UNVERIFIED");
            bool alert=(!IsActiveState(state)||state=="background");
            if(state=="completed"&&j.GetBool("delivery_pending"))j.Set("delivery_pending",false);
            if(j.S("status")=="cancelled"&&state!="cancelled")throw new InvalidOperationException("CANCELLED_IS_FINAL");
            if(state!="background")j.Set("status",state).Set("phase",state);
            j.Set("updated_at_utc",Now()).Set("message",Clean(message));
            if(state=="cancelled")j.Set("cancelled",true).Set("pending_merge",false);
            if(alert && state!="background")j.Set("finished_at_utc",Now());
            Tx(SaveSql(j)+EventSql(j,state,message,alert));
            if(GuardedMutationTargetJob==j)PreMutationExitGuard=false;
            if(alert && Settings.GetBool("notifications",true))Notice(j.S("job_id"),state);
            Monitor.PulseAll(Gate);
        }
    }
    static void Notice(string id,string state){
        // v3.4.1: Windows desktop toast/balloon notifications removed to avoid interrupting user workflow.
    }
    static long UsageBytes(DirectoryInfo dir){
        long n=0;
        if(!dir.Exists||dir.Attributes.HasFlag(FileAttributes.ReparsePoint))return 0;
        foreach(var item in dir.EnumerateFileSystemInfos()){
            if(item.Attributes.HasFlag(FileAttributes.ReparsePoint))continue;
            if(item is DirectoryInfo)n+=UsageBytes((DirectoryInfo)item);else n+=((FileInfo)item).Length;
        }
        return n;
    }
    static long Free(){return new DriveInfo(Path.GetPathRoot(Home)).AvailableFreeSpace;}
    static long Reserve(){return (long)Setting("reserve_mb",Production?30720:64)*1048576;}
    static long Budget(){
        if(!Production||!Settings.GetBool("dynamic_storage",true))return (long)Setting("storage_mb",20480)*1048576;
        const long gib=1073741824L;
        return Math.Max(10*gib,Math.Min(50*gib,Math.Max(0,Free()-Reserve())/5));
    }
    static void Capacity(long needed){
        if(Free()<needed+Reserve()||Production&&Interlocked.Read(ref LastStorage)+needed>Budget())Prune();
        if(Production&&Interlocked.Read(ref LastStorage)>Budget()&&Free()<Reserve()+needed*2)
            throw new IOException("STORAGE_PRESSURE: free capacity or archive completed work");
        Check(Free()>=needed+Reserve(),"DISK_RESERVE: insufficient snapshot space");
    }
    static long LastStorage;
    static void Prune(){
        long measured=UsageBytes(new DirectoryInfo(Home));
        SweepBaselines(measured>Budget()||Free()<Reserve());
        Interlocked.Exchange(ref LastStorage,measured);
        lock(Gate){
            int met=Setting("metadata_days",180),body=Setting("body_days",90),patch=Setting("patch_days",30);
            long budget=Budget();
            long size=measured;
            budget=Math.Min(budget,Math.Max(0,size+Free()-Reserve()));
            var unread=new HashSet<string>(Sql("SELECT DISTINCT id FROM events WHERE unread=1;"));
            foreach(var j in Jobs.ToArray()){
                bool expired=j.S("status")=="cancelled"&&Age(j.S("finished_at_utc"))>Setting("candidate_days",14)*86400.0;
                if(expired&&!j.GetBool("exit_unverified")&&!j.GetBool("pinned")&&!j.GetBool("recovery_required")&&!File.Exists(PathFor(j,"journal.json"))){
                    foreach(string part in new[]{"copy","scratch","group"})CleanCopy(PathFor(j,part));
                    if(j.GetBool("has_unmerged"))Save(j.Set("has_unmerged",false).Set("expired_candidate",true));
                }
                if(j.GetBool("exit_unverified")||ProjectProtected(j)||Active(j)||j.GetBool("recovery_required")||File.Exists(PathFor(j,"journal.json"))||unread.Contains(j.S("job_id"))||j.GetBool("pinned")||j.GetBool("has_unmerged")||!new[]{"completed","failed","cancelled","timed_out"}.Contains(j.S("status")))continue;
                double days=Age(j.S("finished_at_utc"))/86400;
                if(days>=Setting("backup_days",30)||!Production&&size>budget&&days>=2){
                    string obj=PathFor(j,"objects");
                    if(Directory.Exists(obj)){
                        long bytes=UsageBytes(new DirectoryInfo(obj));
                        if(j.GetBool("undo_available"))Save(j.Set("undo_available",false));
                        CleanCopy(obj);size-=bytes;
                    }
                    foreach(string part in new[]{"receipt.json","undone.json","reviewed-journal.json","recovery-review.json","attempts","scratch","group","copy","cursor.dat"}){
                        var tmp=PathFor(j,part);
                        if(Directory.Exists(tmp)){long n=UsageBytes(new DirectoryInfo(tmp));CleanCopy(tmp);size-=n;}
                        else if(File.Exists(tmp)){size-=new FileInfo(tmp).Length;File.Delete(tmp);}
                    }
                }
                foreach(string file in new[]{"changes.json","response.txt","context.json","input.json","checkpoint.json","delta.json","baseline.json"}){
                    var f=new FileInfo(PathFor(j,file));
                    if(f.Exists&&(days>=(file=="changes.json"||file=="delta.json"?patch:body)||!Production&&size>budget&&days>=1)){long len=f.Length;f.Delete();size-=len;}
                }
                if(days>=met&&!j.GetBool("undo_available")){
                    string k=Q(j.S("job_id"));Tx("DELETE FROM jobs WHERE id="+k+";DELETE FROM approvals WHERE id="+k+";DELETE FROM events WHERE id="+k);
                    Tx("DELETE FROM job_index WHERE id="+k+";DELETE FROM deliveries WHERE job="+k+";DELETE FROM model_calls WHERE job="+k);
                    Jobs.Remove(j);ByJob.Remove(j.S("job_id"));ByRequest.Remove(j.S("request_id"));string dir=Path.GetDirectoryName(PathFor(j,"input.json"));
                    if(Directory.Exists(dir)&&!Directory.EnumerateFileSystemEntries(dir).Any())Directory.Delete(dir);
                }
            }
            ArchiveFinishedProjects(met);
            Sql("DELETE FROM events WHERE unread=0 AND ts<"+Q(DateTime.UtcNow.AddDays(-Setting("log_days",14)).ToString("o"))+" AND id NOT IN (SELECT id FROM jobs WHERE body LIKE '%\"status\":\"running\"%');");
        }
        Interlocked.Exchange(ref LastStorage,UsageBytes(new DirectoryInfo(Home)));
    }

}
}
