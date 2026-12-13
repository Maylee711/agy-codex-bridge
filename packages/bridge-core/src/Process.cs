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

    [DllImport("kernel32.dll",SetLastError=true)]static extern IntPtr CreateJobObject(IntPtr attributes,string name);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool SetInformationJobObject(IntPtr job,int type,IntPtr data,uint size);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool TerminateJobObject(IntPtr job,uint code);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool QueryInformationJobObject(IntPtr job,int type,IntPtr data,uint size,IntPtr used);
    [DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr handle);
    class Managed:IDisposable {
        public Process Proc;
        IntPtr job;
        public string Error="";
        public string Session="";
        public DateTime Used=DateTime.UtcNow;
        public readonly System.Collections.Concurrent.BlockingCollection<string> Lines=new System.Collections.Concurrent.BlockingCollection<string>(1024);
        volatile bool closed;
        public Managed(string exe,List<string> args,string cwd,string artifacts=""){
            job=CreateJobObject(IntPtr.Zero,null);
            Check(job!=IntPtr.Zero,"Job Object unavailable");
            IntPtr limits=Marshal.AllocHGlobal(144);
            try{
                Marshal.Copy(new byte[144],0,limits,144);
                Marshal.WriteInt32(limits,16,0x2000);
                Check(SetInformationJobObject(job,9,limits,144),"Process containment unavailable");
                var psi=new ProcessStartInfo(exe,BuildArgumentString(args)){
                    WorkingDirectory=cwd,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true,StandardOutputEncoding=Utf,StandardErrorEncoding=Utf};
                BinaryLocator.EnsureStandardUserEnv(psi);
                psi.EnvironmentVariables["AGY_CODEX_BRIDGE_DEPTH"]="1";
                if(Production){
                    var temp=Path.Combine(BaseDir,"temp");
                    PrivateDirectory(temp);
                    psi.EnvironmentVariables["TEMP"]=psi.EnvironmentVariables["TMP"]=temp;
                }
                if(artifacts!=""){
                    PrivateDirectory(artifacts);
                    Check(Same(BinaryLocator.ResolveRealPath(artifacts),artifacts),"INVALID_BUILD_DIRECTORY");
                    psi.EnvironmentVariables["TEMP"]=psi.EnvironmentVariables["TMP"]=artifacts;
                    psi.EnvironmentVariables["PYTHONPYCACHEPREFIX"]=Path.Combine(artifacts,"pycache");
                    psi.EnvironmentVariables["CARGO_TARGET_DIR"]=Path.Combine(artifacts,"cargo");
                    psi.EnvironmentVariables["npm_config_cache"]=Path.Combine(artifacts,"npm");
                    psi.EnvironmentVariables["GOCACHE"]=Path.Combine(artifacts,"go");
                    psi.EnvironmentVariables["BRIDGE_BUILD_DIR"]=artifacts;
                    psi.EnvironmentVariables.Remove("NODE_OPTIONS");
                }
                // A child is an independent CLI, not an extension of the parent's Desktop RPC session.
                // Keep CODEX_HOME, permission profile, network policy and sandbox restrictions intact.
                foreach(string binding in new[]{"CODEX_APP_TOOLS_PIPE_PATH","CODEX_MCP_PARENT_BINDING","CODEX_MCP_PARENT_PID",
                        "CODEX_THREAD_ID","CODEX_SESSION_ID","CODEX_TOOL_CALL_ID","CODEX_INTERNAL_ORIGINATOR_OVERRIDE",
                        "CODEX_APP_RUNTIME_CLI_PATH"})
                    psi.EnvironmentVariables.Remove(binding);
                foreach(string k in psi.EnvironmentVariables.Keys.Cast<string>().ToArray())
                    if(Regex.IsMatch(k,@"(?i)(TOKEN|PASSWORD|SECRET|API_KEY|PRIVATE_KEY)$"))psi.EnvironmentVariables.Remove(k);
                // The npm distribution has its own sandbox helpers and is not the registered Desktop core.
                string package=Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(exe)),"codex-package.json");
                if(Path.GetFileName(exe).Equals("codex.exe",StringComparison.OrdinalIgnoreCase)&&File.Exists(package)
                  && File.Exists(Path.Combine(Path.GetDirectoryName(package),@"codex-resources\codex-command-runner.exe")))
                    psi.EnvironmentVariables.Remove("CODEX_WINDOWS_REGISTERED_CORE");
                Proc=Process.Start(psi);
                if(!AssignProcessToJobObject(job,Proc.Handle)&&!Proc.HasExited){
                    Proc.Kill();Proc.WaitForExit();throw new IOException("Backend cannot be confined to Job Object");
                }
                Task.Run(()=>Pump(Proc.StandardOutput,false));
                Task.Run(()=>Pump(Proc.StandardError,true));
            }catch{CloseHandle(job);throw;}finally{Marshal.FreeHGlobal(limits);}
        }
        async Task Pump(StreamReader reader,bool err){
            var line=new StringBuilder();var chunk=new char[4096];
            try{
                while(!closed){
                    int n=await reader.ReadAsync(chunk,0,chunk.Length).ConfigureAwait(false);
                    if(n==0){if(line.Length>0)Push(line.ToString(),err);break;}
                    for(int i=0;i<n&&!closed;i++){
                        if(chunk[i]=='\n'){Push(line.ToString(),err);line.Clear();}
                        else if(line.Length<=4194304)line.Append(chunk[i]);
                    }
                }
            }catch(Exception e){if(!closed)Error=Cut(Clean(e.Message),400);}
            finally{if(!err)Lines.CompleteAdding();}
        }
        void Push(string line,bool err){
            if(line.Length>4194304){Error="Oversized backend event";return;}
            if(err){if(!string.IsNullOrWhiteSpace(line)){string merged=Error+" "+Clean(line.Trim());Error=merged.Substring(Math.Max(0,merged.Length-800));}return;}
            while(!closed&&!Lines.TryAdd(line,200)){}
        }
        public void Send(string input,bool close){
            byte[] data=Utf.GetBytes(input+"\n");Proc.StandardInput.BaseStream.Write(data,0,data.Length);Proc.StandardInput.BaseStream.Flush();
            if(close)Proc.StandardInput.Close();
        }
        public bool Alive{get{return !closed&&!Proc.HasExited;}}
        public void Dispose(){
            if(closed)return;closed=true;
            try{Proc.StandardInput.Close();}catch{}
            try{
                IntPtr accounting=Marshal.AllocHGlobal(48);
                try{
                    TerminateJobObject(job,1);
                    for(int retry=0;;retry++){
                        if(QueryInformationJobObject(job,1,accounting,48,IntPtr.Zero)&&Marshal.ReadInt32(accounting,40)==0)break;
                        if(retry>120)throw new IOException("PROCESS_EXIT_UNVERIFIED");
                        Thread.Sleep(25);
                    }
                }finally{Marshal.FreeHGlobal(accounting);}
            }finally{CloseHandle(job);Proc.Dispose();}
        }
    }
    class Outcome {
        public string Text="",Session="",Error="",Rate="unavailable";
        public bool Ok,Approval,Sent,Transient;
        public int Input=-1,Cached=-1,Output=-1;
        public long Ms;
        public void Usage(J u){
            if(u==null)return;
            Input=u.GetInt("input_tokens",-1);Output=u.GetInt("output_tokens",-1);
            Cached=u.GetInt("cache_read_tokens",u.GetInt("cached_input_tokens",-1));
            if(Cached<0&&u.Has("input_tokens_details"))Cached=u["input_tokens_details"].GetInt("cached_tokens",-1);
            Rate=TryComputeAgyCacheHitRate(u)??"unavailable";
        }
    }
    static readonly Dictionary<string,Managed> Pool=new Dictionary<string,Managed>();
    static void Retire(string chain){
        foreach(var k in Pool.Keys.Where(x=>x.StartsWith(chain+"|")).ToList()){
            var p=Pool[k];Pool.Remove(k);p.Dispose();
        }
    }
    static void Reap(){
        foreach(var k in Pool.Keys.Where(x=>!Pool[x].Alive||(DateTime.UtcNow-Pool[x].Used).TotalSeconds>Setting("process_idle_seconds",600)).ToList()){
            var p=Pool[k];Pool.Remove(k);
            ThreadPool.QueueUserWorkItem(delegate{try{p.Dispose();}catch(Exception e){HealthError=Cut(Clean(e.Message),200);}});
        }
    }
    static void StopPool(){foreach(var proc in Pool.Values)proc.Dispose();Pool.Clear();}
    static void CheckCodexProfile(string exe){
        Check(!string.IsNullOrEmpty(exe)&&File.Exists(exe),"CODEX_BINARY_NOT_FOUND");
        string pinnedSha=Settings.S("pinned_codex_sha256");
        if(pinnedSha!="")Check(Same(Digest(exe),pinnedSha),"CODEX_RUNTIME_INTEGRITY_FAILURE");
        // Only mirror the existing setting. Refuse missing, changed or ambiguous profiles.
        var text=Read(Path.Combine(BinaryLocator.ResolveCodexHome(),"config.toml"));
        var sections=Regex.Matches(text,@"(?ms)^[ \t]*\[windows\][ \t]*\r?\n(.*?)(?=^[ \t]*\[|\z)");
        Check(sections.Count==1,"WINDOWS_SANDBOX_PROFILE_MISSING");
        var entries=Regex.Matches(sections[0].Groups[1].Value,@"(?m)^[ \t]*sandbox[ \t]*=[ \t]*([^\r\n]+)");
        Check(entries.Count==1 && entries[0].Groups[1].Value.Trim()=="\"elevated\"","WINDOWS_SANDBOX_PROFILE_CHANGED");
    }
    static List<string> BackendArgs(J j,bool agy,string dir){
        string sid=j.S("session_id");bool write=j.S("mode")=="write";
        var args=new List<string>();
        if(agy){
            var deny=J.Arr("mcp(*)","execute_url(*)","read_url(*)","download_url(*)","command(git push)","command(git commit)");
            if(!write)deny.Add("command(*)").Add("write_file(*)");
            foreach(string k in new[]{".env",".ssh",".aws",".git-credentials",".npmrc","credentials.json","secrets.json"})
                deny.Add("read_file("+Path.Combine(dir,k).Replace('\\','/')+")");
            string options=J.Obj().Set("permissions",J.Obj().Set("deny",deny)).Set("toolPermission",write?"proceed-in-sandbox":"request-review").Set("enableTerminalSandbox",true).ToJson();
            args.AddRange(new[]{"--input-format","stream-json","--output-format","stream-json","--disable-slash-commands","--sandbox","--mode",write?"accept-edits":"plan","--settings",options,"--model",j.S("model")});
            if(sid!="")args.AddRange(new[]{"--resume",sid});
        }else{
            args.Add("exec");if(sid!="")args.Add("resume");
            // Explicitly disable the bridge even when user config is not loaded. This CLI requires a transport for each MCP entry.
            args.AddRange(new[]{"--json","--skip-git-repo-check","--ignore-user-config",
                "-c","mcp_servers.agy_codex_bridge.command=\"disabled-bridge-no-executable\"",
                "-c","mcp_servers.agy_codex_bridge.enabled=false",
                "-c","mcp_servers.agy_codex_bridge.enabled_tools=[]",
                // Keep the installed sandbox policy. Never elevate or relax it on failure.
                "-c","approval_policy=\"never\"","-m",j.S("model"),"-c","model_reasoning_effort=\""+j.S("effort")+"\""});
            if(Settings.GetBool("use_configured_windows_sandbox",false)){
                CheckCodexProfile(BinaryLocator.ResolveCodexBinary());
                args.AddRange(new[]{"-c","windows.sandbox=\"elevated\""});
            }
            string policy=write?"workspace-write":"read-only";
            if(sid=="")args.AddRange(new[]{"-C",dir,"--sandbox",policy});
            else args.AddRange(new[]{"-c","sandbox_mode=\""+policy+"\"",sid});
            args.Add("-");
        }
        return args;
    }
    static Outcome RunBackend(J j,string dir,string prompt,Stopwatch watch){
        var sw=Stopwatch.StartNew();var r=new Outcome();
        bool agy=j.S("backend")=="agy",reuse=agy&&j.S("isolation")=="shared"&&Settings.GetBool("process_reuse",true);
        string key=string.Join("|",j.S("task_chain_id"),dir,j.S("mode"),j.S("model"),j.S("effort"));
        string exe=agy?BinaryLocator.ResolveAgyBinary():BinaryLocator.ResolveCodexBinary();
#if TESTBRIDGE
        exe=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fixture.exe");
#endif
        Check(File.Exists(exe),"Backend executable unavailable");
        Managed proc=null;bool keep=false;
        try{
            lock(Gate){
                if(reuse&&Pool.TryGetValue(key,out proc)){
                    Pool.Remove(key);
                    if(!proc.Alive||proc.Session!=j.S("session_id")||proc.Session==""){proc.Dispose();proc=null;}
                }
                j.Set("reused",proc!=null);
            }
            if(proc==null)proc=new Managed(exe,BackendArgs(j,agy,dir),dir);
            lock(Gate){j.Set("launch_ms",sw.ElapsedMilliseconds);Save(j);}
            CheckStop(j,watch);
            string input=agy?J.Obj().Set("event","user").Set("message",J.Obj().Set("content",prompt)).ToJson():prompt;
            r.Sent=true;
            var writeTask=Task.Run(()=>proc.Send(input,!agy));
            while(!writeTask.Wait(100)){CheckStop(j,watch);if(sw.Elapsed.TotalSeconds>Setting("launch_seconds",30))throw new TimeoutException("Input timeout");}
            DateTime lastEvent=DateTime.UtcNow;
            bool gotFirst=false,terminal=false,commandFailed=false;
            int noProgress=0;
            while(true){
                CheckStop(j,watch);
                string line;
                if(!proc.Lines.TryTake(out line,120)){
                    if(proc.Lines.IsCompleted)break;
                    if(!gotFirst&&sw.Elapsed.TotalSeconds>Setting("launch_seconds",30)){
                        r.Error="Backend startup timeout. "+proc.Error;r.Transient=true;break;
                    }
                    if((DateTime.UtcNow-lastEvent).TotalSeconds>Setting("health_seconds",600)){
                        if(!proc.Alive)break;
                        Event(j,"health","Backend alive, waiting for output. CPU ms "+(long)proc.Proc.TotalProcessorTime.TotalMilliseconds);
                        lastEvent=DateTime.UtcNow;noProgress++;
                    }
                    continue;
                }
                J ev;if(!J.TryParse(line.Trim(),out ev)||ev.Kind!=JsonKind.Object)continue;
                if(!gotFirst){gotFirst=true;lock(Gate){j.Set("first_event_ms",sw.ElapsedMilliseconds);}}
                lastEvent=DateTime.UtcNow;
                lock(Gate)j.Set("last_progress",Now()).Set("quiet_alert",false);
                string type=ev.GetString("event",ev.S("type"));
                if(agy){
                    if(type=="init"){
                        r.Session=ev.S("conversation_id");
                        if(ev.Has("init")&&ev["init"].S("permission_mode")=="always-proceed")throw new IOException("Unsafe effective permission");
                    }else if(type=="step_update"&&ev.Has("step_update")){
                        var step=ev["step_update"];
                        if(step.S("state")!="ACTIVE"||step.S("tool_name")!="")Event(j,"step",step.S("step_type")+" "+step.S("state")+" "+step.S("tool_name"));
                    }else if(type=="result"||ev.Has("status")){
                        var data=ev["result"]??ev;
                        r.Text=data.S("response");r.Session=data.GetString("conversation_id",r.Session);
                        r.Error=data.S("error");r.Approval=data.S("status")=="WAITING";
                        r.Ok=data.S("status")=="SUCCESS"&&r.Text.Trim()!="";
                        r.Usage(data["usage"]);terminal=true;break;
                    }
                }else{
                    if(type=="thread.started")r.Session=ev.S("thread_id");
                    if(type=="item.completed"&&ev.Has("item")){
                        var item=ev["item"];
                        if(item.S("type")=="command_execution")commandFailed|=item.S("status")=="failed";
                        if(item.S("type")=="agent_message")r.Text=item.S("text");
                        else Event(j,"step",item.S("type")+" "+item.S("status"));
                    }
                    if(type=="turn.completed"){terminal=true;r.Usage(ev["usage"]);r.Ok=!string.IsNullOrWhiteSpace(r.Text);}
                    if(type=="turn.failed"||type=="error"){r.Error=ev.Has("error")?ev["error"].GetString("message",ev["error"].ToJson()):ev.S("message");r.Ok=false;}
                }
                if(r.Session!=""&&j.S("session_id")!=r.Session)lock(Gate){j.Set("session_id",r.Session);Save(j);}
            }
            if(!agy&&proc.Proc.WaitForExit(2000)&&proc.Proc.ExitCode!=0)r.Ok=false;
            if(r.Session=="")r.Session=j.S("session_id");
            if(!terminal||!r.Ok){
                if(r.Error=="")r.Error=proc.Error==""?"No successful terminal event":proc.Error;
                r.Transient=r.Transient||Regex.IsMatch(r.Error,@"(?i)(\b429\b|\b50[234]\b|network|temporar|rate.limit|timed out|connection.reset)");
                r.Approval=r.Approval||Regex.IsMatch(r.Error,@"(?i)(authentication required|login required|approval required|permission required)");
            }
            if(commandFailed){
                lock(Gate)j.Set("tool_warning",true);
                Event(j,"warning","Backend reported a failed command. Check validation and deliverables.");
            }
            if(r.Text.TrimStart().StartsWith("[APPROVAL_REQUIRED]")){r.Approval=true;r.Ok=false;}
            if(reuse&&r.Ok&&proc.Alive&&r.Session!=""){
                lock(Gate){proc.Used=DateTime.UtcNow;proc.Session=r.Session;Pool[key]=proc;keep=true;}
            }
        }finally{if(!keep&&proc!=null)proc.Dispose();}
        r.Ms=sw.ElapsedMilliseconds;
        return r;
    }

}
}
