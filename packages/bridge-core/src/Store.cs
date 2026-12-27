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

    public const string Version="3.5.0";
    static readonly UTF8Encoding Utf=new UTF8Encoding(false);
    static string ResolveBaseDir(){
        string envBase=Environment.GetEnvironmentVariable("BRIDGE_V3_BASE");
        if(string.IsNullOrWhiteSpace(envBase)){
            try{envBase=Environment.GetEnvironmentVariable("BRIDGE_V3_BASE",EnvironmentVariableTarget.User);}catch{}
        }
        return Path.GetFullPath(string.IsNullOrWhiteSpace(envBase)
            ?Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"AgyCodexBridge","v3")
            :envBase.Trim());
    }
    internal static readonly string BaseDir=ResolveBaseDir();
    static readonly string LegacyHome=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"AgyCodexBridge","v3");
    internal static readonly bool Production=string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BRIDGE_V3_HOME"));
    internal static readonly string Home=Path.GetFullPath(Production?Path.Combine(BaseDir,"data"):Environment.GetEnvironmentVariable("BRIDGE_V3_HOME"));
    static readonly string SettingsFile=Path.Combine(Production?Path.Combine(BaseDir,"config"):Home,"settings.json");
    static readonly object Gate=new object();
    static readonly object SettingsLock=new object();
    static readonly HashSet<string> HotReloadKeys=new HashSet<string>(StringComparer.Ordinal){
        "max_auto_repair_rounds","codex_effort_filter","catalog_ttl_seconds","timeout_seconds",
        "foreground_seconds","read_retries","parallelism","idle_seconds","process_idle_seconds",
        "launch_seconds","health_seconds","handoff_seconds","metadata_days","body_days",
        "patch_days","log_days","storage_mb","reserve_mb","backup_days",
        "max_snapshot_mb","max_snapshot_files","process_reuse"
    };
    static J bootSettings;
    static bool bootSettingsLoaded;
    static J cachedSettings;
    static string cachedSettingsStamp="";
    static string settingsStatus="uninitialized";
    static string settingsLastGoodUtc="";
    static string settingsLastError="";
    static bool settingsBootCorrupt;
    static bool IsSafeLocalRootPath(string path){
        if(string.IsNullOrWhiteSpace(path))return false;
        string trimmed=path.Trim();
        if(trimmed.StartsWith(@"\\",StringComparison.Ordinal))return false;
        if(!Path.IsPathRooted(trimmed))return false;
        string root=Path.GetPathRoot(trimmed);
        if(string.IsNullOrEmpty(root)||root.Length<3||root[1]!=':'||(root[2]!='\\'&&root[2]!='/'))return false;
        try{
            string full=Path.GetFullPath(trimmed);
            // P1-R2-02: Never accept bare drive roots (e.g. C:\ or D:\) as bridge storage root.
            if(string.Equals(full.TrimEnd('\\'),root.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase))return false;
            var di=new DriveInfo(root);
            if(di.DriveType==DriveType.Network||di.DriveType==DriveType.NoRootDirectory)return false;
            return Directory.Exists(root);
        }catch{return false;}
    }
    static void AssertNoReparsePointAncestors(string targetPath,string errorCode){
        Check(IsSafeLocalRootPath(targetPath),errorCode);
        string full=Path.GetFullPath(targetPath);
        string cur=full;
        // Walk ALL existing ancestors up to the drive root without stopping at the first existing directory.
        while(!string.IsNullOrEmpty(cur)){
            if(Directory.Exists(cur)||File.Exists(cur)){
                Check((File.GetAttributes(cur)&FileAttributes.ReparsePoint)==0,errorCode);
                string realCur;
                Check(BinaryLocator.TryResolveRealPathStrict(cur,out realCur)&&Same(realCur,cur),errorCode);
            }
            string parent=Path.GetDirectoryName(cur);
            if(string.IsNullOrEmpty(parent)||Same(parent,cur))break;
            cur=parent;
        }
    }
    static bool TryReadSettingsBytesSafe(out byte[] bytes,out string fileStamp,out string err){
        bytes=null;fileStamp="missing";err="";
        try{
            if(!File.Exists(SettingsFile))return false;
            if((File.GetAttributes(SettingsFile)&FileAttributes.ReparsePoint)!=0){
                fileStamp="reparse";err="SETTINGS_REPARSE_POINT_REJECTED";return false;
            }
            var fiBefore=new FileInfo(SettingsFile);
            string pre=fiBefore.Length+"|"+fiBefore.LastWriteTimeUtc.Ticks;
            byte[] data;
            using(var fs=new FileStream(SettingsFile,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var ms=new MemoryStream()){
                fs.CopyTo(ms);
                data=ms.ToArray();
            }
            var fiAfter=new FileInfo(SettingsFile);
            string post=fiAfter.Length+"|"+fiAfter.LastWriteTimeUtc.Ticks;
            if(pre!=post){fileStamp="changed_during_read";err="SETTINGS_CHANGED_DURING_READ";return false;}
            string sha;
            using(var h=SHA256.Create())sha=Hex(h.ComputeHash(data));
            bytes=data;
            fileStamp=post+"|"+sha;
            return true;
        }catch(Exception ex){
            fileStamp="err";err=Clean(ex.Message);return false;
        }
    }
    static J BuildEffectiveSettings(J bootBase,J hotOverlay){
        J merged=J.Obj();
        if(bootBase!=null&&bootBase.Kind==JsonKind.Object){
            foreach(var kv in bootBase.AsObjectPairs()){
                if(!HotReloadKeys.Contains(kv.Key))merged.Set(kv.Key,J.Parse(kv.Value.ToJson()));
            }
        }
        J hotSrc=(hotOverlay!=null&&hotOverlay.Kind==JsonKind.Object)?hotOverlay:bootBase;
        if(hotSrc!=null&&hotSrc.Kind==JsonKind.Object){
            foreach(string k in HotReloadKeys){
                if(hotSrc.Has(k))merged.Set(k,J.Parse(hotSrc[k].ToJson()));
            }
        }
        return merged;
    }
    static void EnsureBootSettingsLoaded(){
        lock(SettingsLock){
            if(bootSettingsLoaded)return;
            bootSettingsLoaded=true;
            byte[] data;string stamp;string err;
            if(!File.Exists(SettingsFile)){
                bootSettings=J.Obj();
                cachedSettings=BuildEffectiveSettings(bootSettings,null);
                cachedSettingsStamp="missing";
                settingsStatus="default_empty";
                settingsLastError="";
                return;
            }
            if(TryReadSettingsBytesSafe(out data,out stamp,out err)){
                J parsed;
                if(J.TryParse(Utf.GetString(data),out parsed)&&parsed.Kind==JsonKind.Object){
                    bootSettings=parsed;
                    cachedSettings=BuildEffectiveSettings(bootSettings,parsed);
                    cachedSettingsStamp=stamp;
                    settingsStatus="ok";
                    settingsLastGoodUtc=Now();
                    settingsLastError="";
                    settingsBootCorrupt=false;
                    return;
                }
                err="INVALID_JSON_OBJECT";
            }
            bootSettings=J.Obj().Set("max_auto_repair_rounds",0).Set("notifications",false);
            cachedSettings=J.Parse(bootSettings.ToJson());
            cachedSettingsStamp="boot_corrupt";
            settingsBootCorrupt=true;
            settingsStatus="boot_parse_error_fail_closed";
            settingsLastError=err;
        }
    }
    internal static string SettingsStamp(){
        EnsureBootSettingsLoaded();
        lock(SettingsLock){
            byte[] data;string stamp;string err;
            if(TryReadSettingsBytesSafe(out data,out stamp,out err))return stamp;
            return cachedSettingsStamp;
        }
    }
    internal static bool IsSettingsBootCorrupt(){
        EnsureBootSettingsLoaded();
        lock(SettingsLock){return settingsBootCorrupt;}
    }
    internal static void EnsureStoragePathsSafe(bool createDirs){
        if(Production){
            AssertNoReparsePointAncestors(BaseDir,"BRIDGE_DATA_NOT_MOUNTED");
            if(createDirs){
                // P1-R2-02: Never overwrite ACL on an already-existing parent BaseDir; only apply private ACL if BaseDir is newly created,
                // and always enforce private ACL on bridge-dedicated subdirs (config/ and data/).
                PrivateDirectory(BaseDir,false);
                string realBase;
                Check(BinaryLocator.TryResolveRealPathStrict(BaseDir,out realBase)&&Same(realBase,BaseDir),"BRIDGE_DATA_NOT_MOUNTED");
            }else if(Directory.Exists(BaseDir)){
                string realBase;
                Check(BinaryLocator.TryResolveRealPathStrict(BaseDir,out realBase)&&Same(realBase,BaseDir),"BRIDGE_DATA_NOT_MOUNTED");
            }
            string cfgDir=Path.Combine(BaseDir,"config");
            AssertNoReparsePointAncestors(cfgDir,"BRIDGE_DATA_NOT_MOUNTED");
            if(createDirs){
                PrivateDirectory(cfgDir,true);
                string realCfg;
                Check(BinaryLocator.TryResolveRealPathStrict(cfgDir,out realCfg)&&Same(realCfg,cfgDir),"BRIDGE_DATA_NOT_MOUNTED");
            }else if(Directory.Exists(cfgDir)){
                string realCfg;
                Check(BinaryLocator.TryResolveRealPathStrict(cfgDir,out realCfg)&&Same(realCfg,cfgDir),"BRIDGE_DATA_NOT_MOUNTED");
            }
            if(File.Exists(SettingsFile)){
                Check((File.GetAttributes(SettingsFile)&FileAttributes.ReparsePoint)==0,"BRIDGE_DATA_NOT_MOUNTED");
            }
        }
        AssertNoReparsePointAncestors(Home,"INVALID_DATA_DIRECTORY");
        if(createDirs){
            PrivateDirectory(Home,true);
            string realHome;
            Check(BinaryLocator.TryResolveRealPathStrict(Home,out realHome)&&Same(realHome,Home),"INVALID_DATA_DIRECTORY");
        }else if(Directory.Exists(Home)){
            string realHome;
            Check(BinaryLocator.TryResolveRealPathStrict(Home,out realHome)&&Same(realHome,Home),"INVALID_DATA_DIRECTORY");
        }
        string cacheSub=Path.Combine(Home,"cache");
        if(Directory.Exists(cacheSub)){
            Check((File.GetAttributes(cacheSub)&FileAttributes.ReparsePoint)==0,"INVALID_DATA_DIRECTORY");
            string realCache;
            Check(BinaryLocator.TryResolveRealPathStrict(cacheSub,out realCache)&&Same(realCache,cacheSub),"INVALID_DATA_DIRECTORY");
        }
        // P1-R2-02: Explicitly guard Home\jobs against ReparsePoint/Junction and enforce private ACL on bridge-owned jobs root.
        string jobsSub=Path.Combine(Home,"jobs");
        if(createDirs){
            PrivateDirectory(jobsSub,true);
            string realJobs;
            Check(BinaryLocator.TryResolveRealPathStrict(jobsSub,out realJobs)&&Same(realJobs,jobsSub),"INVALID_DATA_DIRECTORY");
        }else if(Directory.Exists(jobsSub)){
            Check((File.GetAttributes(jobsSub)&FileAttributes.ReparsePoint)==0,"INVALID_DATA_DIRECTORY");
            string realJobs;
            Check(BinaryLocator.TryResolveRealPathStrict(jobsSub,out realJobs)&&Same(realJobs,jobsSub),"INVALID_DATA_DIRECTORY");
        }
        foreach(string dbName in new[]{"bridge.sqlite3","bridge.sqlite3-wal","bridge.sqlite3-shm"}){
            string dbFile=Path.Combine(Home,dbName);
            if(File.Exists(dbFile)){
                Check((File.GetAttributes(dbFile)&FileAttributes.ReparsePoint)==0,"INVALID_DATA_DIRECTORY");
            }
        }
    }
    internal static J Settings{
        get{
            EnsureBootSettingsLoaded();
            lock(SettingsLock){
                if(!File.Exists(SettingsFile)){
                    if(cachedSettings!=null){
                        if(settingsBootCorrupt)settingsStatus="boot_parse_error_fail_closed";
                        else if(settingsStatus=="ok")settingsStatus="missing_kept_last_good";
                        return cachedSettings;
                    }
                    cachedSettings=J.Obj().Set("max_auto_repair_rounds",0).Set("notifications",false);
                    settingsStatus="default_empty";
                    return cachedSettings;
                }
                byte[] data;string stamp;string err;
                if(!TryReadSettingsBytesSafe(out data,out stamp,out err)){
                    settingsStatus=settingsBootCorrupt?"boot_parse_error_fail_closed":"parse_error_kept_last_good";
                    settingsLastError=err;
                    return cachedSettings??J.Obj().Set("max_auto_repair_rounds",0);
                }
                if(cachedSettings!=null&&cachedSettingsStamp==stamp){
                    // P2-R2-03: Restore healthy status if exact original valid file returned after temporary missing/corrupt state.
                    if(!settingsBootCorrupt&&(settingsStatus=="missing_kept_last_good"||settingsStatus=="parse_error_kept_last_good")){
                        settingsStatus="ok";
                        settingsLastError="";
                    }
                    return cachedSettings;
                }
                J parsed;
                if(J.TryParse(Utf.GetString(data),out parsed)&&parsed.Kind==JsonKind.Object){
                    cachedSettings=BuildEffectiveSettings(bootSettings,parsed);
                    cachedSettingsStamp=stamp;
                    settingsStatus=settingsBootCorrupt?"boot_corrupt_restart_required":"ok";
                    settingsLastGoodUtc=Now();
                    settingsLastError="";
                    return cachedSettings;
                }
                settingsStatus=settingsBootCorrupt?"boot_parse_error_fail_closed":"parse_error_kept_last_good";
                settingsLastError="INVALID_JSON_OBJECT";
                return cachedSettings??J.Obj().Set("max_auto_repair_rounds",0);
            }
        }
    }
    internal static J SettingsDiagnostics(){
        J _=Settings;
        lock(SettingsLock){
            var keys=J.Arr();
            foreach(string k in HotReloadKeys.OrderBy(x=>x,StringComparer.Ordinal))keys.Add(J.Str(k));
            return J.Obj()
                .Set("status",settingsStatus)
                .Set("last_good_utc",settingsLastGoodUtc)
                .Set("error",settingsLastError)
                .Set("boot_corrupt",settingsBootCorrupt)
                .Set("restart_required",settingsBootCorrupt)
                .Set("hot_reload_keys",keys);
        }
    }
    internal static string BootSettingString(string name,string fallback=""){EnsureBootSettingsLoaded();return (bootSettings??J.Obj()).GetString(name,fallback).Trim();}
    internal static bool BootSettingBool(string name,bool fallback=false){EnsureBootSettingsLoaded();return (bootSettings??J.Obj()).GetBool(name,fallback);}
    internal static int Setting(string name,int value){int v=Settings.GetInt(name,value);return v<=0?value:v;}
    internal static int SettingNonNegative(string name,int value){
        int safeFallback=string.Equals(name,"max_auto_repair_rounds",StringComparison.Ordinal)?0:value;
        J s=Settings;
        if(s==null||!s.Has(name))return safeFallback;
        int v=s.GetInt(name,safeFallback);
        return v<0?safeFallback:v;
    }
    internal static JsonNode SettingNode(string name){J s=Settings;return s!=null&&s.Has(name)?s[name]:null;}
    internal static string SettingString(string name,string fallback=""){return Settings.GetString(name,fallback).Trim();}
    internal static string ComputeFileSha256(string path){return Digest(path);}
    static string Now(){return DateTime.UtcNow.ToString("o");}
    static string ID(){return Guid.NewGuid().ToString("N");}
    static double Age(string stamp){
        DateTime d;
        return DateTime.TryParse(stamp,null,DateTimeStyles.RoundtripKind,out d)?Math.Max(0,(DateTime.UtcNow-d.ToUniversalTime()).TotalSeconds):0;
    }
    static string S(this J n,string k){return n.GetString(k,"");}
    static string Hex(byte[] b){return BitConverter.ToString(b).Replace("-","").ToLowerInvariant();}
    static string Hash(string s){using(var h=SHA256.Create())return Hex(h.ComputeHash(Utf.GetBytes(s)));}
    static string Cut(string s,int max){return s.Length<=max?s:s.Substring(0,max)+"…";}
    static string Clean(string s){
        s=Regex.Replace(s??"", @"(?i)(Bearer\s+|(?:access[_-]?token|authorization|token|password|api[_-]?key|secret|refresh[_-]?token)[""']?\s*[:=]\s*[""']?)(?:Bearer\s+)?[^\s,;""'&]+","$1[redacted]");
        return Regex.Replace(s,@"(?i)\b(?:sk-[a-zA-Z0-9_-]{12,}|gh[pousr]_[a-zA-Z0-9]{12,}|AIza[a-zA-Z0-9_-]{20,})","[redacted]");
    }
    internal sealed class BridgeException : InvalidOperationException {
        public readonly string Code;
        public BridgeException(string code,string message):base(message){
            Code=string.IsNullOrWhiteSpace(code)?"BRIDGE_ERROR":code.Trim();
        }
    }
    static readonly HashSet<string> KnownErrorCodes=new HashSet<string>(StringComparer.Ordinal){
        "ACTIVE_TASKS","ALLOWLIST_REQUIRES_ISOLATION","ALLOWLIST_REQUIRES_WRITE","AMBIGUOUS","AMBIGUOUS_MODEL_BACKEND",
        "APPROVAL_EXPIRED","BACKEND_FAILED","BACKEND_NOT_INSTALLED","BACKUP_INVALID","BASE_DIR_MISMATCH",
        "BASELINE_CHANGED_DURING_COPY","BASELINE_INTEGRITY","BRIDGE_DATA_NOT_MOUNTED","BRIDGE_RPC_TIMEOUT","BRIDGE_SERVICE_UNREACHABLE","BUDGET_EXHAUSTED","BUDGET_OVERFLOW",
        "CANCELLED","CANCELLED_IS_FINAL","CANDIDATE_CHANGED","CATALOG_REFRESH_CONTENDED","CHAIN_SCOPE_MISMATCH",
        "CHANGED_DURING_SNAPSHOT","CHANGED_RECOVERY_JOURNAL","CLAIM_EXPIRED","CLAIM_REQUIRED","CODEX_RUNTIME_INTEGRITY_FAILED","CODEX_RUNTIME_INTEGRITY_FAILURE",
        "COMMIT_RECEIPT_MISMATCH","CONCURRENT_USER_EDIT","CONCURRENT_WRITE_NOT_APPROVED","CONFLICT",
        "CONTROL_HELD_BY_ANOTHER_CONVERSATION","COORDINATOR_MUST_BE_MAIN_READ_ONLY","COPY_PATH_CHANGED",
        "CROSS_REVIEW_REQUIRES_DIFFERENT_BACKENDS","CYCLE_OR_UNKNOWN_DEPENDENCY","DELIVERED_GROUP_CHANGED","DELIVERY_ERROR",
        "DEPENDENCY_CHANGED","DESTINATION_CHANGED","DIRECTORY_CONFLICT","DISK_RESERVE","DSH_OVERLAY_READONLY_FAILED","DSH_YAML_FILE_MISSING","EFFORT_CONFLICT",
        "EXECUTION_FAILED","EXECUTION_TIMEOUT","EXISTING_COPY","EXPECTED_BRIDGE_EXE_MISSING","FILE_CHANGED_DURING_BACKUP","FILE_UNAVAILABLE",
        "INCOMPLETE_SNAPSHOT","INSTANCE_EXE_MISMATCH","INVALID_ALLOWED_FILE","INVALID_ALLOWED_FILES","INVALID_BASELINE_CACHE",
        "INVALID_BUILD_DIRECTORY","INVALID_CALLS","INVALID_CATEGORY","INVALID_CODEX_HOME","INVALID_DATA_DIRECTORY",
        "INVALID_DEPENDENCIES","INVALID_DESTINATION","INVALID_DSH_HOME","INVALID_DSH_SELECTION","INVALID_DSH_TEMP_DIRECTORY","INVALID_EXECUTION",
        "INVALID_GOAL","INVALID_ID","INVALID_ISOLATION","INVALID_JSON","INVALID_KEY","INVALID_MODE","INVALID_OBJECT",
        "INVALID_OR_DUPLICATED_STEP","INVALID_PLAN_SIZE","INVALID_PROMPT","INVALID_PROPOSAL","INVALID_RELATIVE_PATH",
        "INVALID_RISK","INVALID_SESSION","INVALID_STEP_MODE","INVALID_TAGS","INVALID_TIMEOUT","INVALID_TOKENS",
        "INVALID_TRANSACTION","INVALID_TRANSACTION_CURSOR","INVALID_VALUE","INVALID_WORKSPACE","JOB_BUSY",
        "JOB_BUSY_OR_RECOVERY_PENDING","JOB_NOT_FOUND","KEEP_OR_DISCARD_REMAINING_FIRST","LINK_IN_PATH","LOGIN_ENTRY_CHANGED",
        "LOGIN_REGISTRY_UNAVAILABLE","MAIN_REVIEW_REQUIRED","MERGE_IN_PROGRESS","MERGED_VALIDATION_FAILED","MIGRATION_IN_PROGRESS",
        "MIGRATION_RECOVERY_REQUIRED","MISSING_CANDIDATE","MISSING_CONTEXT_ID","MISSING_JOB_ID","MISSING_MODEL","MISSING_OR_INVALID_EFFORT","MISSING_WORKSPACE_COPY",
        "NEWER_EDIT","NEWER_EDIT_AFTER_COMMIT","NOT_AUTHORIZED","NOT_FOUND","NOT_RESUMABLE","NOT_WAITING_APPROVAL",
        "NO_ACTIVE_CLAIM","NO_DIFF","NO_MATCHING_BACKUP","NO_PENDING_MERGE","NO_PENDING_RECOVERY","NO_SAFE_CANDIDATE",
        "NO_SCOPE_REQUEST","NO_UNDO_AVAILABLE","NO_VERIFIED_CHANGES","OBJECT_CHANGED","ONLY_NEW_GENERAL_LESSONS_CAN_BE_SHARED",
        "PATH_OUTSIDE_SCOPE","PAUSE_AND_WAIT_FOR_RUNNING_STEPS","PINNED_CODEX_CLI_REQUIRED","PLAN_ALREADY_DECIDED","POST_WRITE_CONFLICT",
        "PREDECESSOR_NOT_COMPLETED","PRESERVED_NEWER_EDIT","PRESERVED_UNEXPECTED_BACKUP","PROCESS_EXIT_UNVERIFIED",
        "PRODUCTION_ONLY","PROJECT_ARCHIVED","PROJECT_CHANGED_OR_BUSY","PROJECT_CHANGED_REVIEW_AGAIN","PROJECT_MEMORY_FULL",
        "PROJECT_MISMATCH","PROJECT_NOT_AUTHORIZED_OR_PAUSED","PROJECT_NOT_FOUND","PROJECT_REVOKED",
        "PROTECTED_OR_GENERATED_OUTPUT","RECLAIM_OR_CONTINUE_BEFORE_APPROVAL","RECOVERY_CHANGED_OR_BUSY",
        "RECOVERY_MANUAL_INSPECTION_REQUIRED","RECOVERY_PENDING","RECOVERY_PREVIEW_REQUIRED","RECOVERY_REVIEW",
        "RECOVERY_WORKSPACE_CHANGED","RECURSION_BLOCKED","REMOVE_CREDENTIALS_FROM_CATEGORY","REMOVE_CREDENTIALS_FROM_GOAL",
        "REMOVE_CREDENTIALS_FROM_KEY","REMOVE_CREDENTIALS_FROM_PROMPT","REMOVE_CREDENTIALS_FROM_VALUE",
        "REMOVE_PROJECT_IDENTIFIERS","REQUEST_ID_CONFLICT","RESERVED_REQUEST_ID","RESOLVE_CANDIDATES_FIRST",
        "RESTORE_REQUIRES_BACKGROUND","RESULT_TOO_LARGE","RETRY_REQUIRES_FAILED_READ","REVIEW_CHANGED_CANDIDATE",
        "REVIEW_REQUIRED","REVOCATION_PENDING","SCOPE_APPROVAL_REQUIRED","SELECT_ONE_CONFLICT_FILE","SERVICE_STOPPING",
        "SESSION_SCOPE_MISMATCH","SETTINGS_BOOT_CORRUPT_RESTART_REQUIRED","SHARED_ATTRIBUTION_UNVERIFIED",
        "SHARED_UNDO_OUTSIDE_TARGET","SHARED_UNDO_REQUIRES_EXPLICIT_FILE","SHARED_VALIDATION_FAILED",
        "SHARED_WORKSPACE_MAY_HAVE_CHANGED","SIMULATED_IO","SIMULATED_PARTIAL_COPY","SNAPSHOT_CAPACITY",
        "SNAPSHOT_INCOMPLETE","SPECIFY_EVENT_OR_WORKSPACE","SPEC_MAIN_AND_STEPS_REQUIRED","STALE_PROPOSAL","STALE_REVISION","STEP_AUTHORIZATION_MISMATCH",
        "STEP_MODEL_NOT_AUTHORIZED","STORAGE_PRESSURE","TARGET_NOT_ALLOWED","TEMPORARY_FILE_COLLISION","TIMEOUT",
        "TRUSTED_DSH_BINARY_UNAVAILABLE","UNBOUND_SESSION","UNEXPECTED_WORKSPACE_COPY","UNKNOWN_MEMORY_TYPE","UNKNOWN_MODEL",
        "UNKNOWN_PROJECT_ACTION","USER_CONFIRMATION_REQUIRED","VALIDATION_FAILED","VALIDATOR_CHANGED_FILES",
        "WINDOWS_SANDBOX_PROFILE_CHANGED","WINDOWS_SANDBOX_PROFILE_MISSING","WORKSPACE_CHANGED",
        "WORKSPACE_CHANGED_BEFORE_REPAIR","WORKSPACE_CHANGED_DURING_COPY","WORKSPACE_CHANGED_DURING_VALIDATION",
        "WORKSPACE_MUST_EXIST_LOCAL_ABSOLUTE","WORKSPACE_REQUIRED"
    };
    internal static string ExtractControlledErrorCode(string fallbackCode,string message){
        string clean=message??"";
        var m=Regex.Match(clean,@"^([A-Z][A-Z0-9_]{2,})(?:$|:|\s)");
        if(m.Success&&KnownErrorCodes.Contains(m.Groups[1].Value))return m.Groups[1].Value;
        return fallbackCode;
    }
    internal static J Err(string code,string message,string explicitErrorCode=null){
        string clean=Cut(Clean(message),1200);
        string errCode=!string.IsNullOrWhiteSpace(explicitErrorCode)?explicitErrorCode.Trim():ExtractControlledErrorCode(code,clean);
        return J.Obj().Set("success",false).Set("error",code).Set("error_code",errCode).Set("message",clean);
    }
    internal static J ErrFromException(string fallbackCode,Exception ex){
        if(ex==null)return Err(fallbackCode,"Unknown error",fallbackCode);
        var be=ex as BridgeException;
        if(be!=null)return Err(fallbackCode,be.Message,be.Code);
        if(ex is OperationCanceledException)return Err(fallbackCode,ex.Message,"CANCELLED");
        if(ex is TimeoutException)return Err(fallbackCode,ex.Message,"TIMEOUT");
        if(ex is QuotaException)return Err(fallbackCode,ex.Message,"BUDGET_EXHAUSTED");
        return Err(fallbackCode,ex.Message);
    }
    static void Check(bool ok,string msg){
        if(!ok){
            string code=ExtractControlledErrorCode("",msg);
            if(code!="")throw new BridgeException(code,msg);
            throw new InvalidOperationException(msg);
        }
    }
    static string PathFor(J job,string name){
        if(PreMutationExitGuard&&GuardedMutationTargetJob!=null){
            lock(Gate)AssertWorkspaceExitVerified(GuardedMutationWorkspaceRoot,GuardedMutationTargetJob);
        }
        string jobsRoot=Path.Combine(Home,"jobs");
        if(Directory.Exists(jobsRoot))Check((File.GetAttributes(jobsRoot)&FileAttributes.ReparsePoint)==0,"INVALID_DATA_DIRECTORY");
        string jobDir=Path.Combine(jobsRoot,job.S("job_id"));
        if(Directory.Exists(jobDir))Check((File.GetAttributes(jobDir)&FileAttributes.ReparsePoint)==0,"INVALID_DATA_DIRECTORY");
        return Path.Combine(jobDir,name);
    }
    static void Atomic(string path,string value){
        bool isPreCommitGate=false;
        if(GuardedMutationTargetJob!=null){
            string leaf=Path.GetFileName(path);
            isPreCommitGate=(string.Equals(leaf,"journal.json",StringComparison.OrdinalIgnoreCase)&&!File.Exists(path))||
                            string.Equals(leaf,"recovery-review.json",StringComparison.OrdinalIgnoreCase);
            if(isPreCommitGate)lock(Gate)AssertWorkspaceExitVerified(GuardedMutationWorkspaceRoot,GuardedMutationTargetJob);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var tmp=path+"."+ID()+".temp";
        try{
            using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                var b=Utf.GetBytes(value);f.Write(b,0,b.Length);f.Flush(true);
            }
            if(File.Exists(path))File.Replace(tmp,path,null);else File.Move(tmp,path);
            if(isPreCommitGate)PreMutationExitGuard=false;
        }finally{
            if(File.Exists(tmp)){try{File.Delete(tmp);}catch{}}
        }
    }
    static string Read(string path){return File.Exists(path)?File.ReadAllText(path,Utf):"";}
    static string Q(string value){return "'"+(value??"").Replace("'","''").Replace("\0","")+"'";}
    static IntPtr db;
    const string Sqlite="winsqlite3.dll";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int ResultCallback(IntPtr state,int count,IntPtr fields,IntPtr names);
    [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_open16([MarshalAs(UnmanagedType.LPWStr)] string path,out IntPtr database);
    [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_exec(IntPtr database,byte[] sql,ResultCallback cb,IntPtr state,out IntPtr error);
    [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl)]static extern void sqlite3_free(IntPtr p);
    [DllImport(Sqlite,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_close(IntPtr database);
    static string Unpack(IntPtr ptr){
        if(ptr==IntPtr.Zero)return "";
        int n=0;while(Marshal.ReadByte(ptr,n)!=0)n++;
        var buf=new byte[n];Marshal.Copy(ptr,buf,0,n);return Utf.GetString(buf);
    }
    static List<string> Sql(string sql){
        lock(Gate){
            var rows=new List<string>();
            IntPtr err;
            ResultCallback cb=delegate(IntPtr _,int count,IntPtr items,IntPtr names){
                if(count>0)rows.Add(Unpack(Marshal.ReadIntPtr(items)));return 0;
            };
            int rc=sqlite3_exec(db,Utf.GetBytes(sql+"\0"),cb,IntPtr.Zero,out err);
            if(rc!=0){string message=Unpack(err);sqlite3_free(err);throw new IOException("SQLite "+rc+" "+message);}
            return rows;
        }
    }
    static void Tx(string sql){
        lock(Gate){try{Sql("BEGIN IMMEDIATE;"+sql+";COMMIT;");}catch{try{Sql("ROLLBACK;");}catch{}throw;}}
    }
    static void PrivateDirectory(string path,bool applyAclIfExisting=true){
        var sid=WindowsIdentity.GetCurrent().User;
        var acl=new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        if(!Directory.Exists(path))Directory.CreateDirectory(path,acl);
        else{
            Check((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,"Invalid storage root");
            if(applyAclIfExisting){
                try{Directory.SetAccessControl(path,acl);}
                catch(Exception ex){HealthError="Storage ACL warning on "+Path.GetFileName(path)+": "+Cut(Clean(ex.Message),140);}
            }
        }
        Check((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,"Invalid storage root");
    }
    static void Open(){
        EnsureStoragePathsSafe(true);
        if(Production&&!File.Exists(SettingsFile)){
            Atomic(SettingsFile,J.Obj().Set("max_auto_repair_rounds",0).Set("notifications",false).ToJson());
        }
        EnsureBootSettingsLoaded();
        Check(sqlite3_open16(Path.Combine(Home,"bridge.sqlite3"),out db)==0,"Cannot open local SQLite");
        Sql("pragma busy_timeout=5000;pragma journal_mode=WAL;pragma synchronous=FULL;");
        Check(Sql("pragma user_version;").Single()=="0" || Sql("pragma user_version;").Single()=="1","Unknown storage version");
        Tx(@"CREATE TABLE IF NOT EXISTS jobs(ord INTEGER PRIMARY KEY AUTOINCREMENT,id TEXT UNIQUE,body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS events(seq INTEGER PRIMARY KEY AUTOINCREMENT,id TEXT,ts TEXT,kind TEXT,msg TEXT,unread INTEGER);
        CREATE INDEX IF NOT EXISTS events_job ON events(id,seq);
        CREATE TABLE IF NOT EXISTS catalog(name TEXT PRIMARY KEY,ts TEXT,body TEXT);
        CREATE TABLE IF NOT EXISTS approvals(id TEXT,ts TEXT,decision TEXT,reason TEXT);
        CREATE TABLE IF NOT EXISTS projects(id TEXT PRIMARY KEY,body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS project_events(seq INTEGER PRIMARY KEY AUTOINCREMENT,project TEXT,ts TEXT,kind TEXT,body TEXT);
        CREATE INDEX IF NOT EXISTS project_id_seq ON project_events(project,seq);
        CREATE TABLE IF NOT EXISTS job_index(id TEXT PRIMARY KEY,ws TEXT,chain TEXT,project TEXT,status TEXT,updated TEXT);
        CREATE INDEX IF NOT EXISTS by_workspace ON job_index(ws,status,updated);
        CREATE INDEX IF NOT EXISTS by_chain ON job_index(chain,updated);
        CREATE INDEX IF NOT EXISTS by_project ON job_index(project,status);
        CREATE INDEX IF NOT EXISTS by_status ON job_index(status,updated);
        CREATE TABLE IF NOT EXISTS deliveries(id TEXT PRIMARY KEY,job TEXT,ts TEXT,undo INTEGER,receipt TEXT);
        CREATE INDEX IF NOT EXISTS by_delivery_job ON deliveries(job);
        CREATE TABLE IF NOT EXISTS model_calls(id TEXT PRIMARY KEY,job TEXT,project TEXT,model TEXT,purpose TEXT,ts TEXT,body TEXT);
        CREATE INDEX IF NOT EXISTS by_call_job ON model_calls(job);
        CREATE INDEX IF NOT EXISTS by_call_project ON model_calls(project,ts);
        CREATE INDEX IF NOT EXISTS by_model ON model_calls(model,ts);
        PRAGMA user_version=1");
        LoadProjects();
        var indexSql=new StringBuilder();
        foreach(string row in Sql("SELECT body FROM jobs ORDER BY ord")){
            var job=J.Parse(row);IndexJob(job);
            string jobDir=Path.Combine(Home,"jobs",job.S("job_id"));
            if(!job.GetBool("exit_unverified")&&Directory.Exists(jobDir)){
                try{
                    Check((File.GetAttributes(jobDir)&FileAttributes.ReparsePoint)==0,"ReparsePoint in job directory");
                    foreach(var f in Directory.GetFiles(jobDir,"dsh-overlay-*")){
                        File.SetAttributes(f,FileAttributes.Normal);File.Delete(f);
                    }
                    foreach(var d in Directory.GetDirectories(jobDir,"dsh-temp-*")){
                        CleanCopy(d);
                    }
                }catch(Exception ex){HealthError="Startup cleanup warning: "+Cut(Clean(ex.Message),160);}
            }
            if(job.GetBool("exit_unverified")){
                if(job.S("status")!="interrupted"||job.GetBool("cancelled")){
                    job.Set("status","interrupted").Set("phase","interrupted").Set("cancelled",false).Set("message","PROCESS_EXIT_UNVERIFIED");
                    Save(job);
                }
            }else if(Active(job) && job.S("status")!="queued"){
                if(job.S("mode")=="read-only" && job.S("phase")!="stopping" && job.GetInt("restart_count")<1)
                    job.Set("status","queued").Set("restart_count",1);
                else job.Set("status","interrupted").Set("message","Service restarted. Inspect checkpoint before resuming.");
                Save(job);
            }
            indexSql.Append(IndexSql(job));
        }
        if(indexSql.Length>0)Tx(indexSql.ToString());
        foreach(var job in Jobs){
            if(job.GetBool("exit_unverified")||Jobs.Any(x=>x.GetBool("exit_unverified")&&x.S("mode")=="write"&&Overlap(x.S("root"),job.S("root"))))continue;
            Recover(job);ReconcileDelivery(job);ReconcilePartial(job);
        }
        foreach(var job in Jobs.Where(x=>x.S("last_undo_utc")!=""&&!x.GetBool("exit_unverified")&&!Jobs.Any(y=>y.GetBool("exit_unverified")&&y.S("mode")=="write"&&Overlap(y.S("root"),x.S("root")))))InvalidateDelivery(job);
        RecoverMeter();
        // P1-R5-01: Snapshot queued jobs BEFORE RestoreProjects() transitions non-auto-restore project queued jobs to held,
        // so queued project local_merge jobs also receive boot_corrupt_held & boot_corrupt_local_merge flags.
        HashSet<string> preRestoreBootQueued=IsSettingsBootCorrupt()
            ?new HashSet<string>(Jobs.Where(j=>j.S("status")=="queued"&&!j.GetBool("exit_unverified")).Select(j=>j.S("job_id")),StringComparer.Ordinal)
            :null;
        RestoreProjects();
        // P0-R3-02: Never auto-schedule recovered queued jobs or auto-restore projects when startup settings.json was corrupt!
        if(IsSettingsBootCorrupt()){
            foreach(var p in Projects.Values.ToArray()){
                if(p.GetBool("authorized")&&!p.GetBool("paused")){
                    p.Set("paused",true).Set("state","paused");
                    Persist(p,"paused","Startup settings.json was corrupt; project held until repaired and restarted.");
                }
            }
            foreach(var job in Jobs.Where(j=>!j.GetBool("exit_unverified")&&(j.S("status")=="queued"||(preRestoreBootQueued!=null&&preRestoreBootQueued.Contains(j.S("job_id"))))).ToList()){
                // P1-R4-01 & P1-R5-01: Distinguish queued local_merge jobs (standalone or project) from regular standalone queued jobs
                // so recovery preserves zero-model-call merge semantics across corrupt-boot holds and project pauses!
                if(job.GetBool("local_merge")){
                    job.Set("boot_corrupt_held",true).Set("boot_corrupt_local_merge",true);
                }else if(string.IsNullOrEmpty(job.S("project_id"))){
                    job.Set("boot_corrupt_held",true);
                }
                State(job,"held","SETTINGS_BOOT_CORRUPT_RESTART_REQUIRED: startup settings.json was invalid; fix and restart before resuming.");
            }
        }else{
            foreach(var job in Jobs.Where(j=>j.S("status")=="queued"&&!j.GetBool("exit_unverified")).OrderBy(j=>j.S("queue_seq")).ToList())Enqueue(job);
        }
    }
    static readonly Dictionary<string,J> ByJob=new Dictionary<string,J>();
    static readonly Dictionary<string,J> ByRequest=new Dictionary<string,J>();
    static void IndexJob(J j){
        Jobs.Add(j);ByJob.Add(j.S("job_id"),j);
        if(j.S("request_id")!="")ByRequest[j.S("request_id")]=j;
    }
    static J JobId(string id){J j;return ByJob.TryGetValue(id,out j)?j:null;}
    static J RequestId(string id){J j;return ByRequest.TryGetValue(id,out j)?j:null;}
    static string IndexSql(J j){
        return "INSERT OR REPLACE INTO job_index VALUES("+Q(j.S("job_id"))+","+Q(j.S("workspace").ToUpperInvariant())+","+Q(j.S("task_chain_id"))+","+Q(j.S("project_id"))+","+Q(j.S("status"))+","+Q(j.S("updated_at_utc"))+");";
    }
    static string SaveSql(J job){
        return "INSERT OR IGNORE INTO jobs(id,body) VALUES("+Q(job.S("job_id"))+",'{}'); UPDATE jobs SET body="+Q(job.ToJson())+" WHERE id="+Q(job.S("job_id"))+";"+IndexSql(job);
    }
    static void Save(J job){if(job.GetBool("reviewer"))return;Tx(SaveSql(job));}
    static string EventSql(J j,string kind,string message,bool alert){
        return "INSERT INTO events(id,ts,kind,msg,unread) VALUES("+Q(j.S("job_id"))+","+Q(Now())+","+Q(kind)+","+Q(Cut(Clean(message),450))+","+(alert?1:0)+");";
    }
    static void Event(J j,string kind,string message){Sql(EventSql(j,kind,message,false));}
    static J Events(string id,int after,int count,bool unread,string scope=""){
        var arr=J.Arr();
        string cond=scope+(id.Length>0?" AND id="+Q(id):"")+(unread?" AND unread=1":"");
        var rows=Sql("SELECT seq||'|'||ts||'|'||id||'|'||kind||'|'||msg FROM events WHERE seq>"+Math.Max(0,after)+cond+" ORDER BY seq "+(after>0||unread?"ASC":"DESC")+" LIMIT "+Math.Max(1,Math.Min(100,count)));
        if(after<=0&&!unread)rows.Reverse();
        foreach(var row in rows){var p=row.Split(new[]{'|'},5);arr.Add(J.Obj().Set("seq",int.Parse(p[0])).Set("at",p[1]).Set("job_id",p[2]).Set("kind",p[3]).Set("message",p[4]));}
        return arr;
    }
    static void State(J j,string state,string message){
        lock(Gate){
            if(GuardedMutationTargetJob!=null)AssertWorkspaceExitVerified(GuardedMutationWorkspaceRoot,GuardedMutationTargetJob);
            if(j.GetBool("exit_unverified")&&state!="interrupted"&&state!="background")throw new InvalidOperationException("PROCESS_EXIT_UNVERIFIED");
            bool alert=(!IsActiveState(state)||state=="background");
            if(state=="completed"&&j.GetBool("delivery_pending"))j.Set("delivery_pending",false);
            if(j.S("status")=="cancelled"&&state!="cancelled")throw new InvalidOperationException("CANCELLED_IS_FINAL");
            if(state!="background")j.Set("status",state).Set("phase",state);
            j.Set("updated_at_utc",Now()).Set("message",Clean(message));
            if(state=="cancelled")j.Set("cancelled",true).Set("pending_merge",false);
            if(alert && state!="background")j.Set("finished_at_utc",Now());
            Tx(SaveSql(j)+EventSql(j,state,message,alert));
            if(GuardedMutationTargetJob==j)PreMutationExitGuard=false;
            if(alert && Settings.GetBool("notifications",true))Notice(j.S("job_id"),state);
            Monitor.PulseAll(Gate);
        }
    }
    static void Notice(string id,string state){
        // v3.4.1: Windows desktop toast/balloon notifications removed to avoid interrupting user workflow.
    }
    static long UsageBytes(DirectoryInfo dir){
        long n=0;
        if(!dir.Exists||dir.Attributes.HasFlag(FileAttributes.ReparsePoint))return 0;
        foreach(var item in dir.EnumerateFileSystemInfos()){
            if(item.Attributes.HasFlag(FileAttributes.ReparsePoint))continue;
            if(item is DirectoryInfo)n+=UsageBytes((DirectoryInfo)item);else n+=((FileInfo)item).Length;
        }
        return n;
    }
    static long Free(){return new DriveInfo(Path.GetPathRoot(Home)).AvailableFreeSpace;}
    static long Reserve(){return (long)Setting("reserve_mb",Production?30720:64)*1048576;}
    static long Budget(){
        if(!Production||!Settings.GetBool("dynamic_storage",true))return (long)Setting("storage_mb",20480)*1048576;
        const long gib=1073741824L;
        return Math.Max(10*gib,Math.Min(50*gib,Math.Max(0,Free()-Reserve())/5));
    }
    static void Capacity(long needed){
        if(Free()<needed+Reserve()||Production&&Interlocked.Read(ref LastStorage)+needed>Budget())Prune();
        if(Production&&Interlocked.Read(ref LastStorage)>Budget()&&Free()<Reserve()+needed*2)
            throw new IOException("STORAGE_PRESSURE: free capacity or archive completed work");
        Check(Free()>=needed+Reserve(),"DISK_RESERVE: insufficient snapshot space");
    }
    static long LastStorage;
    static void Prune(){
        long measured=UsageBytes(new DirectoryInfo(Home));
        SweepBaselines(measured>Budget()||Free()<Reserve());
        Interlocked.Exchange(ref LastStorage,measured);
        lock(Gate){
            int met=Setting("metadata_days",180),body=Setting("body_days",90),patch=Setting("patch_days",30);
            long budget=Budget();
            long size=measured;
            budget=Math.Min(budget,Math.Max(0,size+Free()-Reserve()));
            var unread=new HashSet<string>(Sql("SELECT DISTINCT id FROM events WHERE unread=1;"));
            foreach(var j in Jobs.ToArray()){
                bool expired=j.S("status")=="cancelled"&&Age(j.S("finished_at_utc"))>Setting("candidate_days",14)*86400.0;
                if(expired&&!j.GetBool("exit_unverified")&&!j.GetBool("pinned")&&!j.GetBool("recovery_required")&&!File.Exists(PathFor(j,"journal.json"))){
                    foreach(string part in new[]{"copy","scratch","group"})CleanCopy(PathFor(j,part));
                    if(j.GetBool("has_unmerged"))Save(j.Set("has_unmerged",false).Set("expired_candidate",true));
                }
                if(j.GetBool("exit_unverified")||ProjectProtected(j)||Active(j)||j.GetBool("recovery_required")||File.Exists(PathFor(j,"journal.json"))||unread.Contains(j.S("job_id"))||j.GetBool("pinned")||j.GetBool("has_unmerged")||!new[]{"completed","failed","cancelled","timed_out"}.Contains(j.S("status")))continue;
                double days=Age(j.S("finished_at_utc"))/86400;
                if(days>=Setting("backup_days",30)||!Production&&size>budget&&days>=2){
                    string obj=PathFor(j,"objects");
                    if(Directory.Exists(obj)){
                        long bytes=UsageBytes(new DirectoryInfo(obj));
                        if(j.GetBool("undo_available"))Save(j.Set("undo_available",false));
                        CleanCopy(obj);size-=bytes;
                    }
                    foreach(string part in new[]{"receipt.json","undone.json","reviewed-journal.json","recovery-review.json","attempts","scratch","group","copy","cursor.dat"}){
                        var tmp=PathFor(j,part);
                        if(Directory.Exists(tmp)){long n=UsageBytes(new DirectoryInfo(tmp));CleanCopy(tmp);size-=n;}
                        else if(File.Exists(tmp)){size-=new FileInfo(tmp).Length;File.Delete(tmp);}
                    }
                }
                foreach(string file in new[]{"changes.json","response.txt","context.json","input.json","checkpoint.json","delta.json","baseline.json"}){
                    var f=new FileInfo(PathFor(j,file));
                    if(f.Exists&&(days>=(file=="changes.json"||file=="delta.json"?patch:body)||!Production&&size>budget&&days>=1)){long len=f.Length;f.Delete();size-=len;}
                }
                if(days>=met&&!j.GetBool("undo_available")){
                    string k=Q(j.S("job_id"));Tx("DELETE FROM jobs WHERE id="+k+";DELETE FROM approvals WHERE id="+k+";DELETE FROM events WHERE id="+k);
                    Tx("DELETE FROM job_index WHERE id="+k+";DELETE FROM deliveries WHERE job="+k+";DELETE FROM model_calls WHERE job="+k);
                    Jobs.Remove(j);ByJob.Remove(j.S("job_id"));ByRequest.Remove(j.S("request_id"));string dir=Path.GetDirectoryName(PathFor(j,"input.json"));
                    if(Directory.Exists(dir)&&!Directory.EnumerateFileSystemEntries(dir).Any())Directory.Delete(dir);
                }
            }
            ArchiveFinishedProjects(met);
            Sql("DELETE FROM events WHERE unread=0 AND ts<"+Q(DateTime.UtcNow.AddDays(-Setting("log_days",14)).ToString("o"))+" AND id NOT IN (SELECT id FROM jobs WHERE body LIKE '%\"status\":\"running\"%');");
        }
        Interlocked.Exchange(ref LastStorage,UsageBytes(new DirectoryInfo(Home)));
    }

}
}
