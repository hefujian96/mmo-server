using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Mmo.Core.Diagnostics;
using Mmo.Server.Gateway.Rpc;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Redis;
using Mmo.Shared.Rpc;

internal static class Program
{
    [System.Runtime.InteropServices.DllImport("winmm.dll",EntryPoint="timeBeginPeriod")]
    static extern uint TimerResolution(uint period);
    [System.Runtime.InteropServices.DllImport("winmm.dll",EntryPoint="timeEndPeriod")]
    static extern uint RestoreTimer(uint period);
    static volatile Window down, up;
    static readonly List<Socket> clients = new();
    static int protocolErrors;

    static void Record(long pid, uint msg, ReadOnlySpan<byte> body)
    {
        if (body.Length < 4 || down == null) { Interlocked.Increment(ref protocolErrors); return; }
        down.Observe(BinaryPrimitives.ReadInt32LittleEndian(body),pid,msg,body.Length,Stopwatch.GetTimestamp());
    }

    static async Task Drain(Socket socket, int pid)
    {
        byte[] buffer = new byte[4096];
        int offset = 0;
        try
        {
            while (true)
            {
                int n = await socket.ReceiveAsync(buffer.AsMemory(offset),SocketFlags.None);
                if (n == 0) break;
                offset += n;
                int pos=0;
                while (offset-pos >= FrameHeader.Size)
                {
                    if (!FrameHeader.TryRead(buffer.AsSpan(pos),out var header) || header.Length > buffer.Length)
                        throw new InvalidDataException("unexpected frame");
                    if (offset-pos < header.Length) break;
                    Record(pid,header.MsgId,buffer.AsSpan(pos+FrameHeader.Size,header.PayloadLength));
                    pos += (int)header.Length;
                }
                if (pos>0) Buffer.BlockCopy(buffer,pos,buffer,0,offset-pos);
                offset -= pos;
            }
        }
        catch (Exception) { Interlocked.Increment(ref protocolErrors); }
    }

    static (double lag,int errors) SendDown(RpcClient client,Window window)
    {
        int batch=Window.Batch;
        var flights=new Queue<Task<RpcEnvelope>>();
        var lag = new int[(window.Count+batch-1)/batch];
        int errors=0;
        void Finish() { if (flights.Dequeue().GetAwaiter().GetResult().Code!=0) errors++; }
        for(int first=0;first<window.Count;first+=batch)
        {
            if (flights.Count==32) Finish();
            var items = new GatewayPushItem[Math.Min(batch,window.Count-first)];
            for(int j=0;j<items.Length;j++) items[j]=window.Item(first+j);
            lag[first/batch] = Window.Wait(window.Due(first));
            flights.Enqueue(client.CallAsync(RpcMethod.GatewayPush,new GatewayPushBatch { Items=items },
                timeoutMs:3000,idempotent:false,opId:""));
        }
        while(flights.Count>0) Finish();
        return (Window.P99(lag),errors);
    }

    static double SendUp(Window window)
    {
        var codec = new ProtobufNetCodec(MessageRegistry.CreateDefault());
        var bytes = new byte[256];
        int[] lag = new int[window.Count/window.Chunk];
        for(int i=0;i<window.Count;i++)
        {
            if(i%window.Chunk==0) lag[i/window.Chunk] = Window.Wait(window.Due(i));
            int n = codec.Encode(Msg.ReqAttack,0,Channel.Reliable,new ReqAttack { TargetWorldId=window.Id(i) },bytes);
            if(n<=0) throw new InvalidOperationException("encode");
            int sent=0;
            while(sent<n)
            {
                int written=clients[Window.Player(i)-1].Send(bytes,sent,n-sent,SocketFlags.None);
                if(written<=0) throw new IOException("socket closed");
                sent+=written;
            }
        }
        return Window.P99(lag);
    }

    // 子进程的控制消息与服务日志共用 stdout。持续排空管道，不能等到收尾才读。
    private sealed class PeerOutput
    {
        readonly System.Collections.Concurrent.BlockingCollection<string> _messages = new();
        string _lastError;
        public PeerOutput(Process peer)
        {
            peer.OutputDataReceived += (_, e) =>
            {
                string line = e.Data;
                if (line == null) { _messages.CompleteAdding(); return; }
                if (line == "READY" || line.StartsWith("PORT ") || line.StartsWith("DONE "))
                    _messages.Add(line);
                else if (line.Contains("ERR")) Volatile.Write(ref _lastError, line);
            };
            peer.BeginOutputReadLine();
        }

