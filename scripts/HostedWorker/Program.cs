using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Infrastructure.Lyrics;
using DropSpace.Infrastructure.Storage;
if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
    Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true" || args.Length != 2) return 2;
var root = Directory.CreateTempSubdirectory("DropSpace-native-");
var manifest = args[0];
var model = args[1]=="7b"?AiLyricsModelCatalog.ExperimentalLargePlain:AiLyricsModelCatalog.ExperimentalPlain;
using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var token=budget.Token;
var observations=new List<object>();
void Note(object item) {
    observations.Add(item);
    Console.WriteLine(JsonSerializer.Serialize(item));
    File.WriteAllText("observation.json",JsonSerializer.Serialize(observations,new JsonSerializerOptions{WriteIndented=true}));
}
var modelPath = Path.GetFullPath("weights.gguf");
await using (var weights = await FileFingerprint.OpenVerifiedAsync(modelPath,model.Bytes,Convert.FromHexString(model.Sha256),token)
    ?? throw new InvalidDataException("Model identity")) { }
Note(new {model.Id,model.Bytes,model.Sha256,snapshot=CpuInferenceMemoryPolicy.ReadWindowsSnapshot()});
Stream? Resolve(string name) => File.OpenRead(Path.Combine(manifest,name["DropSpace.AiLyricsRuntime.".Length..]));
var modes = args[1]=="7b"?new[]{"cpu","avx2"}:new[]{"avx2","cpu","vulkan"};
foreach(var variant in modes) {
 var runtime=new AiLyricsRuntimePackage(Resolve,root.FullName,variant!="cpu");
 string executable;
 using(var lease = await runtime.OpenResidentLeaseAsync(variant=="vulkan",token)){
    executable=lease.ExecutablePath;
    var locked=false;
    try { using var file=File.Open(executable,FileMode.Open,FileAccess.ReadWrite,FileShare.Read); }
    catch(IOException) {locked=true;}
    if(!locked)throw new InvalidOperationException("editable worker");
 }
 // Same-length corruption should be replaced on next signed resource lookup.
 using(var file=File.OpenWrite(executable)) file.WriteByte(0);
 using(var lease=await runtime.OpenResidentLeaseAsync(variant=="vulkan",token))
 using(var input=File.OpenRead(lease.ExecutablePath)) {
    if(input.ReadByte()!='M')throw new InvalidDataException();
 }
 Note(new{variant,locked=true,corrected=true});
 var options=new AiLyricsRuntimeOptions{GpuEnabled=variant=="vulkan"};
 using var runner = new PersistentPlainLyricsRunner(runtime,options);
 try {
    using var track=CancellationTokenSource.CreateLinkedTokenSource(token);
    int? pid=null;
    if(variant=="avx2" && args[1]=="small")
    {
        var stamp=File.GetLastWriteTimeUtc(modelPath);
        void Flip(){
            using var io=File.Open(modelPath,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            io.Position=io.Length-1;
            var v=io.ReadByte();
            io.Position=io.Length-1;
            io.WriteByte((byte)(v^1));
        }
        Flip();File.SetLastWriteTimeUtc(modelPath,stamp);
        try {
            await runner.RunPlainAsync("",modelPath,"probe",root.FullName,track.Token,model.Sha256);
            throw new InvalidOperationException("Accepted changed model");
        }
        catch(InvalidDataException e)when(e.Message.Contains("SHA256")){Note(new{variant,modelReplacementRejected=true,noChild=runner.ActiveProcessId==null});}
        finally{Flip();File.SetLastWriteTimeUtc(modelPath,stamp);}
    }
    for(int pass=0;pass<2;pass++){
      var sw=Stopwatch.StartNew();
      var prompt=PlainHyLyricsProtocol.BuildPrompt(pass==0?"The last train leaves at sunrise.":"The ticket office is open.","zh");
      var reply=await runner.RunPlainAsync("",modelPath,prompt,root.FullName,track.Token,model.Sha256);
      if(!PlainHyLyricsProtocol.IsCompleteLine(reply)||runner.ActiveProcessId is null||
           (pid.HasValue&&runner.ActiveProcessId!=pid))throw new InvalidDataException();
      pid=runner.ActiveProcessId;
      var denied=false;
      try{using var editable=File.Open(modelPath,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);}
      catch(IOException){denied=true;}
      if(!denied)throw new InvalidDataException("Modified a live weight file");
      using var proc=Process.GetProcessById(pid.Value);
      Note(new{variant,pass,denied,backend=runner.LastExecutionBackend,runner.LastExecutionUsedCpuFallback,
           ms=sw.ElapsedMilliseconds,replyChars=reply.Length,proc.PeakWorkingSet64,proc.PrivateMemorySize64});
    }
    var interrupted=false;
    void Cancel()=>track.Cancel();
    runner.TranslationRequestSent+=Cancel;
    try{await runner.RunPlainAsync("",modelPath,PlainHyLyricsProtocol.BuildPrompt("A longer passage for a cancelled request.","zh"),root.FullName,track.Token,model.Sha256);}
    catch(OperationCanceledException)when(track.IsCancellationRequested){interrupted=true;}
    finally{runner.TranslationRequestSent-=Cancel;}
    if(!interrupted) throw new InvalidDataException("Cancellation did not finish");
    await runner.DrainCleanupAsync(token);
    using(var editable=File.Open(modelPath,FileMode.Open,FileAccess.Write,FileShare.None)) {}
    Note(new{variant,interrupted,stopped=runner.ActiveProcessId is null,unlocked=true});
    if(runner.ActiveProcessId is not null)throw new InvalidDataException("Child still active");
 }
 catch(TimeoutException){Note(new{variant,timedOut=true,snapshot=CpuInferenceMemoryPolicy.ReadWindowsSnapshot()});}
 catch(InferenceResourcesUnavailableException){Note(new{variant,resourceDenied=true,snapshot=CpuInferenceMemoryPolicy.ReadWindowsSnapshot()});}
 finally{await runner.DrainCleanupAsync(token);}
}
var outcome=File.ReadAllText("observation.json");
if(outcome.Contains("timedOut"))return 3;
return 0;
