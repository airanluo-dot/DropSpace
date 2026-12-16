using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Infrastructure.Lyrics;
using DropSpace.Infrastructure.Downloads;

if(!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
    Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true" || args.Length!=2) return 1;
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
const string cudaHash="da8742d806541edf452061eec408f645be704445952a93895bc8e9d6a200215a";
CudaLyricsRuntimePackage Package(string path,string tag,string commit){
  var file=Path.Combine(path,"cuda-runtime-manifest.json");
  Test(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)))==cudaHash,"Bound CUDA component "+tag);
  string? Resource(string key)=>key switch {
   CudaLyricsRuntimePackage.ManifestResourceName => file,
   CudaLyricsRuntimePackage.DownloadResourceName => Path.Combine(path,"cuda-runtime-download.json"), _=>null};
  return new(key=>Resource(key) is {} f?File.OpenRead(f):null,runtime,network,tag,commit);
}
var first=Package(args[0],"v1.4.0-beta.4","64ce7e9a9c6990bfa1c2353b777b091c60089030");
var next=Package(args[1],"v1.4.0-beta.5",Environment.GetEnvironmentVariable("CANDIDATE_SHA")!);
Test(first.DownloadBytes==540873572 && first.DownloadBytes==next.DownloadBytes, "Both host descriptors identify the same CUDA payload");
foreach(var what in new[]{"CUDA","Model"}){
 var rejected=false;
 try {
  if(what=="CUDA")await first.DownloadAsync(false,null,token);
  else await store.DownloadAsync(small.Id,false,null,token);
 }catch(InvalidOperationException){rejected=true;}
 Test(rejected,"Consent required "+what);
}
var bad=new List<string>();
try {
 await ExpectCancel((ct,r)=>first.DownloadAsync(true,r,ct),"Cancel an in-progress CUDA download");
 var interrupted=await first.InspectAsync(token);
 Test(!interrupted.IsInstalled&&interrupted.HasArtifacts,"CUDA partial invisible to activation");
 var clock=Stopwatch.StartNew();
 await first.DownloadAsync(true,null,token);
 outcomes.Add(new {type="cuda",ms=clock.ElapsedMilliseconds,bytes=first.InstalledBytes});
 Test(first.HasInstalledFiles && next.HasInstalledFiles && (await next.InspectAsync(token)).IsInstalled,"CUDA complete across versions");
 var worker=await first.EnsureWorkerAsync(token);
 var stamp=File.GetLastWriteTimeUtc(worker);
 using(var lease=await next.OpenWorkerLeaseAsync(token)){
  Test(lease.ExecutablePath==worker&&File.GetLastWriteTimeUtc(worker)==stamp,"Reopen installed CUDA and verify all libraries with no second download");
 }
 // Test-only disposable copy. Neither the launcher nor a GPU is invoked.
 var library=Path.Combine(Path.GetDirectoryName(worker)!,"cublas64_13.dll");
 using(var file=new FileStream(library,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){
    var value=file.ReadByte();file.Position=0;file.WriteByte((byte)(value^1));
 }
 var invalid=false;
 try{using var lease=await next.OpenWorkerLeaseAsync(token);}
 catch(Exception e)when(e is FileNotFoundException or InvalidDataException or IOException){invalid=true;}
 Test(invalid,"A modified CUDA dependency is rejected before use");
 await next.RemoveAsync(token);
 Test(!next.HasInstalledFiles&&File.Exists(keep)&&File.Exists(extra),"Remove CUDA without disturbing other files");
}catch(Exception ex) {bad.Add("CUDA "+ex.GetType().Name);Console.WriteLine("CUDA stage "+ex.GetType().Name);}
try {
 await ExpectCancel((ct,r)=>store.DownloadAsync(small.Id,true,r,ct),"Cancel an in-progress model download");
 var partial=await store.InspectAsync(small.Id,token);
 Test(!partial.IsInstalled&&partial.HasArtifacts,"No partial model published");
 var timeModel=Stopwatch.StartNew();
 var ready=await store.DownloadAsync(small.Id,true,null,token);
 outcomes.Add(new{type="small",ms=timeModel.ElapsedMilliseconds,bytes=new FileInfo(ready).Length});
 Test(new FileInfo(ready).Length==small.Bytes&&(await store.InspectAsync(small.Id,token)).IsInstalled,"Recover model with full digest");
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