        public string[] Read(string name)
        {
            if (!_messages.TryTake(out var line, 120000))
                throw new IOException($"Peer did not report {name}. {Volatile.Read(ref _lastError)}");
            if (line != name && !line.StartsWith(name + " ")) throw new InvalidDataException(line);
            return line.Split(' ');
        }
    }

    public static void Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("MMO_REDIS") != "127.0.0.1:14879,abortConnect=false" || RankWriter.Enabled)
            throw new InvalidOperationException("Use scripts/test-path-capacity.ps1 with isolated Redis and ranks disabled");
        Log.MinLevel=LogLevel.Warn;
        if (OperatingSystem.IsWindows() && TimerResolution(1) == 0)
            AppDomain.CurrentDomain.ProcessExit += (_,_)=>RestoreTimer(1);
        if(args[0]=="producer") { Peer.RunScene(int.Parse(args[1])); return; }
        if(args[0]=="forwarder") { Peer.RunGateway(int.Parse(args[1])); return; }
        string mode=args[0];
        bool linked = mode == "linked";
        bool scene = mode == "scene" || linked;
        bool tcp = mode != "scene";
        if(mode is not ("scene" or "gateway" or "up" or "duplex" or "linked")) throw new ArgumentException("mode");
        int seconds=int.Parse(args[1]);
        using var sink = new GatewayPushServer(0,(pid,type,b,len,epoch)=>
        {
            if(epoch!=1) Interlocked.Increment(ref protocolErrors);
            Record(pid,type,b.AsSpan(0,len));
        });
        using var input = new RpcServer("scene",0);
        input.Register(RpcMethod.MeleeAttack,env=>
        {
            int id=checked((int)RpcCodec.Deserialize<RpcTargetReq>(env.Payload).TargetWorldId);
            if(env.SessionEpoch!=1 || env.SceneKey!=(1L<<32)) Interlocked.Increment(ref protocolErrors);
            up.Observe(id,RpcCodec.PidOf(env.OpId),0,0,Stopwatch.GetTimestamp());
            return new RpcEnvelope();
        });
        int port;
        if(!tcp) port=Peer.Loopback(sink).Port;
        else { input.Start(IPAddress.Loopback); port=input.Port; }
        var startInfo = new ProcessStartInfo(Environment.ProcessPath,$"{(tcp?"forwarder":"producer")} {port}")
            { RedirectStandardInput=true,RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true };
        using var peer=Process.Start(startInfo);
        Process producer = null;
        try
        {
            var control = new PeerOutput(peer);
            var sceneControl = control;
            RpcClient rpc=null;
            if(tcp)
            {
                var ports=control.Read("PORT");
                if(linked)
                {
                    startInfo.Arguments = $"producer {ports[1]}";
                    producer = Process.Start(startInfo);
                    sceneControl = new PeerOutput(producer);
                }
                else rpc=RpcClient.ForEndpoint("gatewayrpc","127.0.0.1",int.Parse(ports[1]));
                for(int pid=1;pid<=Window.Players;pid++)
                {
                    var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp) { NoDelay=true,SendTimeout=5000 };
                    socket.Connect(IPAddress.Loopback,int.Parse(ports[2]));
                    clients.Add(socket);
                    _=Drain(socket,pid);
                }
            }
            control.Read("READY");
            if(linked) sceneControl.Read("READY");
            Console.WriteLine($"SCOPE mode={mode} rankEnabled={RankWriter.Enabled} players={Window.Players} tcp={clients.Count} ordered={Window.Ordered}");
            var rates=new[] {mode=="up"?2000:8000}.Concat(args.Skip(2).Select(int.Parse)).ToArray();
            for(int k=0;k<rates.Length;k++)
            {
                int rate=rates[k],hold=k==0?4:seconds;
                int upload=linked||mode=="duplex"?9000:mode=="up"?rate:0;
                long start=Stopwatch.GetTimestamp()+Stopwatch.Frequency/3;
                down=mode=="up"?null:new Window(k+1,rate,hold,scene?rate/80:Window.Batch,start);
                up=upload==0?null:new Window(k+1,upload,hold,upload/1000,start);
                long end=start+Stopwatch.Frequency*hold;
                double late=0,lateUp=0;
                int errors=0;
                var cpu=peer.TotalProcessorTime;
                var producerCpu=producer?.TotalProcessorTime ?? TimeSpan.Zero;
                var driver=Process.GetCurrentProcess().TotalProcessorTime;
                if(scene)
                {
                    (producer ?? peer).StandardInput.WriteLine($"{k+1} {rate} {hold} {start}");
                    if(linked) lateUp=SendUp(up);
                }
                else
                {
                    var send=up==null?null:Task.Factory.StartNew(()=>SendUp(up),TaskCreationOptions.LongRunning);
                    if(down!=null) (late,errors)=SendDown(rpc,down);
                    if(send!=null) lateUp=send.GetAwaiter().GetResult();
                }
                var deadline=end+Stopwatch.Frequency*5;
                while(Stopwatch.GetTimestamp()<end) Thread.Sleep(2);
                while(Stopwatch.GetTimestamp()<deadline && ((down!=null&&down.Received<down.Count)||(up!=null&&up.Received<up.Count)))
                    Thread.Sleep(5);
                Thread.Sleep(100);
                if(tcp) peer.StandardInput.WriteLine("REPORT");
                var stats=(scene ? sceneControl : control).Read("DONE");
                var gate=linked ? control.Read("DONE") : null;
                if(scene) late=double.Parse(stats[1]);
                double duration=Math.Max(down?.Duration??0,up?.Duration??0);
                double cores=(peer.TotalProcessorTime-cpu).TotalSeconds/duration;
                double driverCores=(Process.GetCurrentProcess().TotalProcessorTime-driver).TotalSeconds/duration;
                var (missingCritical,missingOutsideLane1) = down?.Missing() ?? (0,0);
                var result=new {
                    mode,stage=k,seconds=hold,target=rate,rankEnabled=RankWriter.Enabled,
                    slowLaneMs=Peer.SlowLaneMs,missingCritical,missingOutsideLane1,
                    offered=down?.Count??0,received=down?.Received??0,perSec=down?.PerSec??0,
                    p99Ms=down?.Latency??0,lagP99Ms=late,
                    upOffered=up?.Count??0,upReceived=up?.Received??0,upPerSec=up?.PerSec??0,
                    upP99Ms=up?.Latency??0,upLagP99Ms=lateUp,
                    invalid=protocolErrors+(down?.Invalid??0)+(up?.Invalid??0),rpcErrors=errors,
                    drops=long.Parse(stats[2]),queueFullBatches=long.Parse(stats[3]),watermark=long.Parse(stats[4]),
                    batches=long.Parse(stats[5]),pendingOrClosed=long.Parse(stats[6])+(linked?long.Parse(gate[6]):0),
                    tcpDrops=linked?long.Parse(gate[2]):0,orderErrors=down?.OrderErrors??0,
                    shed=scene?long.Parse(stats[7]):0,criticalDrop=scene?long.Parse(stats[8]):0,
                    ageShed=scene?long.Parse(stats[9]):0,expired=scene?long.Parse(stats[10]):0,
                    sceneCores=linked?Math.Round((producer.TotalProcessorTime-producerCpu).TotalSeconds/duration,3):0,
                    cores=Math.Round(cores,3),driverCores=Math.Round(driverCores,3),elapsed=Math.Round(duration,4)
                };
                Console.WriteLine("PATH "+JsonSerializer.Serialize(result));
                if(result.pendingOrClosed>0 || result.invalid>0 || result.orderErrors>0 || (k==0 && (result.drops>0||result.received!=result.offered||result.upOffered!=result.upReceived)))
                    throw new InvalidDataException("Failed warmup, invalid frames, unresolved backlog or closed connections");
            }
        }
        finally
        {
            static void Stop(Process child)
            {
                if(child==null || child.HasExited) return;
                try { child.StandardInput.WriteLine("STOP"); } catch (IOException) { }
                if(!child.WaitForExit(4000)) child.Kill();
            }
            Stop(producer);
            producer?.Dispose();
            Stop(peer);
            foreach(var s in clients) s.Dispose();
        }
    }
}
