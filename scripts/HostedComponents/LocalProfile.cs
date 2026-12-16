using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using DropSpace.Infrastructure.Lyrics;
using DropSpace.Infrastructure.Storage;

internal static class LocalProfile
{
    public static async Task<int> Exercise(string root)
    {
        if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")!),StringComparison.OrdinalIgnoreCase)) return 11;
        using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(9));
        var token=stop.Token;
        var paths=new AppStoragePaths(root);
        var profiles=new TranslationProfileStore(paths);
        using var peer=new TcpListener(IPAddress.Loopback,0);
        peer.Start();
        var id=Guid.NewGuid();
        var profile=new TranslationConnection(id,LyricsTranslationSource.LocalService,"Native Release","custom",
            "http://127.0.0.1:"+((IPEndPoint)peer.LocalEndpoint).Port+"/v1","release-test"){Concurrency=2,ContextLines=1,BatchSize=3,TimeoutSeconds=10};
        var testValue=Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        await profiles.SaveAsync(new TranslationAccess(profile,testValue),token);
        var calls=0;
        var live=0;
        var max=0;
        var ok=0;
        var errors=0;
        var wrong=0;
        var echoed=false;
        async Task Handle(TcpClient socket){
            var active=Interlocked.Increment(ref live);
            Interlocked.CompareExchange(ref max,active,active-1);
            var call=Interlocked.Increment(ref calls);
            try{
                using var stream=socket.GetStream();
                using var input=new StreamReader(stream,Encoding.UTF8,false,4096,true);
                var request=await input.ReadLineAsync(token);
                var length=0; bool authorized=false;
                while(await input.ReadLineAsync(token) is {Length:>0} field){
                    if(field.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase))length=int.Parse(field.Split(':')[1]);
                    if(field.Equals("Authorization: Bearer "+testValue,StringComparison.Ordinal))authorized=true;
                }
                if(!authorized||request is null||!request.StartsWith("POST /v1/chat/completions ")||length>250000||length<1){
                    Interlocked.Increment(ref wrong);return;
                }
                var chars=new char[length];
                if(await input.ReadBlockAsync(chars.AsMemory(),token)!=length)return;
                using var root=JsonDocument.Parse(new string(chars));
                if(root.RootElement.GetProperty("model").GetString()!="release-test")throw new InvalidDataException();
                var prompt=root.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
                using var rows=JsonDocument.Parse(prompt);
                var translated=rows.RootElement.EnumerateArray().Reverse().Select(item=>new{
                    id=item.GetProperty("id").GetInt32(),
                    text=item.GetProperty("text").GetString() switch{
                      "The station swallowed my last goodbye."=>"最后一声道别淹没在车站。",
                      "I never said she stole the ring."=>"我从没说她偷了戒指。",
                      "You lent him my guitar without asking me."=>"你没问我就把我的吉他借给了他。",
                      "Call it even, call it quits."=>"就算扯平了，到此为止。",
                      "Leave the hall light off for once."=>"这一次别开走廊的灯。",
                      _=>"这是回环测试的另一首歌。"
                    }
                }).ToArray();
                var content=JsonSerializer.Serialize(new{translations=translated});
                var body=JsonSerializer.SerializeToUtf8Bytes(new{choices=new[]{new{message=new{content},finish_reason="stop"}},usage=new{prompt_tokens=30,completion_tokens=22,total_tokens=52}});
                await Task.Delay(call%2==0?90:420,token);
                var headers=Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers,token);await stream.WriteAsync(body,token);
                Interlocked.Increment(ref ok);
            }
            catch(IOException){}
            catch(OperationCanceledException)when(token.IsCancellationRequested){}
            catch{Interlocked.Increment(ref errors);}
            finally{socket.Dispose();Interlocked.Decrement(ref live);}
        }
        var requests=new List<Task>();
        try{
            File.WriteAllText(Path.Combine(root,"ready-profile.txt"),id.ToString());
            while(!File.Exists(Path.Combine(root,"finish-service.txt")) && !token.IsCancellationRequested){
                while(peer.Pending())requests.Add(Handle(await peer.AcceptTcpClientAsync(token)));
                await Task.Delay(12,token);
            }
            await Task.WhenAll(requests);
            foreach(var folder in new[]{paths.Data, paths.Logs,paths.Lyrics,root}){
                if(!Directory.Exists(folder))continue;
                foreach(var path in Directory.EnumerateFiles(folder,"*",folder==root?SearchOption.TopDirectoryOnly:SearchOption.AllDirectories))
                    if(new FileInfo(path).Length<16*1024*1024 && File.ReadAllText(path).Contains(testValue,StringComparison.Ordinal))echoed=true;
            }
            foreach(var file in Directory.EnumerateFiles(root,"trace.jsonl",SearchOption.AllDirectories))
                if(File.ReadAllText(file).Contains(testValue,StringComparison.Ordinal))echoed=true;
        }
        finally{await profiles.DeleteAsync(id,default);}
        File.WriteAllText("receipts/external.json",JsonSerializer.Serialize(new{calls,ok,wrong,errors,max,echoed,deleted=(await profiles.ListAsync(LyricsTranslationSource.LocalService,default)).Count==0}));
        return calls==2 && ok==calls && max==2 && wrong==0 && errors==0 && !echoed?0:5;
    }
}
