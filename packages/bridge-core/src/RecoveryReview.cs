using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using J = AgyCodexBridge.JsonNode;
namespace AgyCodexBridge {
internal static partial class Bridge {
    static J NetFiles(J j){
        if(!j.Has("delivered_files"))return J.Arr();
        var undone=new HashSet<string>((j["undone_files"]??J.Arr()).AsArray().Select(x=>x.AsString()),StringComparer.OrdinalIgnoreCase);
        return ArrayOf(j["delivered_files"].AsArray().Select(x=>x.AsString()).Where(x=>!undone.Contains(x)));
    }
    static void CheckFileControl(J j,J args){
        var p=ProjectOf(j);
        if(p==null)return;
        Check(!p.GetBool("freeze")&&!ConfirmingRevoke.Contains(p.S("id")),"REVOCATION_PENDING");
        if(args.Has("project_id"))Check(args.S("project_id")==p.S("id"),"PROJECT_MISMATCH");
        if(args.S("control")!="")Check(Claimed(p),"CLAIM_EXPIRED");
        if(Claimed(p)||args.Has("revision"))CheckControl(p,args);
    }
    static void ReconcilePartial(J j){
        if(!j.GetBool("partial")||!j.GetBool("has_unmerged")||j.GetBool("recovery_required")||
           j.S("status")!="interrupted"||File.Exists(PathFor(j,"journal.json")))return;
        try{
            var saved=Sql("SELECT receipt FROM deliveries WHERE id="+Q(j.S("delivery_id"))+" AND job="+Q(j.S("job_id"))).Single();
            Check(saved==Read(PathFor(j,"receipt.json")),"COMMIT_RECEIPT_MISMATCH");
            foreach(var pair in J.Parse(saved).AsObjectPairs())
                Check(ValueAt(At(j.S("workspace"),pair.Key))==pair.Value.S("after"),"NEWER_EDIT_AFTER_COMMIT "+pair.Key);
            Check(j.GetBool("snapshot_ready")&&Directory.Exists(j.S("copy"))&&File.Exists(PathFor(j,"delta.json")),"MISSING_CANDIDATE");
            State(j,"conflict","Partial delivery verified. Review remaining candidates before local merge.");
        }catch(Exception e){
            j.Set("recovery_required",true);
            State(j,"interrupted","RECOVERY_REVIEW "+Clean(e.Message));
        }
    }

    // Only the user may close an ambiguous recovery. This action never rewrites business files.
    static J RecoverySnapshot(J j){
        string ws=j.S("workspace");
        Check(Same(Workspace(ws),ws),"WORKSPACE_CHANGED");
        string journal=Read(PathFor(j,"journal.json")),receipt=Read(PathFor(j,"receipt.json"));
        var paths=new SortedDictionary<string,J>(StringComparer.OrdinalIgnoreCase);
        if(receipt!="")foreach(var item in J.Parse(receipt).AsObjectPairs())paths[item.Key]=item.Value;
        bool undo=false;
        if(journal!=""){
            var tx=J.Parse(journal);
            Check(Same(tx.S("workspace"),ws),"RECOVERY_WORKSPACE_CHANGED");
            // Store every path in its original delivery direction, including a reversed undo operation.
            undo=tx.GetBool("undo");
            foreach(var op in tx["ops"].AsArray()){
                paths[op.S("file")]=undo?J.Obj().Set("before",op.S("after")).Set("after",op.S("before")):op;
            }
        }
        Check(paths.Count>0,"RECOVERY_MANUAL_INSPECTION_REQUIRED");
        var files=J.Arr();
        foreach(var item in paths){
            string current=ValueAt(At(ws,item.Key));
            files.Add(J.Obj().Set("file",item.Key).Set("before",item.Value.S("before")).Set("expected",item.Value.S("after")).Set("current",current));
        }
        var result=J.Obj().Set("job_id",j.S("job_id")).Set("workspace",ws).Set("files",files)
            .Set("undo_journal",undo).Set("journal_hash",Hash(journal)).Set("receipt_hash",Hash(receipt)).Set("reason",j.S("message"));
        return result.Set("recovery_digest",Hash(result.ToJson()));
    }
    static void ArchiveClosedJournal(J j){
        string file=PathFor(j,"journal.json");
        if(!File.Exists(file))return;
        Check(j.GetBool("recovery_closed")&&j.S("closed_journal_hash")==Hash(Read(file)),"CHANGED_RECOVERY_JOURNAL");
        string dest=PathFor(j,"reviewed-journal.json");
        if(File.Exists(dest))dest=PathFor(j,"reviewed-journal-"+ID()+".json");
        File.Move(file,dest);
    }
    static J ReviewRecovery(J a){
        J j,report;
        lock(Gate){
            j=Find(a);
            Check(j!=null&&a.S("job_id")!=""&&j.GetBool("recovery_required")&&!Active(j)&&!Owners.Contains(j.S("job_id")),"NO_PENDING_RECOVERY");
            report=RecoverySnapshot(j);
            if(a.S("action")=="recovery_preview")return report;
            CheckFileControl(j,a);
            Check(a.S("recovery_digest")==report.S("recovery_digest"),"RECOVERY_PREVIEW_REQUIRED");
        }
        Check(Confirm("保留当前工作区内容，关闭此任务的恢复流程。不会重新写入文件。原自动撤销失效，依赖步骤须重排。核对路径和哈希后确认。\n"+Clean(report.ToJson())),"USER_CONFIRMATION_REQUIRED");
        lock(Gate){
            CheckFileControl(j,a);
            Check(j.GetBool("recovery_required")&&!Jobs.Any(x=>Active(x)&&Overlap(x.S("root"),j.S("root")))&&
                report.S("recovery_digest")==RecoverySnapshot(j).S("recovery_digest"),"RECOVERY_CHANGED_OR_BUSY");
            Atomic(PathFor(j,"recovery-review.json"),report.ToJson());
            var previouslyUndone=new HashSet<string>((j["undone_files"]??J.Arr()).AsArray().Select(x=>x.AsString()),StringComparer.OrdinalIgnoreCase);
            var delivered=new List<string>();var preserved=new List<string>();
            foreach(var f in report["files"].AsArray()){
                string key=f.S("file");
                if(previouslyUndone.Contains(key))continue;
                if(f.S("current")==f.S("expected"))delivered.Add(key);
                else if(f.S("current")!=f.S("before"))preserved.Add(key);
                else if(report.GetBool("undo_journal"))previouslyUndone.Add(key);
            }
            j.Set("recovery_required",false).Set("recovery_closed",true).Set("closed_journal_hash",report.S("journal_hash"))
                .Set("delivery_pending",false).Set("merged",false).Set("undo_available",false).Set("last_undo_utc",Now())
                .Set("delivered_files",ArrayOf(delivered)).Set("undone_files",ArrayOf(previouslyUndone)).Set("preserved_edits",ArrayOf(preserved))
                .Set("has_unmerged",Directory.Exists(PathFor(j,"copy"))).Set("pending_merge",false);
            State(j,"cancelled","Recovery closed by user. Current files preserved. Replan affected steps.");
            ArchiveClosedJournal(j);
            InvalidateDelivery(j);
            return View(j,false);
        }
    }
}
}
