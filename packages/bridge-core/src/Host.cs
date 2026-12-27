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

    static string Pipe{get{return "AgyV3-"+Hash(WindowsIdentity.GetCurrent().User.Value+(Production?LegacyHome:Home).ToUpperInvariant()).Substring(0,24);}}
    static readonly string Exe=System.Reflection.Assembly.GetExecutingAssembly().Location;
    static volatile bool shutdown;
    static DateTime last=DateTime.UtcNow;
    static int clients=0;
    static NamedPipeServerStream Listener(){
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,PipeAccessRights.FullControl,AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.ReadWrite,AccessControlType.Deny));
        return new NamedPipeServerStream(Pipe,PipeDirection.InOut,-1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous,32768,32768,acl);
    }
    static bool IsMigrationOwnerAlive(J lockObj){
        int pid;
        if(!lockObj.Has("pid") || lockObj["pid"].Kind!=JsonKind.Number ||
           !int.TryParse(lockObj["pid"].AsString(),NumberStyles.None,CultureInfo.InvariantCulture,out pid) || pid<=0)return false;
        try{
            using(var p=Process.GetProcessById(pid)){
                if(p.HasExited)return false;
                string expectedStart=lockObj.S("process_start_utc");
                return !string.IsNullOrWhiteSpace(expectedStart) &&
                    p.StartTime.ToUniversalTime().ToString("o",CultureInfo.InvariantCulture)==expectedStart && !p.HasExited;
            }
        }catch{return false;}
    }
    internal static bool TryCheckMigrationLock(string providedToken,string baseDir,bool isProduction){
        if(!isProduction)return false;
        string migLock=Path.Combine(baseDir,"migration.lock");
        if(!File.Exists(migLock))return false;
        Check((File.GetAttributes(migLock)&FileAttributes.ReparsePoint)==0,"MIGRATION_RECOVERY_REQUIRED");
        string raw=Read(migLock).Trim();
        J lockObj;
        // Legacy text and incomplete records still block access, but cannot prove migration ownership.
        Check(J.TryParse(raw,out lockObj) && lockObj!=null && lockObj.Kind==JsonKind.Object &&
              lockObj.Has("token") && lockObj["token"].Kind==JsonKind.String &&
              !string.IsNullOrWhiteSpace(lockObj.S("token")) &&
              lockObj.Has("process_start_utc") && lockObj["process_start_utc"].Kind==JsonKind.String &&
              IsMigrationOwnerAlive(lockObj),"MIGRATION_RECOVERY_REQUIRED");
        Check(string.Equals(providedToken,lockObj.S("token"),StringComparison.Ordinal),"MIGRATION_IN_PROGRESS");
        return true;
    }
    static bool CheckMigrationLock(string providedToken){
        return TryCheckMigrationLock(providedToken,BaseDir,Production);
    }
    internal static void ValidateRequestIdentity(string reqTool,J reqArgs,string clientBase,string clientExe,string clientVer,bool validMigration,string expectedBaseDir,string expectedExe,string expectedVersion,bool isProduction){
        if(!string.IsNullOrEmpty(clientBase)){
            string normClientBase=NormalizeDirKey(clientBase);
            if(normClientBase==""||!Same(normClientBase,NormalizeDirKey(expectedBaseDir)))
                throw new BridgeException("BASE_DIR_MISMATCH","BASE_DIR_MISMATCH: running daemon uses "+expectedBaseDir+" but client requested "+clientBase);
        }
        if(reqTool=="shutdown"){
            // P1-R3-06: Enforce all 3 identity fields (client_exe, client_version, client_base_dir) for ANY --strict-instance shutdown
            // (production OR isolated BRIDGE_V3_HOME) and for production shutdowns unless backed by a verified live migration.lock!
            bool strictReq=(reqArgs!=null&&reqArgs.GetBool("strict_instance"))||(isProduction&&!validMigration);
            if(strictReq){
                if(string.IsNullOrEmpty(clientExe)||string.IsNullOrEmpty(clientVer)||string.IsNullOrEmpty(clientBase))
                    throw new BridgeException("INSTANCE_EXE_MISMATCH","INSTANCE_EXE_MISMATCH: strict shutdown requires client_exe, client_version, and client_base_dir");
            }
            if(!string.IsNullOrEmpty(clientExe)){
                string normClientExe=NormalizeDirKey(clientExe);
                if(normClientExe==""||!Same(normClientExe,NormalizeDirKey(expectedExe)))
                    throw new BridgeException("INSTANCE_EXE_MISMATCH","INSTANCE_EXE_MISMATCH: running daemon exe is "+expectedExe+" but client requested shutdown from "+clientExe);
            }
            if(!string.IsNullOrEmpty(clientVer)&&!string.Equals(clientVer,expectedVersion,StringComparison.OrdinalIgnoreCase))
                throw new BridgeException("INSTANCE_EXE_MISMATCH","INSTANCE_EXE_MISMATCH: running daemon version is "+expectedVersion+" but client requested shutdown from "+clientVer);
        }
    }
    static void Serve(NamedPipeServerStream pipe){
        using(pipe){
            try{
                var wait=new Timer(delegate{try{pipe.Dispose();}catch{}},null,15000,Timeout.Infinite);
                J input;
                try{input=ReadPacket(pipe);}finally{wait.Dispose();}
                J result;
                if(input.GetBool("interactive"))InteractiveConfirm=delegate(string question){
                    WritePacket(pipe,J.Obj().Set("user_question",question));
                    var timeout=new Timer(delegate{try{pipe.Dispose();}catch{}},null,155000,Timeout.Infinite);
                    try{
                        var reply=ReadPacket(pipe);
                        if(reply.GetBool("unsupported"))return (bool?)null;
                        return reply.GetBool("confirmed");
                    }finally{timeout.Dispose();}
                };
                try{
                    string reqMigTok=input.S("migration_token");
                    bool validMigration=CheckMigrationLock(reqMigTok);
                    string clientBase=input.S("client_base_dir");
                    string clientExe=input.S("client_exe");
                    string clientVer=input.S("client_version");
                    string reqTool=input.S("tool");
                    J reqArgs=input["args"]??J.Obj();
                    ValidateRequestIdentity(reqTool,reqArgs,clientBase,clientExe,clientVer,validMigration,BaseDir,Exe,Version,Production);
                    result=Dispatch(reqTool,reqArgs);
                }
                catch(Exception e){result=ErrFromException("BRIDGE_ERROR",e);}
                WritePacket(pipe,result);
            }catch(IOException){}catch(ObjectDisposedException){}catch(Exception e){Console.Error.WriteLine(Clean(e.Message));}
            finally{InteractiveConfirm=null;lock(Gate){last=DateTime.UtcNow;clients--;}}
        }
    }
    // Existing stdio MCP clients from another executable path sharing the SAME production instance keep the daemon alive until they reconnect.
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessBasicInfo64 {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr Reserved3;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern IntPtr OpenProcess(uint dwDesiredAccess,bool bInheritHandle,int dwProcessId);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool ReadProcessMemory(IntPtr hProcess,IntPtr lpBaseAddress,byte[] lpBuffer,int dwSize,out IntPtr lpNumberOfBytesRead);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool IsWow64Process(IntPtr hProcess,out bool wow64Process);
    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr processHandle,int processInformationClass,ref ProcessBasicInfo64 processInformation,int processInformationLength,out int returnLength);

    internal static List<string> ParseWindowsCommandLineArgs(string cmdLine){
        var args=new List<string>();
        if(string.IsNullOrWhiteSpace(cmdLine))return args;
        int i=0,n=cmdLine.Length;
        while(i<n){
            while(i<n&&char.IsWhiteSpace(cmdLine[i]))i++;
            if(i>=n)break;
            var sb=new StringBuilder();
            bool inQuotes=false;
            while(i<n){
                char c=cmdLine[i];
                if(c=='\\'){
                    int bs=0;
                    while(i<n&&cmdLine[i]=='\\'){bs++;i++;}
                    if(i<n&&cmdLine[i]=='"'){
                        sb.Append('\\',bs/2);
                        if((bs%2)==0){inQuotes=!inQuotes;i++;}
                        else{sb.Append('"');i++;}
                    }else sb.Append('\\',bs);
                }else if(c=='"'){
                    inQuotes=!inQuotes;i++;
                }else if(!inQuotes&&char.IsWhiteSpace(c)){
                    break;
                }else{
                    sb.Append(c);i++;
                }
            }
            args.Add(sb.ToString());
        }
        return args;
    }
    internal static bool IsMcpClientCommandLine(string cmdLine){
        // P2-R2-04: Parse Windows argv tokens and strictly require argv[1] (the mode argument immediately following exe)
        // to be "mcp" or "mcp-server", allowing at most one optional "--legacy" flag.
        var argv=ParseWindowsCommandLineArgs(cmdLine);
        if(argv.Count<2||argv.Count>3)return false;
        string mode=argv[1];
        bool modeOk=string.Equals(mode,"mcp",StringComparison.OrdinalIgnoreCase)||string.Equals(mode,"mcp-server",StringComparison.OrdinalIgnoreCase);
        if(!modeOk)return false;
        if(argv.Count==3&&!string.Equals(argv[2],"--legacy",StringComparison.OrdinalIgnoreCase))return false;
        return true;
    }
    static string NormalizeDirKey(string path){
        if(string.IsNullOrWhiteSpace(path))return "";
        try{return Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\','/');}
        catch{return "";}
    }
    internal static bool TryInspectProcessPeb(int pid,out string cmdLine,out string procBaseDir,out string procHome,out bool envComplete){
        cmdLine="";procBaseDir="";procHome="";envComplete=false;
        if(IntPtr.Size!=8||pid<=0)return false;
        IntPtr h=OpenProcess(0x0410u,false,pid); // PROCESS_QUERY_INFORMATION | PROCESS_VM_READ
        if(h==IntPtr.Zero)return false;
        try{
            bool wow64;
            // Fail closed if IsWow64Process fails OR target is WoW64 (32-bit PEB layout differs)
            if(!IsWow64Process(h,out wow64)||wow64)return false;
            var pbi=new ProcessBasicInfo64();
            int retLen;
            if(NtQueryInformationProcess(h,0,ref pbi,Marshal.SizeOf(typeof(ProcessBasicInfo64)),out retLen)!=0||pbi.PebBaseAddress==IntPtr.Zero)
                return false;
            byte[] ptrBuf=new byte[8];
            IntPtr read;
            // x64 PEB.ProcessParameters is at offset 0x20
            if(!ReadProcessMemory(h,new IntPtr(pbi.PebBaseAddress.ToInt64()+0x20),ptrBuf,8,out read)||read.ToInt64()!=8)
                return false;
            long procParams=BitConverter.ToInt64(ptrBuf,0);
            if(procParams==0)return false;
            // x64 RTL_USER_PROCESS_PARAMETERS.CommandLine (UNICODE_STRING: 16 bytes) at offset 0x70
            byte[] usBuf=new byte[16];
            if(!ReadProcessMemory(h,new IntPtr(procParams+0x70),usBuf,16,out read)||read.ToInt64()!=16)
                return false;
            int cmdBytes=BitConverter.ToUInt16(usBuf,0);
            long cmdPtr=BitConverter.ToInt64(usBuf,8);
            if(cmdPtr!=0&&cmdBytes>0&&cmdBytes<=32768){
                byte[] cb=new byte[cmdBytes];
                if(ReadProcessMemory(h,new IntPtr(cmdPtr),cb,cmdBytes,out read)&&read.ToInt64()==cmdBytes)
                    cmdLine=Encoding.Unicode.GetString(cb);
            }
            // x64 RTL_USER_PROCESS_PARAMETERS.Environment pointer at offset 0x80 (page-aligned chunked read up to 256 KB)
            if(ReadProcessMemory(h,new IntPtr(procParams+0x80),ptrBuf,8,out read)&&read.ToInt64()==8){
                ulong envAddr=(ulong)BitConverter.ToInt64(ptrBuf,0);
                if(envAddr!=0){
                    var sb=new StringBuilder();
                    int totalRead=0;
                    bool sawEnd=false;
                    while(totalRead<262144&&!sawEnd){
                        int toPageEnd=(int)(4096UL-(envAddr&0xFFFUL));
                        if(toPageEnd<=0||toPageEnd>4096)toPageEnd=4096;
                        if((toPageEnd&1)==1)toPageEnd--;
                        if(toPageEnd<=0)break;
                        byte[] chunk=new byte[toPageEnd];
                        if(!ReadProcessMemory(h,new IntPtr((long)envAddr),chunk,toPageEnd,out read)||read.ToInt64()<2)break;
                        int got=(int)read.ToInt64();
                        int chars=got/2;
                        for(int ci=0;ci<chars;ci++){
                            char ch=(char)(chunk[ci*2]|(chunk[ci*2+1]<<8));
                            if(ch=='\0'){
                                if(sb.Length==0){sawEnd=true;break;}
                                string entry=sb.ToString();
                                sb.Length=0;
                                int eq=entry.IndexOf('=');
                                if(eq>0){
                                    string k=entry.Substring(0,eq);
                                    if(string.Equals(k,"BRIDGE_V3_BASE",StringComparison.OrdinalIgnoreCase))procBaseDir=entry.Substring(eq+1).Trim();
                                    else if(string.Equals(k,"BRIDGE_V3_HOME",StringComparison.OrdinalIgnoreCase))procHome=entry.Substring(eq+1).Trim();
                                }
                            }else sb.Append(ch);
                        }
                        envAddr+=(ulong)got;
                        totalRead+=got;
                    }
                    envComplete=sawEnd;
                }
            }
            return !string.IsNullOrEmpty(cmdLine);
        }catch{return false;}
        finally{CloseHandle(h);}
    }
    internal static bool IsMatchingOlderClient(string currentExe,string currentBaseDir,string otherExe,string otherCmdLine,string otherBaseDir,string otherHome,bool inspected,bool envComplete=true){
        if(string.IsNullOrEmpty(otherExe)||Same(otherExe,currentExe))return false;
        string normCurBase=NormalizeDirKey(currentBaseDir);
        if(!inspected){
            // Fallback when PEB cannot be inspected (e.g. privilege boundary): only match binaries under the same BaseDir tree.
            return normCurBase!=""&&Overlap(NormalizeDirKey(otherExe),normCurBase);
        }
        // 1) Role check: only long-lived MCP stdio clients keep this daemon alive.
        if(!IsMcpClientCommandLine(otherCmdLine))return false;
        // 2) If environment block was NOT completely read to double-null terminator, fall back conservatively to same BaseDir tree only.
        if(!envComplete){
            return normCurBase!=""&&Overlap(NormalizeDirKey(otherExe),normCurBase);
        }
        // 3) Instance isolation: isolated BRIDGE_V3_HOME processes never attach to the production pipe.
        if(!string.IsNullOrWhiteSpace(otherHome))return false;
        // 4) Explicit BRIDGE_V3_BASE check: must match this daemon's BaseDir.
        if(!string.IsNullOrWhiteSpace(otherBaseDir)){
            string normOtherBase=NormalizeDirKey(otherBaseDir);
            return normOtherBase!=""&&Same(normOtherBase,normCurBase);
        }
        // 5) Legacy MCP client without BRIDGE_V3_BASE: match only if binary sits inside our BaseDir (e.g. versions\3.4.1)
        //    OR our daemon runs on the default %LOCALAPPDATA%\AgyCodexBridge\v3 BaseDir.
        if(normCurBase!=""&&Overlap(NormalizeDirKey(otherExe),normCurBase))return true;
        string defaultBase=NormalizeDirKey(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),@"AgyCodexBridge\v3"));
        return defaultBase!=""&&Same(normCurBase,defaultBase);
    }
    static readonly object OlderClientLock=new object();
    static DateTime olderClientCheckedUtc=DateTime.MinValue;
    static bool olderClientCached;
    static bool OlderClient(){
        if(!Production)return false;
        lock(OlderClientLock){
            if((DateTime.UtcNow-olderClientCheckedUtc).TotalSeconds<5)return olderClientCached;
        }
        bool found=false;
        try{
            var cur=Process.GetCurrentProcess();
            int curPid=cur.Id,curSession=cur.SessionId;
            foreach(var p in Process.GetProcessesByName("agy-codex-bridge"))using(p){
                try{
                    if(p.Id==curPid||p.SessionId!=curSession)continue;
                    string otherExe=p.MainModule.FileName;
                    if(Same(otherExe,Exe))continue;
                    string cmd,pBase,pHome;
                    bool envComplete;
                    bool inspected=TryInspectProcessPeb(p.Id,out cmd,out pBase,out pHome,out envComplete);
                    if(IsMatchingOlderClient(Exe,BaseDir,otherExe,cmd,pBase,pHome,inspected,envComplete)){found=true;break;}
                }catch{}
            }
        }catch{}
        lock(OlderClientLock){olderClientCached=found;olderClientCheckedUtc=DateTime.UtcNow;}
        return found;
    }
    static void Host(bool waitHandover=false,string acquiredEvent="",string dbReleaseEvent=""){
        using(var mutex=new Mutex(false,@"Local\"+Pipe)){
            if(waitHandover){
                // W12: Signal acquiredEvent ONLY AFTER mutex.WaitOne(15000) succeeds (deterministic proof of kernel mutex ownership!),
                // and wait for dbReleaseEvent (exclusive FileShare.None guard on bridge.sqlite3 released) before calling Open().
                try{if(!mutex.WaitOne(15000))return;}catch(AbandonedMutexException){}
                if(!string.IsNullOrEmpty(acquiredEvent)){
                    using(var acq=EventWaitHandle.OpenExisting(acquiredEvent))acq.Set();
                }
                if(!string.IsNullOrEmpty(dbReleaseEvent)){
                    using(var rel=EventWaitHandle.OpenExisting(dbReleaseEvent)){
                        if(!rel.WaitOne(15000)){mutex.ReleaseMutex();return;}
                    }
                }
            }else{
                try{if(!mutex.WaitOne(0))return;}catch(AbandonedMutexException){}
            }
            ThreadPool.SetMinThreads(32,32);
            lock(Gate){Open();}
            string codexHome=BootSettingString("codex_home");
            if(codexHome!=""){
                try{
                    string realCodexHome;
                    if(BinaryLocator.IsSafeLocalAbsolutePath(codexHome)&&Directory.Exists(codexHome)&&BinaryLocator.TryResolveRealPathStrict(codexHome,out realCodexHome))
                        Environment.SetEnvironmentVariable("CODEX_HOME",realCodexHome,EnvironmentVariableTarget.Process);
                    else {BinaryLocator.InvalidConfiguredCodexHome=true;HealthError="INVALID_CODEX_HOME";}
                }catch{BinaryLocator.InvalidConfiguredCodexHome=true;HealthError="INVALID_CODEX_HOME";}
            }
            string dshHome=BootSettingString("dsh_home");
            if(dshHome!=""){
                try{
                    string realDshHome;
                    if(BinaryLocator.IsSafeLocalAbsolutePath(dshHome)&&Directory.Exists(dshHome)&&BinaryLocator.TryResolveRealPathStrict(dshHome,out realDshHome))
                        Environment.SetEnvironmentVariable("DSH_HOME",realDshHome,EnvironmentVariableTarget.Process);
                    else {BinaryLocator.InvalidConfiguredDshHome=true;HealthError="INVALID_DSH_HOME";}
                }catch{BinaryLocator.InvalidConfiguredDshHome=true;HealthError="INVALID_DSH_HOME";}
            }
            lock(Gate){UpdateLogin();if(!IsSettingsBootCorrupt())TickProjects();}
            DateTime maintenance=DateTime.MinValue;
            var pulse=new Timer(PulseService,null,150,250);
            while(!shutdown){
                var listener=Listener();
                var ready=listener.BeginWaitForConnection(null,null);
                while(!ready.AsyncWaitHandle.WaitOne(500)){
                    bool idleDue=false;
                    lock(Gate){
                        // Dispatch runs on the independent timer even while clients continuously poll.
                        if(shutdown)break;
                        idleDue=(clients==0&&!Jobs.Any(Active)&&(DateTime.UtcNow-last).TotalSeconds>Setting("idle_seconds",900));
                    }
                    if(idleDue&&!OlderClient()){
                        lock(Gate){
                            if(clients==0&&!Jobs.Any(Active)&&(DateTime.UtcNow-last).TotalSeconds>Setting("idle_seconds",900)){shutdown=true;break;}
                        }
                    }
                    lock(Gate){
                        if(shutdown)break;
                        try{Reap();}catch(Exception e){Console.Error.WriteLine(Clean(e.Message));}
                        if((DateTime.UtcNow-maintenance).TotalMinutes>30){
                            maintenance=DateTime.UtcNow;
                            string maintFile=Path.Combine(Home,"maintenance.txt");
                            if(!File.Exists(maintFile)||Age(Read(maintFile))>1800){
                                clients++;
                                ThreadPool.QueueUserWorkItem(delegate{
                                    try{Prune();Atomic(maintFile,Now());}catch(Exception e){HealthError=Clean(e.Message);}
                                    finally{lock(Gate){clients--;Monitor.PulseAll(Gate);}}
                                });
                            }
                        }
                    }
                }
                if(shutdown){listener.Dispose();break;}
                listener.EndWaitForConnection(ready);
                lock(Gate){clients++;last=DateTime.UtcNow;}
                var session=listener;
                ThreadPool.QueueUserWorkItem(delegate{Serve(session);});
            }
            pulse.Dispose();CloseWatches();
            WaitCatalogShutdown();
            lock(Gate){
                // A shutdown request must not race a submission already being dispatched or an async Reap() persisting exit_unverified.
                while(clients>0||Jobs.Any(Active)||RetiringChains.Count>0||RetiringWorkspaces.Count>0)Monitor.Wait(Gate,250);
                StopPool();
                while(RetiringChains.Count>0||RetiringWorkspaces.Count>0)Monitor.Wait(Gate,50);
            }
            // P1-R3-05: Strict lock order CatalogPersistLock -> Gate prevents deadlock with catalog SQLite commit
            // and guarantees no background catalog task can ever touch a closed handle.
            IntPtr dbToClose;
            lock(CatalogPersistLock){
                lock(Gate){dbToClose=db;db=IntPtr.Zero;}
            }
            if(dbToClose!=IntPtr.Zero)sqlite3_close(dbToClose);
            mutex.ReleaseMutex();
        }
    }
    static byte[] Exactly(Stream stream,int n){
        Check(n>0&&n<=16*1024*1024,"Frame outside allowed size");
        var b=new byte[n];int pos=0;
        while(pos<n){int got=stream.Read(b,pos,n-pos);if(got==0)throw new EndOfStreamException();pos+=got;}
        return b;
    }
    static byte[] ExactlyTimed(Stream stream,int n,Stopwatch sw,int budgetMs){
        Check(n>0&&n<=16*1024*1024,"Frame outside allowed size");
        var b=new byte[n];int pos=0;
        while(pos<n){
            int rem=budgetMs-(int)sw.ElapsedMilliseconds;
            if(rem<=0)throw new BridgeException("BRIDGE_RPC_TIMEOUT","BRIDGE_RPC_TIMEOUT: bridge RPC read timeout");
            using(var cts=new CancellationTokenSource(rem))
            using(cts.Token.Register(()=>{try{stream.Dispose();}catch{}})){
                int got;
                try{got=stream.ReadAsync(b,pos,n-pos,cts.Token).GetAwaiter().GetResult();}
                catch(Exception){if(cts.IsCancellationRequested)throw new BridgeException("BRIDGE_RPC_TIMEOUT","BRIDGE_RPC_TIMEOUT: bridge RPC read timeout");throw;}
                if(got==0)throw new EndOfStreamException();
                pos+=got;
            }
        }
        return b;
    }
    static J ReadPacket(Stream stream){return J.Parse(Utf.GetString(Exactly(stream,BitConverter.ToInt32(Exactly(stream,4),0))));}
    static J ReadPacketTimed(Stream stream,Stopwatch sw,int budgetMs){
        return J.Parse(Utf.GetString(ExactlyTimed(stream,BitConverter.ToInt32(ExactlyTimed(stream,4,sw,budgetMs),0),sw,budgetMs)));
    }
    static void WritePacket(Stream stream,J node){
        byte[] bytes=Utf.GetBytes(node.ToJson());
        if(bytes.Length>16*1024*1024)bytes=Utf.GetBytes(Err("RESULT_TOO_LARGE","Use the artifact files").ToJson());
        stream.Write(BitConverter.GetBytes(bytes.Length),0,4);stream.Write(bytes,0,bytes.Length);stream.Flush();
    }
    static void WritePacketTimed(Stream stream,J node,Stopwatch sw,int budgetMs){
        byte[] bytes=Utf.GetBytes(node.ToJson());
        if(bytes.Length>16*1024*1024)bytes=Utf.GetBytes(Err("RESULT_TOO_LARGE","Use the artifact files").ToJson());
        byte[] hdr=BitConverter.GetBytes(bytes.Length);
        int rem=budgetMs-(int)sw.ElapsedMilliseconds;
        if(rem<=0)throw new BridgeException("BRIDGE_RPC_TIMEOUT","BRIDGE_RPC_TIMEOUT: bridge RPC write timeout");
        using(var cts=new CancellationTokenSource(rem))
        using(cts.Token.Register(()=>{try{stream.Dispose();}catch{}})){
            try{
                stream.WriteAsync(hdr,0,4,cts.Token).GetAwaiter().GetResult();
                stream.WriteAsync(bytes,0,bytes.Length,cts.Token).GetAwaiter().GetResult();
                stream.FlushAsync(cts.Token).GetAwaiter().GetResult();
            }catch(Exception){if(cts.IsCancellationRequested)throw new BridgeException("BRIDGE_RPC_TIMEOUT","BRIDGE_RPC_TIMEOUT: bridge RPC write timeout");throw;}
        }
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct StartInfo {
        public int size;public string reserved,desktop,title;
        public int x,y,width,height,xcount,ycount,fill,flags;
        public short show,cb;public IntPtr data,input,output,error;
    }
    [StructLayout(LayoutKind.Sequential)]struct Handles{public IntPtr process,thread; public int pid,tid;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CreateProcessW(string app,StringBuilder cmd,IntPtr psa,IntPtr tsa,bool inherit,uint flags,IntPtr env,string cwd,ref StartInfo startup,out Handles handles);
    static void LaunchService(){
        // Do not leak stdio or other inheritable client handles into the long-lived process.
        lock(ProcessLaunchLock){
            var start=new StartInfo();start.size=Marshal.SizeOf(start);Handles h;
            if(!CreateProcessW(Exe,new StringBuilder(QuoteWindowsArg(Exe)+" service"),IntPtr.Zero,IntPtr.Zero,false,0x08000000,IntPtr.Zero,Path.GetDirectoryName(Exe),ref start,out h))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(h.thread);CloseHandle(h.process);
        }
    }
    static J Rpc(string tool,J args){
        Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AGY_CODEX_BRIDGE_DEPTH")),"RECURSION_BLOCKED");
        string migTok=Environment.GetEnvironmentVariable("BRIDGE_MIGRATION_TOKEN")??"";
        bool noAutoStart=Environment.GetEnvironmentVariable("BRIDGE_NO_AUTOSTART")=="1";
        int rpcTimeoutMs=0;
        string envTimeout=Environment.GetEnvironmentVariable("BRIDGE_RPC_TIMEOUT_MS");
        if(!string.IsNullOrEmpty(envTimeout)){
            int parsedMs;
            if(int.TryParse(envTimeout,out parsedMs)&&parsedMs>0)rpcTimeoutMs=Math.Max(200,Math.Min(60000,parsedMs));
        }else if(noAutoStart){
            rpcTimeoutMs=2500;
        }
        CheckMigrationLock(migTok);
        for(int i=0;i<3;i++){
            var sw=Stopwatch.StartNew();
            using(var pipe=new NamedPipeClientStream(".",Pipe,PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Identification)){
                int connectMs=noAutoStart?(rpcTimeoutMs>0?Math.Min(400,rpcTimeoutMs):400):(i==0?80:i==1?1500:12000);
                try{pipe.Connect(connectMs);}
                catch(TimeoutException){
                    if(i==2||noAutoStart)
                        throw new BridgeException("BRIDGE_SERVICE_UNREACHABLE","BRIDGE_SERVICE_UNREACHABLE: no running bridge service accepted pipe connection");
                    CheckMigrationLock(migTok);
                    LaunchService();
                    continue;
                }
                var pkt=J.Obj().Set("tool",tool).Set("args",args).Set("interactive",CanAsk);
                if(Production||tool=="shutdown")pkt.Set("client_base_dir",BaseDir).Set("client_version",Version).Set("client_exe",Exe);
                if(migTok!="")pkt.Set("migration_token",migTok);
                if(rpcTimeoutMs>0){
                    WritePacketTimed(pipe,pkt,sw,rpcTimeoutMs);
                    var reply=ReadPacketTimed(pipe,sw,rpcTimeoutMs);
                    if(CanAsk&&reply.Has("user_question")){
                        WritePacketTimed(pipe,AskHost(reply.S("user_question")),sw,rpcTimeoutMs);
                        reply=ReadPacketTimed(pipe,sw,rpcTimeoutMs);
                    }
                    return reply;
                }
                WritePacket(pipe,pkt);
                var syncReply=ReadPacket(pipe);
                if(CanAsk&&syncReply.Has("user_question")){
                    WritePacket(pipe,AskHost(syncReply.S("user_question")));
                    syncReply=ReadPacket(pipe);
                }
                return syncReply;
            }
        }
        throw new IOException("Cannot connect to Bridge");
    }
    static readonly object OutputGate=new object();
    static readonly Dictionary<string,CancellationTokenSource> Requests=new Dictionary<string,CancellationTokenSource>();
    static string Line(Stream input){
        var b=new MemoryStream();int n;
        while((n=input.ReadByte())>=0&&n!=10){Check(b.Length<4194304,"MCP request exceeds 4 MiB");b.WriteByte((byte)n);}
        return n<0&&b.Length==0?null:Utf.GetString(b.ToArray()).Trim('\r',' ','\uFEFF');
    }
    static void Send(J msg,bool header){
        lock(OutputGate){
            string frame=msg.Set("jsonrpc","2.0").ToJson();
            try{if(header)Console.Write("Content-Length: "+Utf.GetByteCount(frame)+"\r\n\r\n"+frame);else Console.WriteLine(frame);Console.Out.Flush();}catch(IOException){}
        }
    }
    static J Answer(J id,J result){return J.Obj().Set("id",id).Set("result",result);}
    static J ProtocolError(J id,int code,string text){return J.Obj().Set("id",id??J.Null()).Set("error",J.Obj().Set("code",code).Set("message",text));}
    static J Call(string tool,J args,Action<J> progress,CancellationToken token){
        bool submission=new[]{"bridge_submit","bridge_start","bridge_invoke","bridge_resume","bridge_approval"}.Contains(tool);
        string execution=tool=="bridge_start"?"async":args.GetString("execution","auto");
        J response=Rpc(tool,args);
        if(!submission||execution=="async"||!response.GetBool("started")||!IsActiveState(response.S("status")))return response;
        var sw=Stopwatch.StartNew();int pause=response.GetInt("foreground_seconds",180);
        string id=response.S("job_id");
        int seq=0,steps=0;
        var poll=J.Obj().Set("job_id",id).Set("workspace",response.S("workspace"));
        while(IsActiveState(response.S("status"))){
            if(token.IsCancellationRequested){Rpc("bridge_cancel",poll);token.ThrowIfCancellationRequested();}
            if(sw.Elapsed.TotalSeconds>=pause)return Rpc("detach",poll);
            if(progress!=null && (steps==0||response.GetInt("last_seq")>seq)){
                seq=response.GetInt("last_seq");
                progress(J.Obj().Set("progress",++steps).Set("message",id+" "+response.S("phase")+" "+response.S("message")));
            }
            response=Rpc("bridge_status",poll.Set("after_seq",seq).Set("wait_seconds",1));
        }
        return response;
    }
    [ThreadStatic] static Func<string,bool?> InteractiveConfirm;
    static bool CanAsk,FormHeader;
    static readonly Dictionary<string,TaskCompletionSource<J>> Forms=new Dictionary<string,TaskCompletionSource<J>>();
    static J AskHost(string message){
        string id="confirm-"+ID();
        var pending=new TaskCompletionSource<J>();
        lock(Forms)Forms[id]=pending;
        try{
            var prop=J.Obj().Set("type","boolean").Set("title","我已核对操作，同意执行").Set("default",false);
            var schema=J.Obj().Set("type","object").Set("properties",J.Obj().Set("confirm",prop)).Set("required",J.Arr("confirm"));
            Send(J.Obj().Set("id",id).Set("method","elicitation/create").Set("params",J.Obj().Set("message",message).Set("requestedSchema",schema)),FormHeader);
            if(!pending.Task.Wait(145000))return J.Obj().Set("confirmed",false);
            J response=pending.Task.Result;
            if(response.Has("error")&&response["error"].GetInt("code")==-32601)return J.Obj().Set("unsupported",true);
            J r=response["result"]??J.Obj();
            return J.Obj().Set("confirmed",r.S("action")=="accept"&&r.Has("content")&&r["content"].GetBool("confirm"));
        }finally{lock(Forms)Forms.Remove(id);}
    }
    static void OnMessage(J req,bool header,bool legacy){
        var id=req["id"];string method=req.S("method");var p=req["params"]??J.Obj();
        if(method==""&&id!=null){
            lock(Forms){TaskCompletionSource<J> pending;if(Forms.TryGetValue(id.AsString(),out pending))pending.TrySetResult(req);}
            return;
        }
        if(id==null){
            if(method=="notifications/cancelled"&&p.Has("requestId")){
                lock(Requests){CancellationTokenSource c;if(Requests.TryGetValue(p["requestId"].ToJson(),out c))c.Cancel();}
            }return;
        }
        if(method=="initialize"){
            CanAsk=p.Has("capabilities")&&p["capabilities"].Has("elicitation")&&
                (p.S("protocolVersion")=="2025-06-18"||p.S("protocolVersion")=="2025-11-25");
            FormHeader=header;
            string proto=p.S("protocolVersion");if(!new[]{"2024-11-05","2025-03-26","2025-06-18","2025-11-25"}.Contains(proto))proto="2025-06-18";
            Send(Answer(id,J.Obj().Set("protocolVersion",proto).Set("capabilities",J.Obj().Set("tools",J.Obj().Set("listChanged",false))).Set("serverInfo",J.Obj().Set("name","agy-codex-bridge").Set("version",Version))),header);return;
        }
        if(method=="ping"){Send(Answer(id,J.Obj()),header);return;}
        if(method=="tools/list"){Send(Answer(id,J.Obj().Set("tools",Tools(legacy))),header);return;}
        if(method=="resources/list"||method=="prompts/list"){Send(Answer(id,J.Obj().Set(method.Split('/')[0],J.Arr())),header);return;}
        if(method!="tools/call"){Send(ProtocolError(id,-32601,"Unsupported method"),header);return;}
        string key=id.ToJson();
        var cancel=new CancellationTokenSource();
        lock(Requests){
            if(Requests.ContainsKey(key)||Requests.Count>=64){Send(ProtocolError(id,-32600,"Duplicate ID or queue full"),header);return;}
            Requests[key]=cancel;
        }
        Task.Run(delegate{
            try{
                var args=p["arguments"]??J.Obj();
                string name=p.S("name");
                Check(Definitions.ContainsKey(name),"Unknown tool");
                J pt=p.Has("_meta")?p["_meta"]["progressToken"]:null;
                Action<J> callback=null;
                if(pt!=null)callback=delegate(J x){Send(J.Obj().Set("method","notifications/progress").Set("params",x.Set("progressToken",pt)),header);};
                var report=Call(name,args,callback,cancel.Token);
                TrackLease(name,args,report);
                if(!cancel.IsCancellationRequested)Send(Answer(id,ToolResult(report)),header);
            }catch(Exception e){if(!cancel.IsCancellationRequested)Send(Answer(id,ToolResult(ErrFromException("REQUEST_FAILED",e))),header);}
            finally{lock(Requests){Requests.Remove(key);cancel.Dispose();Monitor.PulseAll(Requests);}}
        });
    }
    static J ToolResult(J r){return J.Obj().Set("content",J.Arr(J.Obj().Set("type","text").Set("text",r.ToJson()))).Set("isError",r.Has("error")||r.GetBool("success",true)==false);}
    static void Mcp(bool legacy){
        ThreadPool.SetMinThreads(32,32);
        var input=new BufferedStream(Console.OpenStandardInput(),16384);
        while(true){
            bool header=false;
            try{
                var raw=Line(input);if(raw==null)break;if(raw.Length==0)continue;
                if(raw.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase)){
                    header=true;int len=int.Parse(raw.Substring(15).Trim());while(!string.IsNullOrEmpty(Line(input))){}
                    raw=Utf.GetString(Exactly(input,len));
                }
                OnMessage(J.Parse(raw),header,legacy);
            }catch(EndOfStreamException){break;}catch(Exception e){Send(ProtocolError(J.Null(),-32700,e.Message),header);}
        }
        lock(Requests){while(Requests.Count>0)Monitor.Wait(Requests,500);}
    }
    public static int Main(string[] argv){
        if(argv.Length==0||argv[0]!="service"){Console.InputEncoding=Utf;Console.OutputEncoding=Utf;}
        try{
            string mode=argv.FirstOrDefault()??"help";
            if(mode=="service"){
                bool waitHandover=argv.Contains("--wait-handover");
                string acquiredEv=argv.SkipWhile(x=>x!="--acquired-event").Skip(1).FirstOrDefault()??"";
                string dbReleaseEv=argv.SkipWhile(x=>x!="--db-release-event").Skip(1).FirstOrDefault()??"";
                Host(waitHandover,acquiredEv,dbReleaseEv);
                return 0;
            }
            if(mode=="pipe-name"){Console.WriteLine(Pipe);return 0;}
            if(mode=="validate-dsh-yaml"){
                EnsureStoragePathsSafe(false);
                Check(argv.Length>=3,"Usage: validate-dsh-yaml <patchFile> <expectedExe>");
                Console.WriteLine(ValidateDshYamlManaged(argv[1],argv[2],10000).ToJson());
                return 0;
            }
            if(mode=="recover-authorized"){
                Check(Production,"PRODUCTION_ONLY");
                return Rpc("bridge_project",J.Obj().Set("action","wake")).GetBool("success")?0:1;
            }
            if(mode=="mcp"||mode=="mcp-server"){Mcp(argv.Contains("--legacy"));return 0;}
            if(mode=="version"){Console.WriteLine(Version);return 0;}
            if(mode=="help"||mode=="--help"){Console.WriteLine("Bridge "+Version+" | mcp [--legacy] | doctor | submit | invoke | start | poll | cancel | status | list | resume | context | approval | artifacts | system | project | rpc <tool> (JSON stdin)");return 0;}
            J args;string tool;
            if(mode=="rpc"){tool=argv[1];args=J.Parse(Console.In.ReadToEnd());}
            else{
                tool=mode=="doctor"?"bridge_models":mode=="status"||mode=="last"?"bridge_last_session":mode=="stop-service"?"shutdown":"bridge_"+mode;
                args=J.Obj();
                for(int i=1;i<argv.Length;i++){
                    string flag=argv[i].TrimStart('-').Replace('-','_');
                    string[] shortnames={"m","e","p","w","j","s","job","wait","tail","refresh","timeout","id"};
                    string[] longnames={"model","effort","prompt","workspace","job_id","session_id","job_id","wait_seconds","tail_lines","force_refresh","timeout_seconds","invocation_id"};
                    int idx=Array.IndexOf(shortnames,flag);if(idx>=0)flag=longnames[idx];
                    string val=i+1<argv.Length&&!argv[i+1].StartsWith("--")?argv[++i]:"true";
                    if(flag=="prompt_file")args.Set("prompt",File.ReadAllText(val));else args.Set(flag,val);
                }
                if(mode=="poll"||mode=="last"||mode=="status"||mode=="invoke"||mode=="start"||mode=="cancel")
                    if(!args.Has("workspace"))args.Set("workspace",Environment.CurrentDirectory);
            }
            J value=Call(tool,args,null,CancellationToken.None);
            Console.WriteLine(value.ToJson());return value.Has("error")||!value.GetBool("success",true)?2:0;
        }catch(Exception e){Console.WriteLine(ErrFromException("CLIENT_ERROR",e).ToJson());return 2;}
    }

}
}
