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

    // The durable receipt and job go into one transaction before the journal disappears.
    static void ReconcileDelivery(J j){
        if(!j.GetBool("delivery_pending")||j.GetBool("recovery_required"))return;
        try{
            string body=Sql("SELECT receipt FROM deliveries WHERE id="+Q(j.S("delivery_id"))+" AND job="+Q(j.S("job_id"))).Single();
            Check(body==Read(PathFor(j,"receipt.json")),"COMMIT_RECEIPT_MISMATCH");
            foreach(var pair in J.Parse(body).AsObjectPairs())
                Check(ValueAt(At(j.S("workspace"),pair.Key))==pair.Value.S("after"),"NEWER_EDIT_AFTER_COMMIT "+pair.Key);
            State(j,"completed","Recovered verified commit without rerunning the model");
        }catch(Exception e){
            j.Set("recovery_required",true);
            State(j,"interrupted","RECOVERY_REVIEW "+Clean(e.Message));
        }
    }
    static void SyncStep(J j){
        J p=ProjectOf(j);if(p==null)return;
        var n=Step(p,j.S("step_id"));
        if(n==null||n.S("job_id")!=j.S("job_id"))return;
        Track(p,n);TickProjects();
    }
    static void InvalidateDelivery(J j){
        var p=ProjectOf(j);if(p==null||p.GetBool("archived"))return;
        var first=Nodes(p).FirstOrDefault(n=>n.S("job_id")==j.S("job_id"));
        if(first==null||first.GetBool("invalidated"))return;
        var invalid=new HashSet<string>{first.S("id")};
        int size;
        do{
            size=invalid.Count;
            foreach(var n in Nodes(p))if(Needs(n).Any(invalid.Contains))invalid.Add(n.S("id"));
        }while(size!=invalid.Count);
        foreach(var n in Nodes(p).Where(x=>invalid.Contains(x.S("id")))){
            n.Set("invalidated",true).Set("result","").Set("state",n==first?"undone":"blocked");
        }
        if(p.S("state")!="revoked"&&!p.GetBool("paused"))p.Set("state","needs_attention");
        Persist(p,"undo","Delivery reversed. Replan affected steps: "+string.Join(", ",invalid));
    }
    static string DecisionStamp(J p,string action){
        // Changing progress, metering and timestamps don't change the user's decision.
        var data=J.Arr(p.S("id"),p.GetInt("revision").ToString(),p.S("workspace"),p.S("goal"),p.S("granted_at"),p.S("lease"));
        if(action!="revoke"){
            data.Add(GrantText(p));
            data.Add(p["memory"].ToJson());
            data.Add(p.GetBool("authorized").ToString());
            data.Add(p.S("state")=="revoked"?"revoked":"current");
        }
        return Hash(data.ToJson());
    }
    static J AllowedFiles(J a,string ws){
        if(!a.Has("allowed_files"))return J.Arr();
        Check(a["allowed_files"].Kind==JsonKind.Array,"INVALID_ALLOWED_FILES");
        var paths=a["allowed_files"].AsArray().Select(x=>x.AsString().Replace('\\','/')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Check(paths.Length>0&&paths.Length<=512,"INVALID_ALLOWED_FILES");
        foreach(var f in paths){At(ws,f);Check(!f.Split('/').Any(Sensitive),"INVALID_ALLOWED_FILE");}
        return ArrayOf(paths.OrderBy(x=>x,StringComparer.OrdinalIgnoreCase));
    }
    static void ArchiveFinishedProjects(int days){
        foreach(var p in Projects.Values.ToArray()){
            if(p.GetBool("archived")||p.GetBool("authorized")||!new[]{"completed","revoked"}.Contains(p.S("state"))||
               Age(p.S("updated"))<86400.0*days||Jobs.Any(x=>x.S("project_id")==p.S("id")))continue;
            // Keep the user's explicit memory and project identity. Purge old operational text.
            foreach(var n in Nodes(p))n.Set("prompt","").Set("result","");
            p.Set("archived",true).Set("history",J.Arr()).Set("last_error","");
            Persist(p,"archive","Expired step details removed");
            Sql("DELETE FROM project_events WHERE project="+Q(p.S("id"))+" AND kind!='archive'");
        }
    }
    static J StorageReport(){
        var tree=new DirectoryInfo(Home);
        long total=UsageBytes(tree),backups=0,candidates=0,orphan=0;
        var jobs=new DirectoryInfo(Path.Combine(Home,"jobs"));
        if(jobs.Exists&&!jobs.Attributes.HasFlag(FileAttributes.ReparsePoint)){
            foreach(var d in jobs.EnumerateDirectories()){
                if(d.Attributes.HasFlag(FileAttributes.ReparsePoint))continue;
                bool known;lock(Gate)known=ByJob.ContainsKey(d.Name);
                if(!known){orphan+=UsageBytes(d);continue;}
                backups+=UsageBytes(new DirectoryInfo(Path.Combine(d.FullName,"objects")));
                foreach(var k in new[]{"copy","scratch"})candidates+=UsageBytes(new DirectoryInfo(Path.Combine(d.FullName,k)));
            }
        }
        long baseSize=UsageBytes(new DirectoryInfo(Path.Combine(Home,"baselines")));
        lock(Gate)return J.Obj().Set("home",Home).Set("used_bytes",total).Set("budget_bytes",Budget()).Set("reserve_bytes",Reserve()).Set("free_bytes",Free())
            .Set("backup_bytes",backups).Set("candidate_bytes",candidates).Set("unowned_bytes",orphan)
            .Set("archived_projects",Projects.Values.Count(x=>x.GetBool("archived"))).Set("unmerged_jobs",Jobs.Count(x=>x.GetBool("has_unmerged")))
            .Set("baseline_bytes",baseSize);
    }
}
}
