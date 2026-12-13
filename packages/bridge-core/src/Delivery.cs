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

    static bool IsTextNote(string f){return Regex.IsMatch(f,@"(?i)\.(txt|md|rst)$");}
    static bool ProjectOfSafe(J j){lock(Gate){var p=ProjectOf(j);return p!=null&&p.Has("peer");}}
    static bool MediumRisk(string[] changes){return changes.Any(f=>Regex.IsMatch(f,@"(?i)\.(py|go|js|jsx|ts|tsx|mjs|cjs|java|cpp|c|h|hpp|cc|cxx|kt|kts|swift|tf|dart|cs|rs|rb|php|vue|svelte|yaml|yml|toml|xml|html|css|json|jsonc|ini|config)$"));}
    static bool IsGenerated(FileSystemInfo item){
        if(!(item is DirectoryInfo)||item.Attributes.HasFlag(FileAttributes.ReparsePoint))return false;
        if(!Regex.IsMatch(item.Name,@"(?i)^(__pycache__|obj|bin|\.cache|coverage|\.next|\.pytest_cache)$"))return false;
        var dirs=new Stack<DirectoryInfo>();dirs.Push((DirectoryInfo)item);
        int n=0;
        while(dirs.Count>0)foreach(var x in dirs.Pop().EnumerateFileSystemInfos()){
            if(++n>20000||x.Attributes.HasFlag(FileAttributes.ReparsePoint)||Sensitive(x.Name))return false;
            if(x is DirectoryInfo)dirs.Push((DirectoryInfo)x);
            else if(!Regex.IsMatch(x.Name,@"(?i)\.(pyc|pyo|cache|dll|pdb|obj|o|gcda|gcno|class|tmp|tsbuildinfo|log|coverage|deps\.json|runtimeconfig\.json|assets\.json)$"))return false;
        }
        return true;
    }
    // Until dependency tracing can prove independence, include every business file, even new notes.
    static string ReviewManifest(J j,string[] changes,Dictionary<string,string> files){
        return Manifest(files).ToJson();
    }
    static string ReviewDelta(J j,string stage,string[] changes){
        var b=new StringBuilder();var edits=J.Parse(Read(PathFor(j,"delta.json")));
        foreach(string name in changes.Take(16)){
            var item=edits[name];if(item==null)continue;
            string sha=item.S("before"),old=sha==""?"":Ancestor(j,sha),next=At(stage,name);
            b.AppendLine(name+" "+sha+" -> "+ValueAt(next));
            if((old==""||new FileInfo(old).Length<=32768)&&(!File.Exists(next)||new FileInfo(next).Length<=32768)){
                var a=(old==""?"":Read(old)).Split('\n');var z=Read(next).Split('\n');
                int i=0,l=a.Length,r=z.Length;
                while(i<l&&i<r&&a[i]==z[i])i++;
                while(l>i&&r>i&&a[l-1]==z[r-1]){l--;r--;}
                b.AppendLine("- "+Cut(string.Join("\n",a.Skip(i).Take(l-i)),1200));
                b.AppendLine("+ "+Cut(string.Join("\n",z.Skip(i).Take(r-i)),1200));
            }
            if(b.Length>=9000)break;
        }
        return Cut(Clean(b.ToString().Replace("\0","")),9000);
    }
    static void CheckScope(J j,string[] changes,Dictionary<string,string> after){
        if(!j.Has("allowed_files"))return;
        var allowed=new HashSet<string>(j["allowed_files"].AsArray().Select(x=>x.AsString()),StringComparer.OrdinalIgnoreCase);
        var extra=changes.Where(x=>!allowed.Contains(x)).ToArray();
        if(extra.Length==0){lock(Gate)j.Set("outside_scope",J.Arr()).Set("scope_request","");return;}
        var signature=Hash(Manifest(after).ToJson());
        if(signature==j.S("expanded_snapshot")){lock(Gate)j.Set("approved_extra",ArrayOf(extra)).Set("outside_scope",J.Arr());return;}
        lock(Gate)j.Set("outside_scope",ArrayOf(extra)).Set("scope_request",signature);
        throw new IOException("SCOPE_APPROVAL_REQUIRED "+Cut(string.Join(", ",extra),300));
    }
    static string[] ChecksFor(Dictionary<string,string> files){
        var list=new List<string>();
        if(files.ContainsKey("package.json"))list.Add("Node.js");
        if(files.Keys.Any(x=>x.EndsWith(".csproj")||x.EndsWith(".sln")))list.Add(".NET");
        if(files.ContainsKey("Cargo.toml"))list.Add("Rust");
        if(files.ContainsKey("go.mod"))list.Add("Go");
        if(files.ContainsKey("pyproject.toml")||files.Keys.Any(x=>x.EndsWith(".py")))list.Add("Python");
        return list.ToArray();
    }
    static J VerificationPlan(J j,Dictionary<string,string> files){
        bool known=HasValidator(j);
        var hints=J.Arr();
        foreach(string stack in ChecksFor(files)){
            if(stack=="Node.js")hints.Add("check package.json test script");
            if(stack=="Python")hints.Add("check pytest or unittest configuration");
            if(stack==".NET")hints.Add("check dotnet test --no-restore");
            if(stack=="Rust")hints.Add("check cargo test --offline");
            if(stack=="Go")hints.Add("check go test ./...");
        }
        return J.Obj().Set("policy",known?"configured_validator":"request_before_new_script")
          .Set("suggestions",hints).Set("dependencies_auto_install",false).Set("network_auto_approval",false);
    }
    static void CommitChecked(J j,Snapshot snap,Stopwatch watch,Dictionary<string,string> current,Dictionary<string,string> after,J ops,bool partial){
        long len;
        lock(Gate){
            while(Merging.Any(id=>Overlap(JobId(id).S("root"),j.S("root")))){
                CheckBoundary(j);CheckStop(j,watch);Monitor.Wait(Gate,150);
            }
            Merging.Add(j.S("job_id"));
        }
        Check(EqualMap(current,Scan(snap.Root,out len)),"WORKSPACE_CHANGED_DURING_VALIDATION");
        var excluded=new List<string>();
        Check(EqualMap(after,Scan(snap.Dir,out len,excluded))&&excluded.Count==0,"CANDIDATE_CHANGED");
        lock(Gate){CheckStop(j,watch);CheckBoundary(j);j.Set("phase","committing");Save(j);}
        ApplyTx(j,ops,false,partial);
    }
    // A group can be split only when explicitly declared independent, statically unrelated,
    // free of unresolved edits, low risk, and validated in its own transaction.
    static bool NamesRelated(J j,string path,string other){
        string name=Path.GetFileName(other),stem=Path.GetFileNameWithoutExtension(name);
        string file=At(j.S("copy"),path);
        if(!File.Exists(file)||new FileInfo(file).Length>262144)return true;
        string text=Read(file);
        if(text.IndexOf(name,StringComparison.OrdinalIgnoreCase)>=0)return true;
        return !IsTextNote(path)&&(stem.Length<3||Regex.IsMatch(text,@"(?i)(?<![\w-])"+Regex.Escape(stem)+@"(?![\w-])"));
    }
    static void DeliverIndependent(J j,Snapshot snap,Stopwatch watch,string[] changes,Dictionary<string,string> current,Dictionary<string,string> after,J ops){
        if(!j.Has("independent_files")||j.GetBool("partial")||j.S("declared_risk")=="high"||j.GetBool("tool_warning")||
            (!HasValidator(j)&&changes.Any(x=>!IsTextNote(x)))||HighRisk(changes,after))return;
        if(changes.Any(x=>!IsTextNote(x))&&(ProjectOfSafe(j)||changes.Any(x=>!MediumRisk(new[]{x})&&!IsTextNote(x))))return;
        var independent=j["independent_files"].AsArray().Select(x=>x.AsString()).ToArray();
        var group=J.Arr();var files=new List<string>();var hashes=Map();
        foreach(var op in ops.AsArray()){
            string file=op.S("file");
            if(!independent.Contains(file,StringComparer.OrdinalIgnoreCase)||Val(snap.Before,file)!=op.S("before")||op.S("after")=="")continue;
            var others=changes.Where(x=>x!=file);
            if(others.Any(x=>NamesRelated(j,x,file)||NamesRelated(j,file,x)))continue;
            var doc=At(snap.Dir,file);
            if(new FileInfo(doc).Length>262144||Read(doc).Contains("\0"))continue;
            group.Add(op);files.Add(file);hashes[file]=op.S("after");
        }
        if(files.Count==0)return;
        if(HasValidator(j)){
            // Validate the exact subset against the unmodified remainder, not against other candidates.
            var stage=PathFor(j,"group");CleanCopy(stage);Directory.CreateDirectory(stage);
            foreach(var pair in current){
                if(hashes.ContainsKey(pair.Key))continue;
                CopyChecked(At(snap.Root,pair.Key),At(stage,pair.Key),pair.Value);hashes.Add(pair.Key,pair.Value);
            }
            foreach(string k in files)CopyChecked(At(snap.Dir,k),At(stage,k),hashes[k]);
            try{CheckCandidate(stage,j,watch,files.ToArray(),hashes,true);}
            catch(InvalidCandidate){Event(j,"group","Split declined by validator");return;}
            finally{CleanCopy(stage);}
        }else CheckCandidate(PathFor(j,"scratch"),j,watch,files.ToArray(),hashes,true);
        CommitChecked(j,snap,watch,current,after,group,true);
    }
    static string ChangeKey(string file,string original,string old,string next){
        return Hash(J.Arr(file,original,old,next).ToJson());
    }
}
}
