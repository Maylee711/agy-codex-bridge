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

    [StructLayout(LayoutKind.Sequential)]struct MemoryStats{
        public uint Size,Load;public ulong Total,Available,Page,FreePage,Virtual,FreeVirtual,Extended;
    }
    [DllImport("kernel32.dll")]static extern bool GlobalMemoryStatusEx(ref MemoryStats stats);
    [DllImport("kernel32.dll")]static extern bool GetSystemTimes(out long idle,out long kernel,out long user);
    static long LastTotal,LastIdle;
    static int CpuPercent,MemoryPercent,SlotLimit;
    static string HealthError="";
    static int Slots(){return SlotLimit>0?SlotLimit:Setting("parallelism",6);}
    static void SampleLoad(){
        var memory=new MemoryStats{Size=(uint)Marshal.SizeOf(typeof(MemoryStats))};
        if(GlobalMemoryStatusEx(ref memory))MemoryPercent=(int)memory.Load;
        long idle,kernel,user;
        if(GetSystemTimes(out idle,out kernel,out user)){
            long total=kernel+user;
            if(LastTotal>0&&total>LastTotal)CpuPercent=(int)Math.Max(0,100-100*(idle-LastIdle)/(total-LastTotal));
            LastTotal=total;LastIdle=idle;
        }
        int max=Setting("parallelism",6);
        SlotLimit=MemoryPercent>93||Free()<Reserve()?1:MemoryPercent>85||CpuPercent>90?Math.Max(2,max/2):max;
        SlotLimit=Math.Min(max,SlotLimit);
    }
    static bool IsForeground(J j){
        var p=ProjectOf(j);return p==null?!j.GetBool("background"):Claimed(p);
    }
    static IEnumerable<J> FairQueue(){
        // Aging bounds starvation. Ready still enforces dependency and overlapping writer order.
        return Pending.OrderBy(j=>Age(j.S("created_at_utc"))>30?0:IsForeground(j)?1:2)
            .ThenBy(j=>Owners.Count(id=>JobId(id).S("root")==j.S("root"))).ThenBy(j=>j.S("queue_seq")).ToArray();
    }
    static int ticking;
    static void PulseService(object state){
        if(Interlocked.Exchange(ref ticking,1)!=0)return;
        try{
            SampleLoad();
            lock(Gate){
                if(shutdown)return;
                TickProjects();Schedule();
                foreach(var id in Owners.ToArray()){
                    J j=JobId(id);
                    if(j==null||!Active(j))continue;
                    if(Age(j.GetString("last_progress",j.S("updated_at_utc")))>=Setting("quiet_warning_seconds",300)&&!j.GetBool("quiet_alert")){
                        j.Set("quiet_alert",true);
                        Tx(SaveSql(j)+EventSql(j,"quiet","Long phase. Inspect status before retrying.",true));
                        if(Settings.GetBool("notifications",true))Notice(id,"quiet");
                    }
                }
            }
        }catch(Exception e){HealthError=Cut(Clean(e.Message),200);}
        finally{Interlocked.Exchange(ref ticking,0);}
    }
    static J Diagnostics(){
        long free=Free();
        lock(Gate)return J.Obj().Set("version",Version).Set("budget_bytes",Budget()).Set("reserve_bytes",Reserve()).Set("database",Sql("PRAGMA quick_check").First()).Set("cpu_percent",CpuPercent)
            .Set("memory_percent",MemoryPercent).Set("free_bytes",free).Set("parallelism",Slots()).Set("waiting",Pending.Count)
            .Set("foreground",Owners.Count(id=>IsForeground(JobId(id)))).Set("workers",Owners.Count).Set("pooled",Pool.Count)
            .Set("recoveries",Jobs.Count(j=>j.GetBool("recovery_required"))).Set("last_error",HealthError)
            .Set("quiet",Jobs.Count(j=>Active(j)&&j.GetBool("quiet_alert"))).Set("watchers",WatchCount());
    }
    // A foreground heartbeat lives only in the requesting MCP transport. The server never renews its own lease.
    static readonly Dictionary<string,Timer> Heartbeats=new Dictionary<string,Timer>();
    static void TrackLease(string name,J args,J result){
        if(name!="bridge_project"||result.Has("error"))return;
        string id=result.S("project_id");
        if(id=="")return;
        lock(Heartbeats){
            Timer old;
            if(Heartbeats.TryGetValue(id,out old)&&(new[]{"handoff","pause","revoke","replan"}.Contains(args.S("action"))||result.S("state")=="completed")){
                old.Dispose();Heartbeats.Remove(id);return;
            }
            if(!new[]{"authorize","continue"}.Contains(args.S("action"))||args.S("control")==""||result.S("control_state")!="foreground")return;
            if(old!=null)old.Dispose();
            var token=J.Obj().Set("action","renew").Set("project_id",id).Set("revision",result.GetInt("revision")).Set("control",args.S("control"));
            int delay=Math.Max(350,result.GetInt("lease_seconds",120)*350);
            Timer beat=null;int busy=0;
            beat=new Timer(delegate{
                if(Interlocked.Exchange(ref busy,1)!=0)return;
                try{
                    var x=Rpc("bridge_project",token);
                    if(!x.Has("error")&&!x.GetBool("paused")&&x.GetBool("authorized"))return;
                }catch{}
                finally{Interlocked.Exchange(ref busy,0);}
                lock(Heartbeats){
                    Timer current;if(Heartbeats.TryGetValue(id,out current)&&current==beat)Heartbeats.Remove(id);
                    beat.Dispose();
                }
            },null,delay,delay);
            Heartbeats[id]=beat;
        }
    }
    static void Freeze(J p){
        p.Set("paused",true).Set("freeze",true).Set("state","frozen");
        Persist(p,"frozen","No more dispatch or commits. Awaiting revocation decision.");
        HoldQueued(p);UpdateLogin();
    }
}
}
