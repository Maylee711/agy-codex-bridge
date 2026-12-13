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

    // Watch notifications are hints only. A copy is checked against its digest before use.
    sealed class BaselineWatch:IDisposable{
        public FileSystemWatcher Watch;
        readonly Dictionary<string,string> stamps=Map(),digests=Map();
        readonly HashSet<string> changed=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public DateTime Used=DateTime.UtcNow;
        public int Hits;
        public BaselineWatch(string path){
            Watch=new FileSystemWatcher(path){IncludeSubdirectories=true,InternalBufferSize=32768,
                NotifyFilter=NotifyFilters.FileName|NotifyFilters.DirectoryName|NotifyFilters.LastWrite|NotifyFilters.Size|NotifyFilters.Attributes};
            Watch.Changed+=Mark;Watch.Created+=Mark;Watch.Deleted+=Mark;
            Watch.Renamed+=delegate(object sender,RenamedEventArgs e){Mark(sender,e);lock(this)changed.Add(e.OldFullPath);};
            Watch.Error+=delegate{Reset();};Watch.EnableRaisingEvents=true;
        }
        void Mark(object sender,FileSystemEventArgs e){lock(this){if(changed.Count>50000)Reset();else changed.Add(e.FullPath);}}
        public void Reset(){lock(this){stamps.Clear();digests.Clear();changed.Clear();}}
        public string ReadDigest(FileInfo f){
            var file=f.FullName;var stamp=f.Length+"|"+f.LastWriteTimeUtc.Ticks+"|"+f.CreationTimeUtc.Ticks;
            lock(this){
                if(!changed.Remove(file)&&Val(stamps,file)==stamp&&digests.ContainsKey(file)){
                    Hits++;return digests[file];
                }
            }
            var hash=Digest(file);
            lock(this){stamps[file]=stamp;digests[file]=hash;}
            return hash;
        }
        public void Dispose(){Watch.Dispose();}
    }
    static readonly Dictionary<string,BaselineWatch> Watches=new Dictionary<string,BaselineWatch>(StringComparer.OrdinalIgnoreCase);
    static BaselineWatch Observe(string path){
        lock(Watches){
            BaselineWatch w;
            if(Watches.TryGetValue(path,out w)){w.Used=DateTime.UtcNow;return w;}
            try{
                if(Watches.Count>=16){
                    var old=Watches.OrderBy(x=>x.Value.Used).First();
                    Watches.Remove(old.Key);old.Value.Dispose();old.Value.Reset();
                }
                Watches[path]=w=new BaselineWatch(path);return w;
            }catch{return null;}
        }
    }
    static int WatchCount(){lock(Watches)return Watches.Count;}
    static void CloseWatches(){lock(Watches){foreach(var w in Watches.Values)w.Dispose();Watches.Clear();}}
    static string PoolDir(J j){return Path.Combine(Home,"baselines",Hash(j.S("workspace").ToUpperInvariant()));}
    static string Ancestor(J j,string sha){
        string f=File.Exists(Blob(j,sha))?Blob(j,sha):At(PoolDir(j),sha);
        Check(Digest(f)==sha,"BASELINE_INTEGRITY");return f;
    }
    static readonly object CacheGate=new object();
    static void StoreBaseline(J j,string source,string hash,ref int reused){
        string path=Path.Combine(PoolDir(j),hash);
        if(File.Exists(path)){reused++;return;}
        string temp=Path.Combine(PoolDir(j),ID()+".new");
        try{
            File.Copy(source,temp,false);
            Check(Digest(temp)==hash,"CHANGED_DURING_SNAPSHOT");
            lock(CacheGate){
                if(!File.Exists(path))File.Move(temp,path);else reused++;
            }
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
    static void Materialize(J j,Snapshot snap,Stopwatch watch,BaselineWatch cache){
        string pool=PoolDir(j);
        PrivateDirectory(pool);Check(Same(pool,BinaryLocator.ResolveRealPath(pool)),"INVALID_BASELINE_CACHE");
        Directory.CreateDirectory(PathFor(j,"objects"));
        int reused=0;
        foreach(var kv in snap.Before.ToArray()){
            CheckStop(j,watch);
            string input=At(snap.Root,kv.Key);
            string dest=Path.Combine(snap.Dir,kv.Key.Replace('/','\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            Check(Same(BinaryLocator.ResolveRealPath(Path.GetDirectoryName(dest)),Path.GetDirectoryName(dest)),"COPY_PATH_CHANGED");
            // Even when a watch hit avoids hashing the source, require a stable read handle.
            using(var src=new FileStream(input,FileMode.Open,FileAccess.Read,FileShare.Read))
            using(var dst=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                src.CopyTo(dst);
            var actual=Digest(dest);
            if(actual!=kv.Value){
                if(cache!=null)cache.Reset();
                throw new IOException("BASELINE_CHANGED_DURING_COPY "+kv.Key);
            }
            StoreBaseline(j,dest,actual,ref reused);
#if TESTBRIDGE
            if(j.S("request_id")=="test-incomplete-snapshot")throw new IOException("SIMULATED_PARTIAL_COPY");
#endif
        }
        lock(Gate)j.Set("baseline_hits",reused).Set("baseline_files",snap.Before.Count);
    }
    static void SweepBaselines(bool pressure){
        var parent=new DirectoryInfo(Path.Combine(Home,"baselines"));
        if(!parent.Exists||parent.Attributes.HasFlag(FileAttributes.ReparsePoint))return;
        foreach(var dir in parent.EnumerateDirectories()){
            if(dir.Attributes.HasFlag(FileAttributes.ReparsePoint)||!Regex.IsMatch(dir.Name,"^[a-f0-9]{64}$"))continue;
            foreach(var f in dir.EnumerateFiles()){
                if(f.Attributes.HasFlag(FileAttributes.ReparsePoint)||!Regex.IsMatch(f.Name,"^[a-f0-9]{64}$"))continue;
                if(!pressure&&(DateTime.UtcNow-f.LastWriteTimeUtc).TotalDays<Setting("cache_days",7))continue;
                lock(Gate){
                    if(Jobs.Any(j=>(Active(j)||j.GetBool("has_unmerged")||j.GetBool("recovery_required")||j.GetBool("pinned"))&&Same(PoolDir(j),dir.FullName)))break;
                    if(Same(BinaryLocator.ResolveRealPath(f.FullName),f.FullName))f.Delete();
                }
            }
        }
    }
}
}
