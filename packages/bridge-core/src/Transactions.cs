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

    static string ValueAt(string f){
        Check(!Directory.Exists(f),"DIRECTORY_CONFLICT "+f);
        return File.Exists(f)?Digest(f):"";
    }
    static string Blob(J j,string sha){
        Check(Regex.IsMatch(sha,@"\A[0-9a-f]{64}\z"),"INVALID_OBJECT");
        return At(PathFor(j,"objects"),sha);
    }
    static void Archive(J j,string f,string sha){
        if(sha=="")return;
        Directory.CreateDirectory(PathFor(j,"objects"));
        string dest=Blob(j,sha);
        if(!File.Exists(dest)){
            string tmp=Path.Combine(Path.GetDirectoryName(dest),ID()+".new");
            try{
                File.Copy(f,tmp);
                Check(Digest(tmp)==sha,"FILE_CHANGED_DURING_BACKUP");
                File.Move(tmp,dest);
            }finally{if(File.Exists(tmp))File.Delete(tmp);}
        }
        Check(Digest(dest)==sha,"BACKUP_INVALID");
    }
    static void CompactObjects(J j){
        string dir=PathFor(j,"objects");
        if(!Directory.Exists(dir)||j.GetBool("has_unmerged")||File.Exists(PathFor(j,"journal.json")))return;
        var keep=new HashSet<string>();
        J receipt;
        if(J.TryParse(Read(PathFor(j,"receipt.json")),out receipt))
            foreach(var p in receipt.AsObjectPairs())keep.Add(p.Value.S("before"));
        foreach(var f in Directory.GetFiles(dir))
            if(!keep.Contains(Path.GetFileName(f))&&Same(f,BinaryLocator.ResolveRealPath(f)))File.Delete(f);
    }
    static string Sidecar(string f,J op,bool rollback){
        string token=op.S("token");Check(Regex.IsMatch(token,"^[0-9a-f]{32}$"),"INVALID_TRANSACTION");
        return Path.Combine(Path.GetDirectoryName(f),".bridge-"+token+(rollback?"-undo":""));
    }
    // Every command is prepared on the destination volume. Keep the displaced bytes until verified.
    static void ReplaceOne(J j,J op,bool reverse){
        string f=At(j.S("workspace"),op.S("file"));
        string old=op.S(reverse?"after":"before"),next=op.S(reverse?"before":"after");
        string stem=Sidecar(f,op,reverse),tmp=stem+".new",bak=stem+".old";
        Directory.CreateDirectory(Path.GetDirectoryName(f));
        Check(!File.Exists(tmp)&&!File.Exists(bak),"TEMPORARY_FILE_COLLISION");
        try{
            if(next!=""){
                File.Copy(Blob(j,next),tmp);
                Check(Digest(tmp)==next,"OBJECT_CHANGED");
            }
            Check(ValueAt(At(j.S("workspace"),op.S("file")))==old,"CONFLICT "+op.S("file"));
            if(next=="")File.Move(f,bak);
            else if(old=="")File.Move(tmp,f);
            else File.Replace(tmp,f,bak);
            if(old!=""&&Digest(bak)!=old){
                // A user saved in the narrow interval between the hash check and Replace.
                if(ValueAt(f)==next){
                    if(next=="")File.Move(bak,f);
                    else File.Replace(bak,f,null);
                }
                throw new IOException("CONCURRENT_USER_EDIT "+op.S("file"));
            }
            Check(ValueAt(f)==next,"CONCURRENT_USER_EDIT "+op.S("file"));
            if(old!="")File.Delete(bak);
        }finally{
            if(File.Exists(tmp)&&Same(BinaryLocator.ResolveRealPath(tmp),tmp)&&Digest(tmp)==next)File.Delete(tmp);
        }
    }
    static void ClearSidecars(J j,J op,bool reverse){
        var stem=Sidecar(At(j.S("workspace"),op.S("file")),op,reverse);
        foreach(var ext in new[]{".old",".new"}){
            string f=stem+ext,expected=op.S((ext==".old")!=reverse?"before":"after");
            if(File.Exists(f)){
                Check(Same(BinaryLocator.ResolveRealPath(f),f)&&Digest(f)==expected,"PRESERVED_UNEXPECTED_BACKUP "+f);
                File.Delete(f);
            }
        }
    }
    static void FinalizeTx(J j,J tx,bool restart){
        bool undo=tx.GetBool("undo");
        if(restart)foreach(var op in tx["ops"].AsArray())
            Check(ValueAt(At(j.S("workspace"),op.S("file")))==op.S("after"),"NEWER_EDIT_AFTER_COMMIT "+op.S("file"));
        bool partial=tx.GetBool("partial");
        var receipt=!undo&&File.Exists(PathFor(j,"receipt.json"))?J.Parse(Read(PathFor(j,"receipt.json"))):J.Obj();J undone;
        if(!J.TryParse(Read(PathFor(j,"undone.json")),out undone))undone=J.Obj();
        foreach(var op in tx["ops"].AsArray()){
            receipt.Set(op.S("file"),op);if(undo)undone.Set(op.S("file"),true);
        }
        if(undo)Atomic(PathFor(j,"undone.json"),undone.ToJson());
        else Atomic(PathFor(j,"receipt.json"),receipt.ToJson());
        lock(Gate){
            if(undo){
                var remaining=J.Parse(Read(PathFor(j,"receipt.json"))).AsObjectPairs().Where(x=>!undone.Has(x.Key)).Select(x=>x.Key).ToArray();
                bool reversible=remaining.Any(k=>j.S("isolation")!="shared"||j.S("target_file")==""||Same(k,j.S("target_file")));
                j.Set("last_undo_utc",Now()).Set("undo_available",reversible).Set("undone_files",ArrayOf(undone.AsObjectPairs().Select(x=>x.Key)));
                if(j.S("isolation")!="shared")j.Set("delivered_files",ArrayOf(remaining));
            }
            else j.Set("merged",!partial).Set("partial",partial).Set("has_unmerged",partial).Set("delivered_files",ArrayOf(receipt.AsObjectPairs().Select(x=>x.Key))).Set("undo_available",receipt.AsObjectPairs().Any());
            j.Set("recovery_required",false);
            string id=tx.GetString("delivery",Hash(tx.ToJson()));
            if(!undo)j.Set("delivery_id",id).Set("delivery_pending",!partial);
            string sql="INSERT OR IGNORE INTO deliveries VALUES("+Q(id)+","+Q(j.S("job_id"))+","+Q(Now())+","+(undo?1:0)+","+Q(receipt.ToJson())+");";
            Tx(sql+SaveSql(j)+EventSql(j,undo?"undo":"commit",restart?"Recovered committed operation":"Verified file transaction",false));
            if(undo)InvalidateDelivery(j);
            File.Delete(PathFor(j,"journal.json"));
            if(!undo&&restart)State(j,partial?"conflict":"completed",partial?"Partial delivery retained. Inspect remaining candidates.":"Recovered verified commit");
        }
    }
    static void RevertTx(J j,J tx){
        var errors=new List<string>();
        var ops=tx["ops"].AsArray();
        for(int i=tx.GetInt("cursor");i>=0;i--){
            J op=ops[i];
            try{
                string f=At(j.S("workspace"),op.S("file"));
                ClearSidecars(j,op,false);ClearSidecars(j,op,true);
                string now=ValueAt(f);
                if(now==op.S("after"))ReplaceOne(j,op,true);
                else Check(now==op.S("before"),"PRESERVED_NEWER_EDIT "+op.S("file"));
            }catch(Exception e){errors.Add(Clean(e.Message));}
        }
        lock(Gate){
            j.Set("recovery_required",errors.Count!=0).Set("rollback",errors.Count==0?"restored":"review");
            Save(j);
            Check(errors.Count==0,"RECOVERY_REVIEW "+string.Join(" | ",errors));
            File.Delete(PathFor(j,"journal.json"));
            Event(j,"rollback","Restored prior file contents");
        }
    }
    static void Recover(J j){
        string file=PathFor(j,"journal.json");
        if(!File.Exists(file))return;
        if(j.GetBool("recovery_closed")){
            try{ArchiveClosedJournal(j);}catch(Exception e){
                j.Set("recovery_required",true);State(j,"cancelled","RECOVERY_REVIEW "+Clean(e.Message));
            }
            return;
        }
        try{
            var tx=J.Parse(Read(file));
            Check(Same(Workspace(j.S("workspace")),j.S("workspace"))&&Same(tx.S("workspace"),j.S("workspace")),"RECOVERY_WORKSPACE_CHANGED");
            if(tx.Has("delivery")&&!tx.GetBool("committed")){
                string marker=PathFor(j,"cursor.dat");
                if(File.Exists(marker)){
                    var pair=Read(marker).Split('|');int n;
                    if(pair.Length==2&&pair[0]==tx.S("delivery")){
                        Check(int.TryParse(pair[1],out n)&&n>=0&&n<tx["ops"].AsArray().Count,"INVALID_TRANSACTION_CURSOR");
                        tx.Set("cursor",n);
                    }
                }
            }
            if(tx.GetBool("committed"))FinalizeTx(j,tx,true);
            else{
                RevertTx(j,tx);
                if(!tx.GetBool("undo"))State(j,"interrupted","Rolled back interrupted merge. Candidate preserved.");
            }
        }catch(Exception e){j.Set("recovery_required",true);State(j,"interrupted","RECOVERY_REVIEW "+Clean(e.Message));}
    }
    static J Operation(string file,string before,string after){
        return J.Obj().Set("file",file).Set("before",before).Set("after",after).Set("token",ID());
    }
    static void ApplyTx(J j,J ops,bool undo,bool partial=false){
        string file=PathFor(j,"journal.json");
        Check(!File.Exists(file),"RECOVERY_PENDING");
        var tx=J.Obj().Set("delivery",ID()).Set("partial",partial).Set("workspace",j.S("workspace")).Set("undo",undo).Set("ops",ops).Set("cursor",-1);
        Atomic(file,tx.ToJson());
        bool committed=false;
        try{
            int i=0;
            foreach(var op in ops.AsArray()){
                tx.Set("cursor",i);
                Atomic(PathFor(j,"cursor.dat"),tx.S("delivery")+"|"+(i++).ToString());
                ReplaceOne(j,op,false);
#if TESTBRIDGE
                if(i==1&&j.S("request_id")=="test-crash-merge"&&!undo)Environment.Exit(37);
                if(i==1&&j.S("request_id")=="test-fail-merge"&&!undo)throw new IOException("SIMULATED_IO");
#endif
            }
            foreach(var op in ops.AsArray())Check(ValueAt(At(j.S("workspace"),op.S("file")))==op.S("after"),"POST_WRITE_CONFLICT");
            Atomic(file,tx.Set("committed",true).ToJson());
            committed=true;
#if TESTBRIDGE
            if(!undo&&j.S("request_id")=="test-journal-commit"||undo&&j.S("request_id")=="test-journal-undo")Environment.Exit(49);
#endif
            FinalizeTx(j,tx,false);
#if TESTBRIDGE
            if(!undo&&j.S("request_id")=="test-finalized")Environment.Exit(48);
#endif
        }catch{
            if(!committed)RevertTx(j,tx);
            else lock(Gate){j.Set("recovery_required",true);Save(j);}
            throw;
        }
    }
    static J Preview(J j,bool forUndo=false){
        Check(!Active(j),"JOB_BUSY");
        J data;
        string path=PathFor(j,!forUndo&&j.GetBool("has_unmerged")?"delta.json":"receipt.json");
        if(!J.TryParse(Read(path),out data))return Err("NO_DIFF","No available diff");
        J view=J.Arr();
        foreach(var pair in data.AsObjectPairs()){
            var f=pair.Key;
            view.Add(J.Obj().Set("file",f).Set("before",pair.Value.S("before")).Set("after",pair.Value.S("after"))
                .Set("current",ValueAt(At(j.S("workspace"),f))));
        }
        return J.Obj().Set("conflicts",j["conflicts"]??J.Arr()).Set("files",view).Set("delivered_files",NetFiles(j)).Set("undone_files",j["undone_files"]??J.Arr()).Set("attribution",j.S("attribution")).Set("copy",j.S("copy")).Set("undo_available",j.GetBool("undo_available")).Set("validation",j.S("validation"));
    }
    static J QueueMerge(J j,string approved){
        CheckProjectContinuation(j);
        Check(ProjectOf(j)==null||CanDispatch(ProjectOf(j)),"RECLAIM_OR_CONTINUE_BEFORE_APPROVAL");
        Check(j.GetBool("has_unmerged")&&j.GetBool("snapshot_ready")&&!j.GetBool("recovery_required")&&!File.Exists(PathFor(j,"journal.json")),"NO_SAFE_CANDIDATE");
        Check(!Owners.Contains(j.S("job_id"))&&!Active(j),"JOB_BUSY");
        j.Set("local_merge",true).Set("approval_hash",approved).Set("pending_merge",false).Set("spent",0);
        State(j,"queued","Retrying merge without calling model");Enqueue(j);
        return View(j,false);
    }
    static J ManageFiles(J a){
        string action=a.S("action"),key=a.S("file").Replace('\\','/');
        J j;string details;
        lock(Gate){
            j=Find(a);Check(j!=null&&a.S("job_id")!="","JOB_NOT_FOUND");
            Check(!Active(j)&&!Owners.Contains(j.S("job_id"))&&!j.GetBool("recovery_required")&&!File.Exists(PathFor(j,"journal.json")),"JOB_BUSY_OR_RECOVERY_PENDING");
            Check(Same(Workspace(j.S("workspace")),j.S("workspace")),"WORKSPACE_CHANGED");
            if(action=="discard")Check(j.GetBool("has_unmerged")&&!j.GetBool("delivery_pending"),"NO_SAFE_CANDIDATE");
            else if(action!="undo")Check(j.S("status")=="conflict"||j.S("status")=="waiting_approval"&&j.GetBool("pending_merge")||j.S("status")=="interrupted"&&j.S("rollback")=="restored","NO_PENDING_MERGE");
            if(action=="retry_merge"){CheckFileControl(j,a);return QueueMerge(j,"");}
            if(action=="resolve"||action=="propose")Check(j.S("review_hash")!=""&&j.S("status")=="conflict","REVIEW_REQUIRED");
            if(action=="undo")Check(j.GetBool("undo_available"),"NO_UNDO_AVAILABLE");
            if(ProjectOf(j)!=null&&Claimed(ProjectOf(j)))CheckControl(ProjectOf(j),a);
            if(action=="expand")Check(j.S("status")=="conflict"&&j.S("scope_request")!="","NO_SCOPE_REQUEST");
            if(action=="propose")Check(a.Has("proposal")&&a.S("proposal").Length<=100000&&Clean(a.S("proposal"))==a.S("proposal"),"INVALID_PROPOSAL");
            if(action=="resolve"||action=="propose"){
                var list=(j["conflicts"]??J.Arr()).AsArray();
                if(key==""&&list.Count==1)key=list[0].S("file");
                Check(key!=""&&list.Any(x=>Same(x.S("file"),key)),"SELECT_ONE_CONFLICT_FILE");
            }
            if(action=="undo"){
                Check(!j.GetBool("partial")||!j.GetBool("has_unmerged")||j.S("status")=="cancelled","KEEP_OR_DISCARD_REMAINING_FIRST");
                if(j.S("isolation")=="shared"||j.S("attribution")=="observed_only"){
                    Check(key!="","SHARED_UNDO_REQUIRES_EXPLICIT_FILE");
                    Check(j.S("target_file")==""||Same(key,j.S("target_file")),"SHARED_UNDO_OUTSIDE_TARGET");
                }
            }
            CheckFileControl(j,a);
            details=Preview(j,action=="undo").ToJson();
        }
        string label=action=="expand"?"仅本次允许交付额外文件 "+j["outside_scope"].ToJson():action=="propose"?"仅此冲突文件采用综合稿，核对全文后确认\n"+a.S("proposal"):action=="discard"?"放弃整项候选，保留主目录，副本进入保留期":action=="undo"?(j.S("isolation")=="shared"?"共享写入，仅观察到差异，无法区分人工编辑。请核对后仅撤销所选文件。":"撤销已交付的文件，后续修改将阻止撤销"):action=="resolve"?"用候选稿解决冲突，覆盖冲突文件中的当前修改":"保留工作区现状，取消此次合并并保留候选稿";
        Check(Confirm(label+"\n"+j.S("workspace")+"\n"+(key==""?"全部相关文件":key)+"\n"+Clean(details)),"USER_CONFIRMATION_REQUIRED");
        lock(Gate){
            Check(!Jobs.Any(x=>Active(x)&&Overlap(x.S("root"),j.S("root")))&&details==Preview(j,action=="undo").ToJson(),"PROJECT_CHANGED_OR_BUSY");
            Check(!Owners.Contains(j.S("job_id"))&&!j.GetBool("recovery_required")&&!File.Exists(PathFor(j,"journal.json")),"RECOVERY_PENDING");
            if(ProjectOf(j)!=null&&Claimed(ProjectOf(j)))CheckControl(ProjectOf(j),a);
            CheckFileControl(j,a);
            if(action=="expand"){
                CheckProjectContinuation(j);
                Check(j.S("status")=="conflict"&&j.S("scope_request")!="","APPROVAL_EXPIRED");
                j.Set("expanded_snapshot",j.S("scope_request")).Set("scope_request","");
                return QueueMerge(j,"");
            }
            if(action=="resolve"||action=="propose"){
                CheckProjectContinuation(j);
                Check(j.S("status")=="conflict","APPROVAL_EXPIRED");
                var choice=j["conflicts"].AsArray().Single(x=>Same(x.S("file"),key));
                J choices=j["choices"]??J.Obj();
                string stamp=choice.S("stamp");
                if(action=="propose"){
                    var file=choice.S("file");
                    var item=J.Parse(Read(PathFor(j,"delta.json")))[file];
                    var current=ValueAt(At(j.S("workspace"),file));
                    var dest=At(j.S("copy"),file);
                    Check(stamp==ChangeKey(file,item.S("before"),current,ValueAt(dest)),"STALE_PROPOSAL");
                    Atomic(dest,a.S("proposal"));
                    stamp=ChangeKey(file,item.S("before"),current,Digest(dest));
                }
                choices.Set(choice.S("file"),stamp);
                j.Set("choices",choices);
                return QueueMerge(j,"");
            }
            if(action=="discard"){
                Check(j.GetBool("has_unmerged"),"NO_SAFE_CANDIDATE");
                j.Set("discarded",true).Set("has_unmerged",false).Set("cancelled",true).Set("pending_merge",false);
                State(j,"cancelled","Candidate discarded. No change to workspace.");SyncStep(j);return View(j,false);
            }
            if(action=="keep_current"){Check(j.S("status")!="cancelled"&&j.GetBool("has_unmerged"),"APPROVAL_EXPIRED");j.Set("cancelled",true).Set("pending_merge",false);State(j,"cancelled","Kept current workspace. Candidate retained.");SyncStep(j);return View(j,false);}
            var receipt=J.Parse(Read(PathFor(j,"receipt.json")));J undone;
            if(!J.TryParse(Read(PathFor(j,"undone.json")),out undone))undone=J.Obj();
            var ops=J.Arr();
            foreach(var pair in receipt.AsObjectPairs()){
                string f=pair.Key;
                if(key!=""&&!Same(f,key)||undone.Has(f))continue;
                string current=At(j.S("workspace"),f),after=pair.Value.S("after"),before=pair.Value.S("before");
                Check(ValueAt(current)==after,"NEWER_EDIT "+f);
                if(before!="")Check(Digest(Blob(j,before))==before,"BACKUP_INVALID");
                Archive(j,current,after);ops.Add(Operation(f,after,before));
            }
            Check(ops.AsArray().Count>0,"NO_MATCHING_BACKUP");
            ApplyTx(j,ops,true);
            CompactObjects(j);
            return J.Obj().Set("success",true).Set("restored",ops.AsArray().Count);
        }
    }
}
}
