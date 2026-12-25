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
        int pid=lockObj.GetInt("pid",-1);
        if(pid<=0)return false;
        try{
            using(var p=Process.GetProcessById(pid)){
                if(p.HasExited)return false;
                string expectedStart=lockObj.S("process_start_utc");
                if(expectedStart=="")return true;
                return p.StartTime.ToUniversalTime().ToString("o")==expectedStart;
            }
        }catch{return false;}
    }
    static void CheckMigrationLock(string providedToken){
        if(!Production)return;
        string migLock=Path.Combine(BaseDir,"migration.lock");
        if(!File.Exists(migLock))return;
        string raw=Read(migLock).Trim();
        J lockObj;
        if(!J.TryParse(raw,out lockObj)||lockObj.Kind!=JsonKind.Object){
            Check(!string.IsNullOrEmpty(providedToken)&&providedToken==raw,"MIGRATION_IN_PROGRESS");
            return;
        }
        string expectedTok=lockObj.S("token");
        if(!string.IsNullOrEmpty(providedToken)&&!string.IsNullOrEmpty(expectedTok)&&providedToken==expectedTok)return;
        Check(!IsMigrationOwnerAlive(lockObj),"MIGRATION_IN_PROGRESS");
        throw new InvalidOperationException("MIGRATION_RECOVERY_REQUIRED");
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
                    CheckMigrationLock(input.S("migration_token"));
                    result=Dispatch(input.S("tool"),input["args"]??J.Obj());
                }
                catch(Exception e){result=Err("BRIDGE_ERROR",e.Message);}
                WritePacket(pipe,result);
            }catch(IOException){}catch(ObjectDisposedException){}catch(Exception e){Console.Error.WriteLine(Clean(e.Message));}
            finally{InteractiveConfirm=null;lock(Gate){last=DateTime.UtcNow;clients--;}}
        }
    }
    // Existing stdio clients from another executable path share the same session. Keep serving them until they reconnect.
    static bool OlderClient(){
        if(!Production)return false;
        foreach(var p in Process.GetProcessesByName("agy-codex-bridge"))using(p){
            try{if(p.SessionId==Process.GetCurrentProcess().SessionId && !Same(p.MainModule.FileName,Exe))return true;}catch{}
        }
        return false;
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
            string codexHome=Settings.S("codex_home");
            if(codexHome!=""){
                Check(Path.IsPathRooted(codexHome)&&Directory.Exists(codexHome),"INVALID_CODEX_HOME");
                Environment.SetEnvironmentVariable("CODEX_HOME",codexHome,EnvironmentVariableTarget.Process);
            }
            string dshHome=Settings.S("dsh_home");
            if(dshHome!=""){
                string realDshHome;
                if(Path.IsPathRooted(dshHome)&&Directory.Exists(dshHome)&&BinaryLocator.TryResolveRealPathStrict(dshHome,out realDshHome))
                    Environment.SetEnvironmentVariable("DSH_HOME",realDshHome,EnvironmentVariableTarget.Process);
                else {BinaryLocator.InvalidConfiguredDshHome=true;HealthError="INVALID_DSH_HOME";}
            }
            lock(Gate){Open();UpdateLogin();TickProjects();}
            DateTime maintenance=DateTime.MinValue;
            var pulse=new Timer(PulseService,null,150,250);
            while(!shutdown){
                var listener=Listener();
                var ready=listener.BeginWaitForConnection(null,null);
                while(!ready.AsyncWaitHandle.WaitOne(500)){
                    lock(Gate){
                        // Dispatch runs on the independent timer even while clients continuously poll.
                        if(shutdown || (clients==0&&!Jobs.Any(Active)&&(DateTime.UtcNow-last).TotalSeconds>Setting("idle_seconds",900)&&!OlderClient())){shutdown=true;break;}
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
            lock(Gate){
                // A shutdown request must not race a submission already being dispatched or an async Reap() persisting exit_unverified.
                while(clients>0||Jobs.Any(Active)||RetiringChains.Count>0||RetiringWorkspaces.Count>0)Monitor.Wait(Gate,250);
                StopPool();
                while(RetiringChains.Count>0||RetiringWorkspaces.Count>0)Monitor.Wait(Gate,50);
                sqlite3_close(db);
            }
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
            if(rem<=0)throw new TimeoutException("Bridge RPC read timeout");
            using(var cts=new CancellationTokenSource(rem))
            using(cts.Token.Register(()=>{try{stream.Dispose();}catch{}})){
                int got;
                try{got=stream.ReadAsync(b,pos,n-pos,cts.Token).GetAwaiter().GetResult();}
                catch(Exception){if(cts.IsCancellationRequested)throw new TimeoutException("Bridge RPC read timeout");throw;}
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
        if(rem<=0)throw new TimeoutException("Bridge RPC write timeout");
        using(var cts=new CancellationTokenSource(rem))
        using(cts.Token.Register(()=>{try{stream.Dispose();}catch{}})){
            try{
                stream.WriteAsync(hdr,0,4,cts.Token).GetAwaiter().GetResult();
                stream.WriteAsync(bytes,0,bytes.Length,cts.Token).GetAwaiter().GetResult();
                stream.FlushAsync(cts.Token).GetAwaiter().GetResult();
            }catch(Exception){if(cts.IsCancellationRequested)throw new TimeoutException("Bridge RPC write timeout");throw;}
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
                    if(i==2||noAutoStart)throw;
                    CheckMigrationLock(migTok);
                    LaunchService();
                    continue;
                }
                var pkt=J.Obj().Set("tool",tool).Set("args",args).Set("interactive",CanAsk);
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
            }catch(Exception e){if(!cancel.IsCancellationRequested)Send(Answer(id,ToolResult(Err("REQUEST_FAILED",e.Message))),header);}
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
        }catch(Exception e){Console.WriteLine(Err("CLIENT_ERROR",e.Message).ToJson());return 2;}
    }

}
}
