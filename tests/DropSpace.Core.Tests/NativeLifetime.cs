using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Dlc;
using DropSpace.Infrastructure.Dlc;
using DropSpace.Infrastructure.Lyrics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DropSpace.Core.Tests;

// Standalone validation branch only. Exercise the shipping launchers without
// loading a model, installing a package or touching any user's app data.
[TestClass]
public sealed class NativeLifetime
{
    private const string Id="demo.lifecycle", Version="1.0.0";
    private static readonly TimeSpan Deadline=TimeSpan.FromSeconds(6);
    private static readonly JsonElement Empty=JsonSerializer.SerializeToElement(new{});
    private static string Executable=>Path.ChangeExtension(typeof(NativeLifetime).Assembly.Location,OperatingSystem.IsWindows()?".exe":null);
    private static string Here=>Path.GetFullPath(Environment.CurrentDirectory);
    private static async Task Until(Func<bool> ready)
    {
        using var cts=new CancellationTokenSource(Deadline);
        while(!ready()) await Task.Delay(10,cts.Token);
    }
    public static async Task<int> Main(string[] args)
    {
        if(args.FirstOrDefault()=="--helper")
        {
            using var lease=File.Open("lease",FileMode.Create,FileAccess.Write,FileShare.None);
            File.WriteAllText("child",Environment.ProcessId.ToString());
            await Task.Delay(16000);
            return 0;
        }
        if(args.FirstOrDefault()=="--inference")
        {
            if(!OperatingSystem.IsWindows()) return 20;
            if(!QueryInformationJobObject(0,9,out var info,(uint)Marshal.SizeOf<Limits>(),0))return 21;
            Console.WriteLine(JsonSerializer.Serialize(new{Arguments=args,Cwd=Here,info.Flags,info.MaxProcesses,
                Memory=(long)info.Memory,JobMemory=(long)info.JobMemory, Line=Console.ReadLine(), Marker=Environment.GetEnvironmentVariable("DS_LIFETIME")}));
            await Task.Delay(12000);
            return 0;
        }
        if(args.FirstOrDefault()!="--module-session")return 12;
        Console.OutputEncoding=new UTF8Encoding(false);
        using var helper=Process.Start(new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,ArgumentList={"--helper"}})!;
        await Until(()=>File.Exists("child"));
        File.WriteAllText("root",Environment.ProcessId.ToString());
        while(await Console.In.ReadLineAsync() is { } line)
        {
            var message=JsonSerializer.Deserialize<ModuleEnvelope>(line)!;
            if(message.Method=="hello")
            {
                var capabilities=message.Payload.GetProperty("capabilities");
                if(capabilities.GetArrayLength()!=1||capabilities[0].GetProperty("Version").GetInt32()!=1)return 22;
            }
            if(message.Method=="partial")
            {
                Console.Write("{");
                Console.Out.Flush();
                File.WriteAllText("entered","1");
                await Task.Delay(14000);
                return 13;
            }
            object payload=message.Method=="hello"
                ? new{moduleId=Id,moduleVersion=Version,protocol=1,dataVersion=1}
                : new{cwd=Here,child=helper.Id,text="握手 🌍"};
            var response=new ModuleReply(JsonSerializer.SerializeToElement(payload));
            var result=new ModuleEnvelope(1,args[1],message.Id,"result",JsonSerializer.SerializeToElement(response));
            Console.WriteLine(JsonSerializer.Serialize(result));
            if(message.Method is "stop" or "crash")return message.Method=="stop"?0:17;
        }
        return 11;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Limits
    {
        public long Time1,Time2;
        public uint Flags;
        public nuint MinWorkingSet,MaxWorkingSet;
        public uint MaxProcesses;
        public nuint Affinity;
        public uint Priority,Scheduling;
        public ulong R,W,O,Rb,Wb,Ob;
        public nuint Memory,JobMemory,Peak,JobPeak;
    }
    [DllImport("kernel32.dll", SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(nint job,int kind,out Limits info,uint length,nint actual);
    [TestMethod]
    public async Task AStoppedWorkerReleasesTheWholeTreeAndTheInferenceJobKeepsItsLimits()
    {
        Assert.IsTrue(File.Exists(Executable),"No standalone test worker at "+Executable);
        if(!OperatingSystem.IsWindows())
        {
            // Exercise the helper locally before requesting Windows. This never
            // counts as evidence for the native job behavior.
            var scratch=Directory.CreateTempSubdirectory("self-");
            try
            {
                using var local=Process.Start(new ProcessStartInfo(Executable){UseShellExecute=false,
                    WorkingDirectory=scratch.FullName,ArgumentList={"--helper"}})!;
                try{await Until(()=>File.Exists(Path.Combine(scratch.FullName,"child")));}
                finally{local.Kill();await local.WaitForExitAsync();}
            }
            finally{scratch.Delete(true);}
            return;
        }
        foreach(var mode in new[]{"graceful","crash","partial"})
        {
            var scratch=Directory.CreateTempSubdirectory("模块 夹具 ");
            try
            {
                var manifest=new ModuleManifest{Id=Id,Version=Version,Name=new("name"),EntryPoint=Path.GetFileName(Executable),
                    RequiredCapabilities=[new("ui.settings",1)],OptionalCapabilities=[new("ui.settings",2,"omit")]};
                await using var worker=await ModuleWorkerClient.StartAsync(Executable,scratch.FullName,manifest,default);
                using var root=Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(scratch.FullName,"root"))));
                using var child=Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(scratch.FullName,"child"))));
                var lease=Path.Combine(scratch.FullName,"lease");
                _=root.Handle;_=child.Handle;
                Assert.IsFalse(root.HasExited||child.HasExited,mode);
                Assert.ThrowsExactly<IOException>(()=>File.OpenRead(lease).Dispose());
                var exit=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                worker.Exited+=(_,_)=>exit.TrySetResult();
                var reply=await worker.RequestAsync("ping",Empty,default);
                Assert.AreEqual(scratch.FullName,reply.Result.GetProperty("cwd").GetString());
                Assert.AreEqual(child.Id,reply.Result.GetProperty("child").GetInt32());
                Assert.AreEqual("握手 🌍",reply.Result.GetProperty("text").GetString());
                Task<ModuleReply>? pending=null;
                if(mode=="crash")
                {
                    await worker.RequestAsync("crash",Empty,default);
                    await exit.Task.WaitAsync(Deadline);
                    await child.WaitForExitAsync().WaitAsync(Deadline);
                    Assert.IsFalse(worker.IsAlive);
                }
                else if(mode=="partial")
                {
                    pending=worker.RequestAsync("partial",Empty,default);
                    await Until(()=>File.Exists(Path.Combine(scratch.FullName,"entered")));
                }
                var a=worker.StopAsync();var b=worker.StopAsync();
                var success=await a.WaitAsync(Deadline)&&await b.WaitAsync(Deadline);
                const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                var job=typeof(ModuleWorkerClient).GetField("_job",flags)!.GetValue(worker)!;
                var retained=(System.Collections.ICollection)typeof(ModuleProcessJob).GetField("_members",flags)!.GetValue(job)!;
                Console.WriteLine($"{mode}: success={success} child={child.HasExited} root={root.HasExited} retained={retained.Count}");
                Assert.IsTrue(success,mode);
                if(pending!=null)await Assert.ThrowsAsync<OperationCanceledException>(async()=>await pending);
                Assert.IsTrue(root.HasExited&&child.HasExited,mode);
                using var released=File.Open(lease,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                Assert.IsFalse(worker.IsAlive);
            }
            finally{scratch.Delete(true);}
        }
        await CheckInferenceLimits();
    }
    [SupportedOSPlatform("windows")]
    private static async Task CheckInferenceLimits()
    {
        foreach(var keep in new[]{true,false})
        {
            var size=keep?WindowsInferenceProcess.MaximumMemoryBytes:WindowsInferenceProcess.Hy7BMaximumMemoryBytes;
            var start=new ProcessStartInfo(Executable){WorkingDirectory=Path.GetTempPath(),UseShellExecute=false};
            start.Environment["DS_LIFETIME"]="job 验证";
            var expected=new[]{"--inference","","C:\\模型 文件\\","含 \"引号\" 的参数","D:\\\\end\\","plain"};
            foreach(string value in expected) start.ArgumentList.Add(value);
            using var runner=WindowsInferenceProcess.Start(start,size,retainStandardInput:keep);
            if(keep)await runner.StandardInput!.WriteLineAsync("request");
            var output=await runner.StandardOutput.ReadLineAsync().WaitAsync(Deadline);
            Assert.IsNotNull(output);
            using var doc=JsonDocument.Parse(output);
            var r=doc.RootElement;
            CollectionAssert.AreEqual(expected,r.GetProperty("Arguments").Deserialize<string[]>()!);
            Assert.AreEqual(Path.GetDirectoryName(Executable),r.GetProperty("Cwd").GetString());
            Assert.AreEqual(1,r.GetProperty("MaxProcesses").GetInt32());
            Assert.AreEqual(0x2308,r.GetProperty("Flags").GetInt32());
            Assert.AreEqual(size,r.GetProperty("Memory").GetInt64());
            Assert.AreEqual(size,r.GetProperty("JobMemory").GetInt64());
            Assert.AreEqual(keep?"request":null,r.GetProperty("Line").GetString());
            Assert.AreEqual("job 验证",r.GetProperty("Marker").GetString());
            await runner.TerminateAndWaitForExitAsync().WaitAsync(Deadline);
            Assert.IsTrue(runner.Process.HasExited);
        }
    }
}
