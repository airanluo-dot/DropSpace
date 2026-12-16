using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.IO.Compression;
using System.Diagnostics.Tracing;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Infrastructure.Lyrics;
using DropSpace.Infrastructure.Downloads;

if(!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
    Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true" || args.Length!=2) return 1;
if (args[0] == "service") return await LocalProfile.Exercise(args[1]);
if (args[0] == "large")
{
 using var total=new CancellationTokenSource(TimeSpan.FromMinutes(36));
 var home=Path.GetFullPath(args[1]);
 if(!home.StartsWith(Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")!),StringComparison.OrdinalIgnoreCase)
     ||Directory.EnumerateFileSystemEntries(home).Any())return 6;
 using var manager=new AiModelPackageService(home);
 using var delivery=new Transfers();
 var id=AiLyricsModelCatalog.ExperimentalLargePlain.Id;
 var watch=Stopwatch.StartNew();
 var cancelled=false;
 using(var interrupted=new CancellationTokenSource())
 {
  try{await manager.DownloadAsync(id,true,new Callback(ratio=>{if(ratio>0.268&&ratio<0.32)interrupted.Cancel();}),interrupted.Token);}
  catch(OperationCanceledException)when(interrupted.IsCancellationRequested){cancelled=true;}
 }
 var checkpoint=await manager.InspectAsync(id,total.Token);
 if(!cancelled||!checkpoint.HasArtifacts||checkpoint.IsInstalled)throw new InvalidOperationException("Wrong cancellation state");
 var firstBefore=delivery.FirstPart;
 var authorized=await manager.DownloadAsync(id,true,null,total.Token);
 if(firstBefore==0||firstBefore!=delivery.FirstPart)throw new InvalidOperationException("Repeated completed model part");
 var final=await manager.InspectAsync(id,total.Token);
 if(!final.IsInstalled || final.InstalledBytes!=AiLyricsModelCatalog.ExperimentalLargePlain.Bytes)throw new InvalidDataException();
 var unreachable=new BlockNetwork();
 using var after=new AiModelPackageService(home,unreachable,AiLyricsModelCatalog.Find);
 if(await after.DownloadAsync(id,true,null,total.Token)!=authorized||unreachable.Calls!=0)throw new InvalidDataException();
 File.WriteAllText("receipts/large.json",JsonSerializer.Serialize(new{cancelled,firstBefore,delivery.FirstPart,verified=final.IsInstalled,bytes=final.InstalledBytes,elapsedMs=watch.ElapsedMilliseconds,restartCalls=unreachable.Calls}));
 return 0;
}
var run=Directory.CreateTempSubdirectory("DropSpace-components-");
var root=run.FullName;
var receipt=Path.Combine(Environment.CurrentDirectory,"receipts","components.json");
var checks=new List<string>();
var outcomes=new List<object>();
void Log() => File.WriteAllText(receipt,JsonSerializer.Serialize(new {checks,outcomes},new JsonSerializerOptions{ WriteIndented=true }));
void Test(bool ok,string name){
 if(!ok) throw new InvalidDataException(name);
 checks.Add(name);
 Console.WriteLine("PASS "+name); Log();
}
async Task ExpectCancel(Func<CancellationToken,IProgress<double>,Task> action,string name){
 using var cancel=new CancellationTokenSource(TimeSpan.FromMinutes(8));
 var signalled=false;
 var reporter=new Callback(x=>{if(!signalled&&x>0.04&&x<.95){signalled=true;cancel.Cancel();}});
 var ok=false;
 try {await action(cancel.Token,reporter);}
 catch(OperationCanceledException)when(cancel.IsCancellationRequested){ok=true;}
 Test(signalled&&ok,name);
}
using var time=new CancellationTokenSource(TimeSpan.FromMinutes(24));
var token=time.Token;
var models=Directory.CreateDirectory(Path.Combine(root,"Models")).FullName;
var runtime=Directory.CreateDirectory(Path.Combine(root,"Runtime")).FullName;
var small=AiLyricsModelCatalog.ExperimentalPlain;
var large=AiLyricsModelCatalog.ExperimentalLargePlain;
var keep=Path.Combine(models,large.Sha256+".partial");
File.WriteAllText(keep,"Unrelated partial");
var extra=Path.Combine(runtime,"unrelated");
File.WriteAllText(extra,"Other component");
using var store=new AiModelPackageService(models);
using var network=new HttpRangeDownloader();
const string cudaHash="45b11efea48bc5fadd631b7934c74c981e10dc2c0e4a00d511eca79840b70ba2";
const string oldHash="da8742d806541edf452061eec408f645be704445952a93895bc8e9d6a200215a";
var oldFolder=Directory.CreateDirectory(Path.Combine(runtime,CudaLyricsRuntimePackage.PackageId,oldHash)).FullName;
var oldFile=Path.Combine(args[0],"previous.zip");
using(var stream=File.OpenRead(oldFile)){
 Test(Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,token))=="79e8deb4f8c35e7c9c94da0efa0752826bafe510fcb1e54da23062f2d6f40a0b","Historical CUDA archive hash");
 using var zip=new ZipArchive(stream);
 foreach(var member in new[]{"plain-lyrics-worker-cuda.exe","cublas64_13.dll","cublasLt64_13.dll","LICENSE-llama.cpp","LICENSE-CUDA.txt"})
  zip.GetEntry(member)!.ExtractToFile(Path.Combine(oldFolder,member));
}
var manifestPath=Path.Combine(args[1],"cuda-runtime-manifest.json");
Test(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(manifestPath)))==cudaHash,"Reviewed independent CUDA v2");
Stream? Open(string key)=>key switch {
   CudaLyricsRuntimePackage.ManifestResourceName => File.OpenRead(manifestPath),
   CudaLyricsRuntimePackage.DownloadResourceName => File.OpenRead(Path.Combine(args[1],"cuda-runtime-download.json")), _=>null};
