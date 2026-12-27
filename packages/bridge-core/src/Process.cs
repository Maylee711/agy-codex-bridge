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
    internal static readonly object ProcessLaunchLock=new object();
    internal static Process StartProcessLocked(ProcessStartInfo psi){
        lock(ProcessLaunchLock){return Process.Start(psi);}
    }
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool CreatePipe(out IntPtr hReadPipe,out IntPtr hWritePipe,ref SecAttr lpPipeAttributes,uint nSize);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool SetHandleInformation(IntPtr hObject,uint dwMask,uint dwFlags);
    [DllImport("kernel32.dll",SetLastError=true)]static extern uint ResumeThread(IntPtr hThread);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool TerminateProcess(IntPtr hProcess,uint uExitCode);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList,int dwAttributeCount,int dwFlags,ref IntPtr lpSize);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList,uint dwFlags,IntPtr Attribute,IntPtr lpValue,IntPtr cbSize,IntPtr lpPreviousValue,IntPtr lpReturnSize);
    [DllImport("kernel32.dll",SetLastError=true)]static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="CreateProcessW")]
    static extern bool CreateProcessExW(string app,StringBuilder cmd,IntPtr psa,IntPtr tsa,bool inherit,uint flags,IntPtr env,string cwd,ref StartInfoEx startup,out Handles handles);
    [StructLayout(LayoutKind.Sequential)]struct SecAttr{public int nLength;public IntPtr lpSecurityDescriptor;public bool bInheritHandle;}
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]struct StartInfoEx{public StartInfo StartupInfo;public IntPtr lpAttributeList;}
    static Process StartSuspendedInJob(IntPtr job,ProcessStartInfo psi,out Stream stdinStream,out StreamReader stdoutReader,out StreamReader stderrReader){
        var envEntries=new List<KeyValuePair<string,string>>();
        foreach(string k in psi.EnvironmentVariables.Keys){
            if(!string.IsNullOrEmpty(k))envEntries.Add(new KeyValuePair<string,string>(k,psi.EnvironmentVariables[k]??""));
        }
        envEntries.Sort((a,b)=>string.Compare(a.Key,b.Key,StringComparison.OrdinalIgnoreCase));
        var envSb=new StringBuilder();
        foreach(var kv in envEntries)envSb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        envSb.Append('\0');
        byte[] envBytes=Encoding.Unicode.GetBytes(envSb.ToString());
        string cmdLine=QuoteWindowsArg(psi.FileName)+(string.IsNullOrEmpty(psi.Arguments)?"":(" "+psi.Arguments));

        lock(ProcessLaunchLock){
            IntPtr inR=IntPtr.Zero,inW=IntPtr.Zero,outR=IntPtr.Zero,outW=IntPtr.Zero,errR=IntPtr.Zero,errW=IntPtr.Zero,envPtr=IntPtr.Zero,attrList=IntPtr.Zero,handleBuf=IntPtr.Zero;
            bool attrInitialized=false;
            var sa=new SecAttr{nLength=Marshal.SizeOf(typeof(SecAttr)),lpSecurityDescriptor=IntPtr.Zero,bInheritHandle=true};
            try{
                Check(CreatePipe(out inR,out inW,ref sa,0)&&SetHandleInformation(inW,1,0),"Pipe creation failed (stdin)");
                Check(CreatePipe(out outR,out outW,ref sa,0)&&SetHandleInformation(outR,1,0),"Pipe creation failed (stdout)");
                Check(CreatePipe(out errR,out errW,ref sa,0)&&SetHandleInformation(errR,1,0),"Pipe creation failed (stderr)");

                IntPtr attrSize=IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero,1,0,ref attrSize);
                Check(attrSize!=IntPtr.Zero,"ProcThreadAttributeList size unavailable");
                attrList=Marshal.AllocHGlobal(attrSize);
                Check(InitializeProcThreadAttributeList(attrList,1,0,ref attrSize),"InitializeProcThreadAttributeList failed");
                attrInitialized=true;

                handleBuf=Marshal.AllocHGlobal(3*IntPtr.Size);
                Marshal.WriteIntPtr(handleBuf,0,inR);
                Marshal.WriteIntPtr(handleBuf,IntPtr.Size,outW);
                Marshal.WriteIntPtr(handleBuf,2*IntPtr.Size,errW);
                // PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002 -> child inherits ONLY [inR, outW, errW]
                Check(UpdateProcThreadAttribute(attrList,0,(IntPtr)0x00020002,handleBuf,(IntPtr)(3*IntPtr.Size),IntPtr.Zero,IntPtr.Zero),"UpdateProcThreadAttribute HANDLE_LIST failed");

                envPtr=Marshal.AllocHGlobal(envBytes.Length);
                Marshal.Copy(envBytes,0,envPtr,envBytes.Length);
                var siEx=new StartInfoEx{
                    StartupInfo=new StartInfo{size=Marshal.SizeOf(typeof(StartInfoEx)),flags=0x00000100,input=inR,output=outW,error=errW},
                    lpAttributeList=attrList
                };
                Handles h;
                // CREATE_SUSPENDED (0x4) | CREATE_UNICODE_ENVIRONMENT (0x400) | EXTENDED_STARTUPINFO_PRESENT (0x00080000) | CREATE_NO_WINDOW (0x08000000)
                if(!CreateProcessExW(psi.FileName,new StringBuilder(cmdLine),IntPtr.Zero,IntPtr.Zero,true,0x08080404u,envPtr,psi.WorkingDirectory,ref siEx,out h))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                CloseHandle(inR);inR=IntPtr.Zero;
                CloseHandle(outW);outW=IntPtr.Zero;
                CloseHandle(errW);errW=IntPtr.Zero;
                try{
                    if(!AssignProcessToJobObject(job,h.process)){
                        TerminateProcess(h.process,1);
                        throw new IOException("Backend cannot be confined to Job Object");
                    }
                    Process managedProc=Process.GetProcessById(h.pid);
                    GC.KeepAlive(managedProc.Handle);
                    if(ResumeThread(h.thread)==unchecked((uint)-1)){
                        TerminateProcess(h.process,1);
                        managedProc.Dispose();
                        throw new IOException("Failed to resume confined backend process");
                    }
                    stdinStream=new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(inW,true),FileAccess.Write,4096,false);inW=IntPtr.Zero;
                    stdoutReader=new StreamReader(new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(outR,true),FileAccess.Read,4096,false),Utf);outR=IntPtr.Zero;
                    stderrReader=new StreamReader(new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(errR,true),FileAccess.Read,4096,false),Utf);errR=IntPtr.Zero;
                    return managedProc;
                }finally{
                    CloseHandle(h.thread);
                    CloseHandle(h.process);
                }
            }catch{
                if(inR!=IntPtr.Zero)CloseHandle(inR);if(inW!=IntPtr.Zero)CloseHandle(inW);
                if(outR!=IntPtr.Zero)CloseHandle(outR);if(outW!=IntPtr.Zero)CloseHandle(outW);
                if(errR!=IntPtr.Zero)CloseHandle(errR);if(errW!=IntPtr.Zero)CloseHandle(errW);
                throw;
            }finally{
                if(attrInitialized)DeleteProcThreadAttributeList(attrList);
                if(attrList!=IntPtr.Zero)Marshal.FreeHGlobal(attrList);
                if(handleBuf!=IntPtr.Zero)Marshal.FreeHGlobal(handleBuf);
                if(envPtr!=IntPtr.Zero)Marshal.FreeHGlobal(envPtr);
            }
        }
    }
    class Managed:IDisposable {
        const int MaxLineChars=15728640;
        const int MaxLineBytes=15728640;
        public Process Proc;
        Stream stdinStream;
        IntPtr job;
        public string Error="";
        public volatile bool OversizedEvent;
        public string Session="";
        public string OwnerJobId="";
        public string WorkspaceRoot="";
        public volatile bool ExitUnverified;
        volatile bool exitVerified;
#if TESTBRIDGE
        public bool SimulateUnverifiedExit;
#endif
        public DateTime Used=DateTime.UtcNow;
        public readonly System.Collections.Concurrent.BlockingCollection<string> Lines=new System.Collections.Concurrent.BlockingCollection<string>(1024);
        volatile bool closed;
        public Managed(string exe,List<string> args,string cwd,string artifacts="",bool dsh=false,bool minimalEnv=false){
            job=CreateJobObject(IntPtr.Zero,null);
            Check(job!=IntPtr.Zero,"Job Object unavailable");
            IntPtr limits=Marshal.AllocHGlobal(144);
            try{
                Marshal.Copy(new byte[144],0,limits,144);
                Marshal.WriteInt32(limits,16,0x2000);
                Check(SetInformationJobObject(job,9,limits,144),"Process containment unavailable");
                var psi=new ProcessStartInfo(exe,BuildArgumentString(args)){
                    WorkingDirectory=cwd,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true,StandardOutputEncoding=Utf,StandardErrorEncoding=Utf};
                if(minimalEnv){
                    var keep=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                    foreach(string wk in new[]{"SystemRoot","WINDIR","COMSPEC","PATHEXT","SYSTEMDRIVE"}){
                        string wv=Environment.GetEnvironmentVariable(wk);
                        if(!string.IsNullOrEmpty(wv))keep[wk]=wv;
                    }
                    psi.EnvironmentVariables.Clear();
                    foreach(var kv in keep)psi.EnvironmentVariables[kv.Key]=kv.Value;
                }else{
                    BinaryLocator.EnsureStandardUserEnv(psi);
                }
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
                    if(!minimalEnv){
                        psi.EnvironmentVariables["PYTHONPYCACHEPREFIX"]=Path.Combine(artifacts,"pycache");
                        psi.EnvironmentVariables["CARGO_TARGET_DIR"]=Path.Combine(artifacts,"cargo");
                        psi.EnvironmentVariables["npm_config_cache"]=Path.Combine(artifacts,"npm");
                        psi.EnvironmentVariables["GOCACHE"]=Path.Combine(artifacts,"go");
                        psi.EnvironmentVariables["BRIDGE_BUILD_DIR"]=artifacts;
                    }
                    psi.EnvironmentVariables.Remove("NODE_OPTIONS");
                }
                // A child is an independent CLI, not an extension of the parent's Desktop RPC session.
                // Keep CODEX_HOME, DSH_HOME, permission profile, network policy and sandbox restrictions intact.
                foreach(string binding in new[]{"CODEX_APP_TOOLS_PIPE_PATH","CODEX_MCP_PARENT_BINDING","CODEX_MCP_PARENT_PID",
                        "CODEX_THREAD_ID","CODEX_SESSION_ID","CODEX_TOOL_CALL_ID","CODEX_INTERNAL_ORIGINATOR_OVERRIDE",
                        "CODEX_APP_RUNTIME_CLI_PATH","DSH_WEB_URL","DSH_WEB_MODE","DSH_PERMISSION_MODE","BRIDGE_MIGRATION_TOKEN"})
                    psi.EnvironmentVariables.Remove(binding);
                foreach(string k in psi.EnvironmentVariables.Keys.Cast<string>().ToArray())
                    if(Regex.IsMatch(k,@"(?i)(TOKEN|PASSWORD|PASSWD|SECRET|API_KEY|PRIVATE_KEY|ACCESS_KEY|CLIENT_KEY|CREDENTIAL|COOKIE|BEARER|CONNSTR|CONNECTION_STRING|DATABASE_URL|DSN)$"))psi.EnvironmentVariables.Remove(k);
                if(dsh){
                    psi.EnvironmentVariables["ELECTRON_RUN_AS_NODE"]="1";
                    psi.EnvironmentVariables.Remove("DSH_HOME");
                    if(!minimalEnv){
                        string dshHome=BinaryLocator.ResolveDshHome();
                        Check(!string.IsNullOrEmpty(dshHome)&&Directory.Exists(dshHome),"INVALID_DSH_HOME");
                        psi.EnvironmentVariables["DSH_HOME"]=dshHome;
                    }
                    psi.EnvironmentVariables.Remove("NODE_OPTIONS");
                }
                // The npm distribution has its own sandbox helpers and is not the registered Desktop core.
                string package=Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(exe)),"codex-package.json");
                if(Path.GetFileName(exe).Equals("codex.exe",StringComparison.OrdinalIgnoreCase)&&File.Exists(package)
                  && File.Exists(Path.Combine(Path.GetDirectoryName(package),@"codex-resources\codex-command-runner.exe")))
                    psi.EnvironmentVariables.Remove("CODEX_WINDOWS_REGISTERED_CORE");
                StreamReader outReader,errReader;
                Proc=StartSuspendedInJob(job,psi,out stdinStream,out outReader,out errReader);
                Task.Run(()=>Pump(outReader,false));
                Task.Run(()=>Pump(errReader,true));
            }catch{CloseHandle(job);throw;}finally{Marshal.FreeHGlobal(limits);}
        }
        async Task Pump(StreamReader reader,bool err){
            var line=new StringBuilder();var chunk=new char[4096];
            try{
                using(reader){
                    while(!closed){
                        int n=await reader.ReadAsync(chunk,0,chunk.Length).ConfigureAwait(false);
                        if(n==0){if(line.Length>0)Push(line.ToString(),err);break;}
                        for(int i=0;i<n&&!closed;i++){
                            if(chunk[i]=='\n'){Push(line.ToString(),err);line.Clear();}
                            else if(line.Length<=MaxLineChars)line.Append(chunk[i]);
                        }
                    }
                }
            }catch(Exception e){if(!closed)Error=Cut(Clean(e.Message),400);}
            finally{if(!err)Lines.CompleteAdding();}
        }
        void Push(string line,bool err){
            if(line.Length>MaxLineChars||(!err&&Utf.GetByteCount(line)>MaxLineBytes)){OversizedEvent=true;Error="Oversized backend event";return;}
            if(err){if(!string.IsNullOrWhiteSpace(line)){string merged=Error+" "+Clean(line.Trim());Error=merged.Substring(Math.Max(0,merged.Length-800));}return;}
            while(!closed&&!Lines.TryAdd(line,200)){}
        }
        public void CloseInput(){try{if(stdinStream!=null)stdinStream.Close();}catch{}}
        public void Send(string input,bool close){
            byte[] data=Utf.GetBytes(input+"\n");stdinStream.Write(data,0,data.Length);stdinStream.Flush();
            if(close)CloseInput();
        }
        public bool Alive{get{return !closed&&!Proc.HasExited;}}
        public void Dispose(){Dispose(3000);}
        public void Dispose(int maxWaitMs){
            if(ExitUnverified)throw new IOException("PROCESS_EXIT_UNVERIFIED");
            if(closed){
                if(!exitVerified)throw new IOException("PROCESS_EXIT_UNVERIFIED");
                return;
            }
            closed=true;
            CloseInput();
            int maxRetries=Math.Max(4,(maxWaitMs+24)/25);
            try{
                IntPtr accounting=Marshal.AllocHGlobal(48);
                try{
                    TerminateJobObject(job,1);
#if TESTBRIDGE
                    if(SimulateUnverifiedExit){ExitUnverified=true;throw new IOException("PROCESS_EXIT_UNVERIFIED");}
#endif
                    for(int retry=0;;retry++){
                        if(QueryInformationJobObject(job,1,accounting,48,IntPtr.Zero)&&Marshal.ReadInt32(accounting,40)==0){exitVerified=true;break;}
                        if(retry>maxRetries){ExitUnverified=true;throw new IOException("PROCESS_EXIT_UNVERIFIED");}
                        Thread.Sleep(25);
                    }
                }finally{Marshal.FreeHGlobal(accounting);}
            }catch{
                ExitUnverified=true;
                throw;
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
    static readonly Dictionary<string,int> RetiringChains=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string,int> RetiringWorkspaces=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
    static void BeginRetireTrackingLocked(string chain,string wsRoot){
        if(!string.IsNullOrEmpty(chain)){int n;RetiringChains.TryGetValue(chain,out n);RetiringChains[chain]=n+1;}
        if(!string.IsNullOrEmpty(wsRoot)){int n;RetiringWorkspaces.TryGetValue(wsRoot,out n);RetiringWorkspaces[wsRoot]=n+1;}
    }
    static void EndRetireTracking(string chain,string wsRoot){
        lock(Gate){
            if(!string.IsNullOrEmpty(chain)){
                int n;if(RetiringChains.TryGetValue(chain,out n)){if(n<=1)RetiringChains.Remove(chain);else RetiringChains[chain]=n-1;}
            }
            if(!string.IsNullOrEmpty(wsRoot)){
                int n;if(RetiringWorkspaces.TryGetValue(wsRoot,out n)){if(n<=1)RetiringWorkspaces.Remove(wsRoot);else RetiringWorkspaces[wsRoot]=n-1;}
            }
            Monitor.PulseAll(Gate);
        }
    }
    static void WaitPendingRetirements(string wsRoot,string chain=""){
        lock(Gate){
            var sw=Stopwatch.StartNew();
            while(sw.ElapsedMilliseconds<5000&&(
                (!string.IsNullOrEmpty(chain)&&RetiringChains.ContainsKey(chain))||
                (!string.IsNullOrEmpty(wsRoot)&&RetiringWorkspaces.Keys.Any(r=>Overlap(r,wsRoot))))){
                Monitor.Wait(Gate,50);
            }
        }
    }
    static void AssertWorkspaceExitVerified(string wsRoot,J self=null){
        if(self!=null)Check(!self.GetBool("exit_unverified"),"PROCESS_EXIT_UNVERIFIED");
        if(!string.IsNullOrEmpty(wsRoot)){
            Check(!RetiringWorkspaces.Keys.Any(r=>Overlap(r,wsRoot)),"PROCESS_EXIT_UNVERIFIED");
            Check(!Jobs.Any(x=>x.GetBool("exit_unverified")&&x.S("mode")=="write"&&Overlap(x.S("root"),wsRoot)),"PROCESS_EXIT_UNVERIFIED");
        }
    }
    static void WaitCommittingOverlapLocked(string wsRoot,J exclude=null){
        if(string.IsNullOrEmpty(wsRoot))return;
        while(Jobs.Any(x=>x!=exclude&&Active(x)&&x.S("phase")=="committing"&&Overlap(x.S("root"),wsRoot))){
            Monitor.Wait(Gate,50);
        }
    }
    static void QuarantineExitUnverified(string jobId,J excludeCommit=null){
        if(string.IsNullOrEmpty(jobId))return;
        lock(Gate){
            var target=JobId(jobId);
            if(target==null)return;
            WaitCommittingOverlapLocked(target.S("root"),excludeCommit??target);
            target.Set("exit_unverified",true).Set("cancelled",false);
            if(!Active(target)){
                target.Set("status","interrupted").Set("phase","interrupted").Set("message","PROCESS_EXIT_UNVERIFIED");
            }
            Save(target);
            Monitor.PulseAll(Gate);
        }
    }
    static void DisposeManagedSafely(Managed p,J currentJob=null,bool rethrow=true,int maxWaitMs=3000,string trackedChain="",string trackedRoot=""){
        if(p==null){if(trackedChain!=""||trackedRoot!="")EndRetireTracking(trackedChain,trackedRoot);return;}
        try{p.Dispose(maxWaitMs);}
        catch(Exception ex){
            if(p.ExitUnverified||ex.Message.Contains("PROCESS_EXIT_UNVERIFIED")){
                HealthError="PROCESS_EXIT_UNVERIFIED";
                if(!string.IsNullOrEmpty(p.OwnerJobId))QuarantineExitUnverified(p.OwnerJobId,currentJob);
                if(currentJob!=null){
                    lock(Gate){
                        WaitCommittingOverlapLocked(currentJob.S("root"),currentJob);
                        currentJob.Set("exit_unverified",true).Set("cancelled",false);
                        Save(currentJob);
                        Monitor.PulseAll(Gate);
                    }
                    QuarantineExitUnverified(currentJob.S("job_id"),currentJob);
                }
            }else{
                HealthError=Cut(Clean(ex.Message),200);
            }
            if(rethrow)throw;
        }finally{
            if(trackedChain!=""||trackedRoot!="")EndRetireTracking(trackedChain,trackedRoot);
        }
    }
    static void Retire(string chain){
        if(string.IsNullOrEmpty(chain))return;
        var evicted=new List<Tuple<Managed,string,string>>();
        lock(Gate){
            foreach(var k in Pool.Keys.Where(x=>x.StartsWith(chain+"|")).ToList()){
                var p=Pool[k];Pool.Remove(k);
                BeginRetireTrackingLocked(chain,p.WorkspaceRoot);
                evicted.Add(Tuple.Create(p,chain,p.WorkspaceRoot));
            }
        }
        foreach(var item in evicted)DisposeManagedSafely(item.Item1,null,false,3000,item.Item2,item.Item3);
    }
    static void Reap(){
        var evicted=new List<Tuple<Managed,string,string>>();
        lock(Gate){
            foreach(var k in Pool.Keys.Where(x=>!Pool[x].Alive||(DateTime.UtcNow-Pool[x].Used).TotalSeconds>Setting("process_idle_seconds",600)).ToList()){
                var p=Pool[k];Pool.Remove(k);
                string c=k.Split('|')[0];
                BeginRetireTrackingLocked(c,p.WorkspaceRoot);
                evicted.Add(Tuple.Create(p,c,p.WorkspaceRoot));
            }
        }
        foreach(var item in evicted){
            var target=item;
            ThreadPool.QueueUserWorkItem(delegate{DisposeManagedSafely(target.Item1,null,false,3000,target.Item2,target.Item3);});
        }
    }
    static void StopPool(){
        var all=new List<Tuple<Managed,string,string>>();
        lock(Gate){
            foreach(var kv in Pool){
                string c=kv.Key.Split('|')[0];
                BeginRetireTrackingLocked(c,kv.Value.WorkspaceRoot);
                all.Add(Tuple.Create(kv.Value,c,kv.Value.WorkspaceRoot));
            }
            Pool.Clear();
        }
        foreach(var item in all)DisposeManagedSafely(item.Item1,null,false,3000,item.Item2,item.Item3);
    }
    static void CheckCodexProfile(string exe){
        string vendor=Path.Combine(BinaryLocator.BridgeRootDir,@"runtime\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc");
        Check(Same(exe,Path.Combine(vendor,@"bin\codex.exe")),"PINNED_CODEX_CLI_REQUIRED");
        Check(Same(Digest(exe),"AB1015A9CA50A0CB7CBC97A80B7D4F8F91472A5F9D66C44DB25EB357B9D56F50") &&
              Same(Digest(Path.Combine(vendor,@"codex-resources\codex-command-runner.exe")),"4DB556BEDC4E4063CF422466129D28E239F0C0A54BEDDEF1C46BEC47B8827AA8") &&
              Same(Digest(Path.Combine(vendor,@"codex-resources\codex-windows-sandbox-setup.exe")),"D42C68044FD900BEC1D8F9A4D7EB9ED1DE82460715AD7A0B4D5A5E19C73309B3"),
              "CODEX_RUNTIME_INTEGRITY_FAILURE");
        // Only mirror the existing setting. Refuse missing, changed or ambiguous profiles.
        var text=Read(Path.Combine(BinaryLocator.ResolveCodexHome(),"config.toml"));
        var sections=Regex.Matches(text,@"(?ms)^[ \t]*\[windows\][ \t]*\r?\n(.*?)(?=^[ \t]*\[|\z)");
        Check(sections.Count==1,"WINDOWS_SANDBOX_PROFILE_MISSING");
        var entries=Regex.Matches(sections[0].Groups[1].Value,@"(?m)^[ \t]*sandbox[ \t]*=[ \t]*([^\r\n]+)");
        Check(entries.Count==1 && entries[0].Groups[1].Value.Trim()=="\"elevated\"","WINDOWS_SANDBOX_PROFILE_CHANGED");
    }
    internal static J ValidateDshYamlManaged(string patchFile,string expectedExe,int timeoutMs=10000){
        Check(!string.IsNullOrWhiteSpace(patchFile)&&File.Exists(patchFile),"DSH_YAML_FILE_MISSING");
        Check(!string.IsNullOrWhiteSpace(expectedExe),"EXPECTED_BRIDGE_EXE_MISSING");
        string dshExe=BinaryLocator.ResolveDshBinary();
        Check(!string.IsNullOrEmpty(dshExe)&&File.Exists(dshExe),"TRUSTED_DSH_BINARY_UNAVAILABLE");
        if(Production)Check(BinaryLocator.IsTrustedProductionDshPath(dshExe,true),"TRUSTED_DSH_BINARY_UNAVAILABLE");
        string asarYaml=Path.Combine(Path.GetDirectoryName(dshExe),@"resources\app.asar\dsh\node_modules\yaml");
        string yamlText=File.ReadAllText(patchFile,Utf);
        string js=
            "const fs=require('fs');const raw=fs.readFileSync(0,'utf8').trim();"+
            "const inp=JSON.parse(raw.charCodeAt(0)===0xFEFF?raw.slice(1):raw);"+
            "const yaml=require(inp.yamlMod);const doc=yaml.parse(inp.yaml);"+
            "if(!Array.isArray(doc))throw new Error('cordis.patch.yml root must be a YAML sequence');"+
            "let found=null,idHits=0,serverHits=0;"+
            "function chk(o,pDis){if(!o||typeof o!=='object')return;const dis=Boolean(pDis||o.disabled===true);"+
            "if(o.id==='mcp-agy-codex-bridge'){idHits++;"+
            "if(dis||o.name!=='@deepseek-ai/dsh-mcp-manager/server'||!o.config||o.config.serverName!=='agy_codex_bridge'||o.config.transport!=='stdio'||o.config.command!==inp.exe||!Array.isArray(o.config.args)||o.config.args.join(' ')!=='mcp')throw new Error('Invalid or disabled mcp-agy-codex-bridge entry');"+
            "found=o.config;}"+
            "if(o.config&&o.config.serverName==='agy_codex_bridge')serverHits++;"+
            "if(o.config&&o.config.servers&&Object.prototype.hasOwnProperty.call(o.config.servers,'agy_codex_bridge'))serverHits++;}"+
            "for(const r of doc){if(!r||typeof r!=='object')throw new Error('Invalid patch row');chk(r,false);if(Array.isArray(r.insert))for(const it of r.insert)chk(it,r.disabled===true);}"+
            "if(!found||idHits!==1||serverHits!==1)throw new Error('Expected unique mcp-agy-codex-bridge registration, got idHits='+idHits+' serverHits='+serverHits);"+
            "console.log(JSON.stringify(found));";
        string payload=J.Obj().Set("yamlMod",asarYaml.Replace('\\','/')).Set("yaml",yamlText).Set("exe",expectedExe).ToJson();
        string probeTemp=Path.Combine(BinaryLocator.CacheDir,"yamlval-"+ID());
        PrivateDirectory(probeTemp);
        try{
            var sw=Stopwatch.StartNew();
            var m=new Managed(dshExe,new List<string>{"-e",js},Path.GetDirectoryName(dshExe),probeTemp,true,true);
            try{
                var sendTask=Task.Run(()=>m.Send(payload,true));
                while(!sendTask.Wait(50)){
                    if(sw.ElapsedMilliseconds>=timeoutMs)throw new TimeoutException("DSH YAML validation stdin write timed out");
                }
                var sb=new StringBuilder();
                while(sw.ElapsedMilliseconds<timeoutMs){
                    string line;
                    if(m.Lines.TryTake(out line,50))sb.AppendLine(line);
                    else if(m.Lines.IsCompleted)break;
                }
                int rem=Math.Max(50,timeoutMs-(int)sw.ElapsedMilliseconds);
                if(!m.Proc.WaitForExit(rem)||sw.ElapsedMilliseconds>=timeoutMs)
                    throw new TimeoutException("DSH YAML validation timed out");
                string rest;
                while(sw.ElapsedMilliseconds<timeoutMs&&m.Lines.TryTake(out rest,10))sb.AppendLine(rest);
                if(m.Proc.ExitCode!=0)throw new IOException("DSH YAML validation failed: "+m.Error);
                J cfg=J.Parse(sb.ToString().Trim());
                return J.Obj().Set("valid",true).Set("dsh_binary",dshExe).Set("config",cfg);
            }finally{
                m.Dispose(Math.Max(100,timeoutMs-(int)sw.ElapsedMilliseconds));
            }
        }finally{
            try{if(Directory.Exists(probeTemp))Directory.Delete(probeTemp,true);}catch{}
        }
    }
    internal static string RunManagedDshProbe(string exe,string llmEntry,int timeoutMs){
        string probeJs=
            "const fs=require('fs');const p="+J.Str(llmEntry).ToJson()+";const t=fs.readFileSync(p,'utf8');"+
            "const syms={};"+
            "for(const sm of t.matchAll(/const\\s+([A-Z0-9_]+_REASONING_EFFORT)\\s*=\\s*brandString\\(\"([^\"]+)\"\\)/g)){syms[sm[1]]=sm[2];}"+
            "function parseEfforts(varName){"+
            "const em=t.match(new RegExp('const\\\\s+'+varName+'\\\\s*=\\\\s*\\\\[([\\\\s\\\\S]*?)\\\\];'));"+
            "if(!em)return {complete:false,items:[],raw_blocks:0,failed_blocks:1,duplicate_ids:0};"+
            "const body=em[1].trim();"+
            "if(!body)return {complete:false,items:[],raw_blocks:0,failed_blocks:1,duplicate_ids:0};"+
            "const blocks=body.split(/\\},\\s*\\{/);"+
            "const arr=[];const seen=new Set();let failed=0,dups=0;"+
            "for(const b of blocks){"+
            "const idSym=b.match(/id:\\s*([A-Z0-9_]+_REASONING_EFFORT)/);"+
            "const idLit=b.match(/id:\\s*\"([^\"]+)\"/);"+
            "const nmM=b.match(/name:\\s*\"([^\"]+)\"/);"+
            "const dsM=b.match(/description:\\s*\"([^\"]+)\"/);"+
            "const id=idSym?syms[idSym[1]]:(idLit?idLit[1]:'');"+
            "const norm=id?String(id).trim().toLowerCase():'';"+
            "if(!norm){failed++;continue;}"+
            "if(seen.has(norm)){dups++;continue;}"+
            "seen.add(norm);"+
            "arr.push({id:norm,label:nmM?nmM[1]:id,description:dsM?dsM[1]:''});"+
            "}"+
            "return {complete:blocks.length>0&&failed===0&&dups===0&&arr.length===blocks.length,items:arr,raw_blocks:blocks.length,failed_blocks:failed,duplicate_ids:dups};"+
            "}"+
            "const stdRes=parseEfforts('REASONING_EFFORTS');"+
            "const offRes=parseEfforts('OFF_ONLY_REASONING_EFFORTS');"+
            "const fallbackStd=[{id:'off',label:'Off',description:''},{id:'low',label:'Low',description:''},{id:'high',label:'High',description:''},{id:'max',label:'Max',description:''}];"+
            "const fallbackOff=[{id:'off',label:'Off',description:''}];"+
            "const fullEff=stdRes.complete?stdRes.items:fallbackStd;"+
            "const offOnlyEff=offRes.complete?offRes.items:fallbackOff;"+
            "const stdSrc=stdRes.complete?'parsed':(stdRes.items.length>0?'partial':'fallback');"+
            "const offSrc=offRes.complete?'parsed':(offRes.items.length>0?'partial':'fallback');"+
            "const models=[];let modelsComplete=false;let mRaw=0,mFailed=0,mDups=0;"+
            "const m=t.match(/const DEFAULT_MODELS\\s*=\\s*\\[([\\s\\S]*?)\\];/);"+
            "if(m&&m[1].trim()){"+
            "const mBlocks=m[1].trim().split(/\\},\\s*\\{/);mRaw=mBlocks.length;const mSeen=new Set();"+
            "for(const b of mBlocks){"+
            "const idM=b.match(/id:\\s*\"([^\"]+)\"/);"+
            "const nmM=b.match(/name:\\s*\"([^\"]+)\"/);"+
            "const offOnly=/thinking:\\s*\"disabled\"/.test(b);"+
            "if(!idM||!idM[1].trim()){mFailed++;continue;}"+
            "const mid=idM[1].trim();"+
            "if(mSeen.has(mid)){mDups++;continue;}"+
            "mSeen.add(mid);"+
            "models.push({id:mid,display_name:nmM?nmM[1]:mid,default_effort:offOnly?'off':'high',efforts:offOnly?offOnlyEff:fullEff,efforts_source:offOnly?offSrc:stdSrc});"+
            "}"+
            "modelsComplete=mRaw>0&&mFailed===0&&mDups===0&&models.length===mRaw;"+
            "}"+
            "const parsedComplete=Boolean(stdRes.complete&&offRes.complete&&modelsComplete);"+
            "const overallSrc=(stdRes.complete&&offRes.complete)?'parsed':((stdRes.items.length>0||offRes.items.length>0)?'partial':'fallback');"+
            "console.log(JSON.stringify({parsed_complete:parsedComplete,efforts_source:overallSrc,parse_stats:{std_raw:stdRes.raw_blocks,std_failed:stdRes.failed_blocks,std_dups:stdRes.duplicate_ids,off_raw:offRes.raw_blocks,off_failed:offRes.failed_blocks,off_dups:offRes.duplicate_ids,models_raw:mRaw,models_failed:mFailed,models_dups:mDups},models}));";
        if(Production)Check(BinaryLocator.IsTrustedProductionDshPath(exe,true),"TRUSTED_DSH_BINARY_UNAVAILABLE");
        string probeTemp=Path.Combine(BinaryLocator.CacheDir,"probe-"+ID());
        PrivateDirectory(probeTemp);
        try{
            var sw=Stopwatch.StartNew();
            var m=new Managed(exe,new List<string>{"-"},Path.GetDirectoryName(exe),probeTemp,true,true);
            try{
                var sendTask=Task.Run(()=>m.Send(probeJs,true));
                while(!sendTask.Wait(50)){
                    if(sw.ElapsedMilliseconds>=timeoutMs)throw new IOException("DSH 模型查询写入超时");
                }
                var sb=new StringBuilder();
                while(sw.ElapsedMilliseconds<timeoutMs){
                    string line;
                    if(m.Lines.TryTake(out line,100))sb.AppendLine(line);
                    else if(m.Lines.IsCompleted)break;
                }
                if(!m.Proc.WaitForExit(Math.Max(100,timeoutMs-(int)sw.ElapsedMilliseconds))||sw.ElapsedMilliseconds>=timeoutMs)
                    throw new IOException("DSH 模型查询超过 "+(timeoutMs/1000)+" 秒");
                string rest;
                while(sw.ElapsedMilliseconds<timeoutMs&&m.Lines.TryTake(out rest,10))sb.AppendLine(rest);
                if(m.Proc.ExitCode!=0)throw new IOException("DSH 模型查询失败");
                return sb.ToString();
            }finally{
                m.Dispose(Math.Max(100,timeoutMs-(int)sw.ElapsedMilliseconds));
            }
        }finally{
            try{if(Directory.Exists(probeTemp))Directory.Delete(probeTemp,true);}catch{}
        }
    }
    static bool TryGetNonNegativeInt64(J obj,string key,out long val){
        val=-1;
        if(obj==null||!obj.Has(key))return false;
        J node=obj[key];
        if(node==null||node.Kind!=JsonKind.Number)return false;
        return long.TryParse(node.ToJson(),NumberStyles.None,CultureInfo.InvariantCulture,out val)&&val>=0;
    }
    static string ExtractDshError(J obj){
        if(obj==null||obj.Kind!=JsonKind.Object)return "";
        J err=obj.Has("error")&&obj["error"]!=null&&obj["error"].Kind==JsonKind.Object?obj["error"]:obj;
        if(err.Has("reason")&&err["reason"]!=null&&err["reason"].Kind==JsonKind.Object&&err["reason"].Has("error")&&err["reason"]["error"].Kind==JsonKind.Object)
            err=err["reason"]["error"];
        string code=err.S("code"),msg=err.GetString("message",obj.S("message"));
        if(code==""&&obj.S("code")!="")code=obj.S("code");
        if(msg=="")msg=err.ToJson();
        return code!=""?(code+": "+msg):msg;
    }
    static string WriteDshOverlay(J j){
        string provider=BootSettingString("dsh_provider","deepseek-account");
        string model=j.S("model").Trim(),effort=j.S("effort").Trim().ToLowerInvariant();
        Check(Regex.IsMatch(provider,@"\A[a-zA-Z0-9._-]{1,64}\z")&&Regex.IsMatch(model,@"\A[a-zA-Z0-9._-]{1,128}\z")&&(effort==""||Regex.IsMatch(effort,@"\A[a-zA-Z0-9._-]{1,32}\z")),"INVALID_DSH_SELECTION");
        var yml=new StringBuilder();
        yml.AppendLine("- id: credentials");
        yml.AppendLine("  name: '@deepseek-ai/dsh-credentials-local'");
        yml.AppendLine("  disabled: false");
        if(Same(provider,"deepseek-account")){
            yml.AppendLine("- id: authorization");
            yml.AppendLine("  name: '@deepseek-ai/dsh-authorization'");
            yml.AppendLine("  disabled: false");
            yml.AppendLine("- id: deepseek-account");
            yml.AppendLine("  name: '@deepseek-ai/dsh-deepseek-account'");
            yml.AppendLine("  disabled: false");
            yml.AppendLine("  config:");
            yml.AppendLine("    desktopPlatform: 'win32'");
        }
        yml.AppendLine("- id: agent-default-model");
        yml.AppendLine("  name: '@deepseek-ai/dsh-agent-default-model'");
        yml.AppendLine("  config:");
        yml.AppendLine("    provider: '"+provider+"'");
        yml.AppendLine("    model: '"+model+"'");
        if(effort!=""&&effort!="default")yml.AppendLine("    reasoningEffort: '"+effort+"'");
        string overlay=PathFor(j,"dsh-overlay-"+ID()+".yml");
        try{
            Atomic(overlay,yml.ToString());
            File.SetAttributes(overlay,FileAttributes.ReadOnly);
            Check((File.GetAttributes(overlay)&FileAttributes.ReadOnly)!=0,"DSH_OVERLAY_READONLY_FAILED");
        }catch{
            try{if(File.Exists(overlay)){File.SetAttributes(overlay,FileAttributes.Normal);File.Delete(overlay);}}catch{}
            throw;
        }
        return overlay;
    }
    static List<string> BackendArgs(J j,string backend,string dir,string dshExe="",string dshOverlay="",string dshTemp=""){
        string sid=j.S("session_id");bool write=j.S("mode")=="write";
        var args=new List<string>();
        if(backend=="agy"){
            var deny=J.Arr("mcp(*)","execute_url(*)","read_url(*)","download_url(*)","command(git push)","command(git commit)");
            if(!write)deny.Add("command(*)").Add("write_file(*)");
            foreach(string k in new[]{".env",".ssh",".aws",".git-credentials",".npmrc","credentials.json","secrets.json"})
                deny.Add("read_file("+Path.Combine(dir,k).Replace('\\','/')+")");
            string options=J.Obj().Set("permissions",J.Obj().Set("deny",deny)).Set("toolPermission",write?"proceed-in-sandbox":"request-review").Set("enableTerminalSandbox",true).ToJson();
            args.AddRange(new[]{"--input-format","stream-json","--output-format","stream-json","--disable-slash-commands","--sandbox","--mode",write?"accept-edits":"plan","--settings",options,"--model",j.S("model")});
            if(sid!="")args.AddRange(new[]{"--resume",sid});
        }else if(backend=="dsh"){
            string cli="fixture-dsh-cli.js";
#if !TESTBRIDGE
            cli=BinaryLocator.ResolveDshCliEntry(dshExe);
            Check(!string.IsNullOrEmpty(cli),"DSH CLI entry unavailable");
#endif
            string policy=write?"workspace-write":"read-only";
            args.AddRange(new[]{"--expose-internals",cli,"--profile","headless","--patch",dshOverlay,"--json","--permission-mode",policy,"--approval-policy","never"});
            if(write&&!string.IsNullOrEmpty(dshTemp)&&Directory.Exists(dshTemp)){
                string realTemp=BinaryLocator.ResolveRealPath(dshTemp);
                Check(Same(realTemp,dshTemp)&&realTemp.StartsWith(Path.Combine(Home,"jobs")+"\\",StringComparison.OrdinalIgnoreCase),"INVALID_DSH_TEMP_DIRECTORY");
                args.AddRange(new[]{"--add-dir",realTemp});
            }
            if(CanResumeNatively(j,dir))args.AddRange(new[]{"--session-id",sid});
            args.Add("-");
        }else{
            args.Add("exec");if(sid!="")args.Add("resume");
            // Explicitly disable the bridge even when user config is not loaded. This CLI requires a transport for each MCP entry.
            args.AddRange(new[]{"--json","--skip-git-repo-check","--ignore-user-config",
                "-c","mcp_servers.agy_codex_bridge.command=\"disabled-bridge-no-executable\"",
                "-c","mcp_servers.agy_codex_bridge.enabled=false",
                "-c","mcp_servers.agy_codex_bridge.enabled_tools=[]",
                // Keep the installed sandbox policy. Never elevate or relax it on failure.
                "-c","approval_policy=\"never\"","-m",j.S("model"),"-c","model_reasoning_effort=\""+j.S("effort")+"\""});
            if(BootSettingBool("use_configured_windows_sandbox",false)){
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
    internal static string EnsureBackendExecutableReady(string backend){
        bool agy=backend=="agy",dsh=backend=="dsh";
        string exe=agy?BinaryLocator.ResolveAgyBinary():dsh?BinaryLocator.ResolveDshBinary():BinaryLocator.ResolveCodexBinary();
#if TESTBRIDGE
        exe=BinaryLocator.IsTestBackendDisabled(backend)?null:Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fixture.exe");
#endif
        if(string.IsNullOrEmpty(exe)||!File.Exists(exe))
            throw new BridgeException("BACKEND_NOT_INSTALLED","BACKEND_NOT_INSTALLED: "+backend+" 可执行程序不可用");
        if(dsh&&Production&&!BinaryLocator.IsTrustedProductionDshPath(exe,true))
            throw new BridgeException("TRUSTED_DSH_BINARY_UNAVAILABLE","TRUSTED_DSH_BINARY_UNAVAILABLE: DeepSeek Harness 签名或 ASAR 完整性校验未通过");
        return exe;
    }
    static Outcome RunBackend(J j,string dir,string prompt,Stopwatch watch,Action markLaunched=null){
        var sw=Stopwatch.StartNew();var r=new Outcome();
        string backend=j.S("backend");
        bool agy=backend=="agy",dsh=backend=="dsh",reuse=agy&&j.S("isolation")=="shared"&&Settings.GetBool("process_reuse",true);
        string key=string.Join("|",j.S("task_chain_id"),dir,j.S("mode"),j.S("model"),j.S("effort"));
        string exe=EnsureBackendExecutableReady(backend);
        Managed proc=null;bool keep=false;string dshOverlay="",dshTemp="";
        try{
            if(dsh)dshOverlay=WriteDshOverlay(j);
            if(dsh&&j.S("mode")=="write"){
                dshTemp=PathFor(j,"dsh-temp-"+ID());
                PrivateDirectory(dshTemp);
                Check(Same(BinaryLocator.ResolveRealPath(dshTemp),dshTemp),"INVALID_DSH_TEMP_DIRECTORY");
            }
            Managed evicted=null;
            string wsRoot=j.S("root");
            lock(Gate){
                if(reuse&&Pool.TryGetValue(key,out proc)){
                    Pool.Remove(key);
                    if(!proc.Alive||proc.Session!=j.S("session_id")||proc.Session==""){
                        BeginRetireTrackingLocked(j.S("task_chain_id"),proc.WorkspaceRoot);
                        evicted=proc;proc=null;
                    }
                }
                if(proc!=null){proc.OwnerJobId=j.S("job_id");proc.WorkspaceRoot=wsRoot;}
                j.Set("reused",proc!=null);
            }
            if(evicted!=null)DisposeManagedSafely(evicted,null,true,3000,j.S("task_chain_id"),evicted.WorkspaceRoot);
            if(proc==null){
                proc=new Managed(exe,BackendArgs(j,backend,dir,exe,dshOverlay,dshTemp),dir,dshTemp,dsh);
                proc.OwnerJobId=j.S("job_id");
                proc.WorkspaceRoot=wsRoot;
            }
            if(markLaunched!=null)markLaunched();
#if TESTBRIDGE
            if(j.S("request_id").StartsWith("test-exit-unverified",StringComparison.OrdinalIgnoreCase))proc.SimulateUnverifiedExit=true;
#endif
            lock(Gate){j.Set("launch_ms",sw.ElapsedMilliseconds);Save(j);}
            CheckStop(j,watch);
            string input=agy?J.Obj().Set("event","user").Set("message",J.Obj().Set("content",prompt)).ToJson():prompt;
            r.Sent=true;
            var writeTask=Task.Run(()=>proc.Send(input,!agy));
            while(!writeTask.Wait(100)){CheckStop(j,watch);if(sw.Elapsed.TotalSeconds>Setting("launch_seconds",30))throw new TimeoutException("Input timeout");}
            DateTime lastEvent=DateTime.UtcNow;
            bool gotFirst=false,terminal=false,commandFailed=false;
            int noProgress=0;
            var dshStartedSteps=new HashSet<string>(StringComparer.Ordinal);
            var dshEndedSteps=new HashSet<string>(StringComparer.Ordinal);
            long dshInput=0,dshOutput=0,dshCached=0;
            bool dshUsageComplete=true,dshCacheComplete=true;
            var dshTools=new Dictionary<string,string>(StringComparer.Ordinal);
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
                string trimmed=line.Trim();
                J ev;
                if(!J.TryParse(trimmed,out ev)||ev.Kind!=JsonKind.Object){
                    if(dsh&&trimmed.Length>0&&!trimmed.StartsWith("[",StringComparison.Ordinal)){
                        dshUsageComplete=false;r.Error="DSH malformed JSON line";r.Ok=false;break;
                    }
                    continue;
                }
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
                }else if(dsh){
                    if(type=="session"){
                        r.Session=ev.S("sessionId");
                        string repCwd=ev.GetString("cwd",dir);
                        if(r.Session!="")lock(Gate)j.Set("dsh_session_cwd",repCwd);
                    }else if(type=="tool_call"){
                        string toolName=ev.S("tool"),callId=ev.S("callId");
                        if(callId!="")dshTools[callId]=toolName;
                        Event(j,"step","tool_call "+toolName);
                    }else if(type=="tool_result"){
                        string status=ev.S("status"),callId=ev.S("callId"),toolName="";
                        if(callId!="")dshTools.TryGetValue(callId,out toolName);
                        if(status=="error"&&Regex.IsMatch(toolName??"",@"\A(?i)(pwsh|bash|powershell|cmd)\z"))commandFailed=true;
                        Event(j,"step","tool_result "+(toolName==""?"":toolName+" ")+status);
                    }else if(type=="text"){
                        if(ev.S("text")!="")r.Text=ev.S("text");
                    }else if(type=="status"){
                        string phase=ev.S("phase");
                        if(phase=="step_start"){
                            long tNum,sNum;
                            if(!TryGetNonNegativeInt64(ev,"turn",out tNum)||!TryGetNonNegativeInt64(ev,"step",out sNum)||!dshStartedSteps.Add(tNum+":"+sNum))
                                dshUsageComplete=false;
                        }else if(phase=="step_end"){
                            long tNum,sNum;
                            string sKey="";
                            if(!TryGetNonNegativeInt64(ev,"turn",out tNum)||!TryGetNonNegativeInt64(ev,"step",out sNum)){dshUsageComplete=false;}
                            else{
                                sKey=tNum+":"+sNum;
                                if(!dshStartedSteps.Contains(sKey)||!dshEndedSteps.Add(sKey))dshUsageComplete=false;
                            }
                            if(!ev.Has("usage")||ev["usage"].Kind!=JsonKind.Object)dshUsageComplete=false;
                            else{
                                var u=ev["usage"];
                                long uIn=0,uOut=0,cRead=0,cWrite=0;
                                bool okFields=TryGetNonNegativeInt64(u,"inputTokens",out uIn)&&
                                              TryGetNonNegativeInt64(u,"outputTokens",out uOut)&&
                                              TryGetNonNegativeInt64(u,"cacheReadTokens",out cRead)&&
                                              TryGetNonNegativeInt64(u,"cacheWriteTokens",out cWrite);
                                if(!okFields||uIn>int.MaxValue||uOut>int.MaxValue||cRead>int.MaxValue||cWrite>int.MaxValue)dshUsageComplete=false;
                                else{
                                    dshInput+=uIn+cRead+cWrite;
                                    dshOutput+=uOut;
                                    dshCached+=cRead;
                                    if(dshInput>int.MaxValue||dshOutput>int.MaxValue||dshCached>int.MaxValue)dshUsageComplete=false;
                                }
                            }
                        }else if(phase=="turn_end"&&ev.Has("reason")&&ev["reason"].Kind==JsonKind.Object&&ev["reason"].S("kind")=="error"){
                            r.Error=ExtractDshError(ev["reason"]);
                        }
                    }else if(type=="final"){
                        r.Session=ev.GetString("sessionId",r.Session);
                        if(r.Session!=""&&j.S("dsh_session_cwd")=="")lock(Gate)j.Set("dsh_session_cwd",dir);
                        if(ev.Has("text"))r.Text=ev.S("text");
                        var reason=ev["reason"];
                        bool completed=reason!=null&&reason.Kind==JsonKind.Object&&reason.S("kind")=="completed";
                        if(!completed&&reason!=null&&reason.Kind==JsonKind.Object)
                            r.Error=ExtractDshError(reason);
                        if(dshStartedSteps.Count>0&&dshStartedSteps.Count==dshEndedSteps.Count&&dshUsageComplete){
                            r.Input=(int)dshInput;r.Output=(int)dshOutput;
                            if(dshCacheComplete){r.Cached=(int)dshCached;r.Rate=FormatPercent(dshCached,dshInput)??"unavailable";}
                        }
                        r.Ok=completed&&r.Text.Trim()!="";
                        terminal=true;
                    }else if(type=="error"){
                        string parsedErr=ExtractDshError(ev);
                        if(parsedErr!="")r.Error=parsedErr;
                        r.Ok=false;terminal=true;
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
            if(proc.OversizedEvent||proc.Error.Contains("Oversized backend event")){
                r.Ok=false;dshUsageComplete=false;r.Input=-1;r.Output=-1;r.Cached=-1;r.Rate="unavailable";
                r.Error="Oversized backend event";
            }
            if(!agy&&proc.Proc.WaitForExit(2000)&&proc.Proc.ExitCode!=0)r.Ok=false;
            if(r.Session=="")r.Session=j.S("session_id");
            if(!terminal||!r.Ok){
                if(r.Error=="")r.Error=proc.Error==""?"No successful terminal event":proc.Error;
                r.Transient=r.Transient||Regex.IsMatch(r.Error,@"(?i)(\b429\b|\b50[234]\b|network|temporar|rate.limit|timed out|connection.reset)");
                r.Approval=r.Approval||Regex.IsMatch(r.Error,@"(?i)(authentication required|login required|sign[-_ ]?in required|account_sign_in_required|invalid_credential|approval required|permission required)");
            }
            if(commandFailed){
                lock(Gate)j.Set("tool_warning",true);
                Event(j,"warning","Backend reported a failed command. Check validation and deliverables.");
            }
            if(r.Text.TrimStart().StartsWith("[APPROVAL_REQUIRED]")){r.Approval=true;r.Ok=false;}
            if(reuse&&r.Ok&&proc.Alive&&r.Session!=""){
#if TESTBRIDGE
                if(j.S("request_id").StartsWith("test-pool-exit-unverified",StringComparison.OrdinalIgnoreCase))proc.SimulateUnverifiedExit=true;
#endif
                lock(Gate){proc.Used=DateTime.UtcNow;proc.Session=r.Session;proc.OwnerJobId=j.S("job_id");Pool[key]=proc;keep=true;}
            }
        }finally{
            try{
                if(!keep&&proc!=null){
                    DisposeManagedSafely(proc,j,true);
                }
            }finally{
                if(dshOverlay!=""){
                    try{
                        if(File.Exists(dshOverlay)){
                            File.SetAttributes(dshOverlay,FileAttributes.Normal);
                            File.Delete(dshOverlay);
                        }
                    }catch(Exception ex){Event(j,"cleanup","Overlay cleanup: "+ex.Message);}
                }
                if(dshTemp!=""){
                    try{CleanCopy(dshTemp);}
                    catch(Exception ex){Event(j,"cleanup","Temp cleanup: "+ex.Message);}
                }
            }
        }
        r.Ms=sw.ElapsedMilliseconds;
        return r;
    }

}
}