var next=new CudaLyricsRuntimePackage(Open,runtime,network);
using var audit=new Transfers();
async Task InspectCudaWorker(LyricsComponentLease lease)
{
 var info=new ProcessStartInfo(lease.ExecutablePath){UseShellExecute=false,RedirectStandardError=true,RedirectStandardOutput=true,CreateNoWindow=true};
 info.ArgumentList.Add("--version");
 using var child=Process.Start(info) ?? throw new InvalidOperationException();
 var stdout=child.StandardOutput.ReadToEndAsync(token);
 var stderr=child.StandardError.ReadToEndAsync(token);
 await child.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(25));
 await Task.WhenAll(stdout,stderr);
 Test(child.ExitCode==0,"Native --version exits normally for "+lease.ComponentId);
 using var frame=JsonDocument.Parse(await stdout);
 var v=frame.RootElement;
 Test(v.GetProperty("backend").GetString()=="cuda" && v.GetProperty("protocol").GetInt32()==PersistentPlainLyricsRunner.ProtocolVersion &&
 v.GetProperty("componentId").GetString()==lease.ComponentId && v.GetProperty("profile").GetString()==PersistentPlainLyricsRunner.ResidentProfileId,
 "Version handshake "+lease.ComponentId);
}
var pre=await next.InspectAsync(token);
Test(!pre.IsInstalled&&pre.UpdateDownloadBytes==116502658&&next.DownloadBytes==540846864,"Only the worker is expected on a valid v1 installation");
using(var previous=await next.OpenWorkerLeaseAsync(AiLyricsModelCatalog.PreviousPlain.Sha256,token)){
 await InspectCudaWorker(previous);
 Test(previous.ComponentId==CudaLyricsRuntimePackage.PackageId&&previous.ExecutablePath.StartsWith(oldFolder),"Previous Q8 weights can use an existing v1 worker");
}
Test(!next.HasCompatibleFiles(small.Sha256),"New Q8 weights cannot be sent to the retired worker");
foreach(var what in new[]{"CUDA","Model"}){
 var rejected=false;
 try {
  if(what=="CUDA")await next.DownloadAsync(false,null,token);
  else await store.DownloadAsync(small.Id,false,null,token);
 }catch(InvalidOperationException){rejected=true;}
 Test(rejected,"Consent required "+what);
}
var bad=new List<string>();
try {
 await ExpectCancel((ct,r)=>next.DownloadAsync(true,r,ct),"Cancel an in-progress CUDA worker download");
 var interrupted=await next.InspectAsync(token);
 Test(!interrupted.IsInstalled && interrupted.HasArtifacts && next.HasCompatibleFiles(AiLyricsModelCatalog.PreviousLargePlain.Sha256),"Cancellation retains old working installation");
 var clock=Stopwatch.StartNew();
 await next.DownloadAsync(true,null,token);
 outcomes.Add(new {type="worker",ms=clock.ElapsedMilliseconds,bytes=next.InstalledBytes,requests=audit.Worker,libraries=audit.Libraries});
 Test(audit.Worker>0 && audit.Libraries==0 && audit.Full==0, "Upgrade traffic was worker only");
 Test(next.HasInstalledFiles && (await next.InspectAsync(token)).IsInstalled,"CUDA inventory complete");
 var worker=await next.EnsureWorkerAsync(token);
 var stamp=File.GetLastWriteTimeUtc(worker);
 using(var lease=await next.OpenWorkerLeaseAsync(token)){
  await InspectCudaWorker(lease);
  Test(lease.ExecutablePath==worker&&File.GetLastWriteTimeUtc(worker)==stamp,"Reopen installed CUDA with all libraries verified");
  var denied=false;
  try{using var replacement=File.Open(lease.ExecutablePath,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);}catch(IOException){denied=true;}
  Test(denied,"Worker locked under lease");
 }
 var library=Path.Combine(Path.GetDirectoryName(worker)!,"cublas64_13.dll");
 using(var body=new FileStream(library,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){
    var value=body.ReadByte();body.Position=0;body.WriteByte((byte)(value^1));
 }
 var invalid=false;
 try{using var lease=await next.OpenWorkerLeaseAsync(token);}
 catch(Exception e)when(e is InvalidDataException or IOException){invalid=true;}
 Test(invalid && !(await next.InspectAsync(token)).IsInstalled,"A modified dependency cannot activate and can be repaired");
 var calls=audit.Worker;
 await next.DownloadAsync(true,null,token);
 Test(next.HasInstalledFiles && audit.Worker==calls && audit.Libraries==0 && File.GetLastWriteTimeUtc(worker)==stamp,
     "Local validated v1 libraries repair a v2 dependency without any network or worker replacement");
 await next.RemoveAsync(token);
 Test(!next.HasInstalledFiles && !(await next.InspectAsync(token)).HasArtifacts && File.Exists(keep)&&File.Exists(extra),"Remove only CUDA-owned files");
 clock.Restart();
 await next.DownloadAsync(true,null,token);
 Test(audit.Worker>calls && audit.Libraries>0 && audit.Full==0 && (await next.EnsureWorkerAsync(token))==worker, "Cold install uses both split archives and verifies all DLLs");
 outcomes.Add(new {type="cold",ms=clock.ElapsedMilliseconds,requests=audit.Worker,libraries=audit.Libraries});
}catch(Exception ex) {bad.Add("CUDA "+ex.GetType().Name);Console.WriteLine("CUDA stage "+ex.GetType().Name+" "+ex.StackTrace);}
try {
 await ExpectCancel((ct,r)=>store.DownloadAsync(small.Id,true,r,ct),"Cancel an in-progress model download");
 var partial=await store.InspectAsync(small.Id,token);
 Test(!partial.IsInstalled&&partial.HasArtifacts,"No partial model published");
 var timeModel=Stopwatch.StartNew();
 var ready=await store.DownloadAsync(small.Id,true,null,token);
 outcomes.Add(new{type="small",ms=timeModel.ElapsedMilliseconds,bytes=new FileInfo(ready).Length});
 Test(new FileInfo(ready).Length==small.Bytes&&(await store.InspectAsync(small.Id,token)).IsInstalled,"Recover model with full digest");
 var embedded = new Dictionary<string, byte[]>();
 using(var zip=ZipFile.OpenRead(Path.Combine(args[1],"DropSpace-x64.msix")))
 using(var app=zip.GetEntry("DropSpace.dll")!.Open())
 using(var managed=new MemoryStream())
 {
  app.CopyTo(managed);
  managed.Position=0;
  using var pe=new PEReader(managed);
  var metadata=pe.GetMetadataReader();
  var segment=pe.GetSectionData(pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress);
  foreach(var h in metadata.ManifestResources){
   var item=metadata.GetManifestResource(h);
   var key=metadata.GetString(item.Name);
   if(!key.StartsWith("DropSpace.AiLyricsRuntime.",StringComparison.Ordinal)||!item.Implementation.IsNil)continue;
   var pos=checked((int)item.Offset);
   int count=segment.GetReader(pos,4).ReadInt32();
   embedded.Add(key,segment.GetContent(pos+4,count).ToArray());
  }
 }
 Test(embedded.Count==8 && Convert.ToHexStringLower(SHA256.HashData(embedded[AiLyricsRuntimePackage.ManifestResourceName]))==
  "0f16729e8fb45f917d4b7f22c591b6e2943bde4d464351ba9f67431d8836b51b","Restored the eight reviewed private resources from this exact MSIX");
 var cpu=new AiLyricsRuntimePackage(key=>new MemoryStream(embedded[key],false),Path.Combine(root,"cpu"),true);
 using(var runner=new PersistentPlainLyricsRunner(cpu,next,new AiLyricsRuntimeOptions{GpuEnabled=true,Backend=DropSpace.Core.Models.LyricsGpuBackend.Cuda}))
 {
   var text=await runner.RunPlainAsync("",ready,PlainHyLyricsProtocol.BuildPrompt("The last train leaves at sunrise.","zh"),root,token,small.Sha256);
   Test(PlainHyLyricsProtocol.IsCompleteLine(text)&&runner.LastExecutionBackend=="cpu"&&runner.LastExecutionUsedCpuFallback&&runner.LastFailure?.AttemptedBackend=="cuda",
      "Forced CUDA absence reaches an authenticated CPU fallback on the same model");
   outcomes.Add(new{type="cuda-admission",attempt=runner.LastFailure?.AttemptedBackend,reason=runner.LastFailure?.Reason,exit=runner.LastFailure?.ExitCode,actual=runner.LastExecutionBackend,chars=text.Length});
   await runner.DrainCleanupAsync(token);
   Test(runner.ActiveProcessId==null,"Native fallback worker drained");
 }
 await next.RemoveAsync(token);
 var networkDisabled=new BlockNetwork();
 using var offline=new AiModelPackageService(models,networkDisabled,AiLyricsModelCatalog.Find);
 var when=File.GetLastWriteTimeUtc(ready);
 Test(await offline.DownloadAsync(small.Id,true,null,token)==ready&&networkDisabled.Calls==0&&File.GetLastWriteTimeUtc(ready)==when,"Verified model survives offline restart without another network request");
 using(var file=new FileStream(ready,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){
   var value=file.ReadByte();file.Position=0;file.WriteByte((byte)(value^1));
 }
 File.SetLastWriteTimeUtc(ready,when);
 Test(await offline.GetInstalledPathAsync(small.Id,token)==null,"Reject modified model with unchanged length and write time");
 await offline.DeleteAsync(small.Id,token);
 Test(!store.HasArtifacts(small.Id)&&File.Exists(keep)&&File.Exists(extra),"Delete only selected package");
}catch(Exception ex){bad.Add("Model "+ex.GetType().Name);Console.WriteLine("Model stage "+ex.GetType().Name);}
Log();
return bad.Count>0?2:0;
sealed class Callback(Action<double> callback):IProgress<double>{public void Report(double value)=>callback(value);}
sealed class BlockNetwork:HttpMessageHandler{
 public int Calls;
 protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token){
    Calls++;throw new IOException("Offline fixture");
 }
}

sealed class Transfers:EventListener{
 public int Worker,Libraries,Full,FirstPart;
 protected override void OnEventSourceCreated(EventSource source){
   if(source.Name=="System.Net.Http")EnableEvents(source,EventLevel.Informational);
 }
 protected override void OnEventWritten(EventWrittenEventArgs e){
   if(e.EventName!="RequestStart"||e.Payload==null||e.Payload.Count<4||e.Payload[1]?.ToString()!="github.com")return;
   var path=e.Payload[3]?.ToString()?.Split('?')[0]??"";
   if(path.Contains("Hy-MT3-7B-Q8_0.gguf.part001"))Interlocked.Increment(ref FirstPart);
   if(path.Contains("DropSpace-CUDA-Worker-"))Interlocked.Increment(ref Worker);
   else if(path.Contains("DropSpace-cuBLAS13-"))Interlocked.Increment(ref Libraries);
   else if(path.Contains("DropSpace-CUDA-llama-"))Interlocked.Increment(ref Full);
 }
}
