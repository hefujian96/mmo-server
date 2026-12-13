using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using Mmo.Server.Scene;
using Mmo.Server.Gateway;
using Mmo.Server.Gateway.Net;
using Mmo.Server.Gateway.Rpc;
using Mmo.Shared.Rpc;

internal static class Peer
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    delegate bool SendEncoded(long pid, uint type, byte[] body, bool owned, int len);

    // These adapters enter the production path at the existing encoded-message and socket boundaries.
    public static readonly int SlowLaneMs = int.Parse(Environment.GetEnvironmentVariable("MMO_PATH_SLOW_LANE_MS") ?? "0");
    static int warmedUp;
    public static RpcServer Loopback(GatewayPushServer receiver)
    {
        var rpc = (RpcServer)typeof(GatewayPushServer).GetField("_server", Private).GetValue(receiver);
        if (SlowLaneMs > 0)
        {
            // Test-only delay inside one dispatch lane. Preserve the real wire, gateway and TCP writer.
            var handle = typeof(GatewayPushServer).GetMethod("HandlePush",Private)
                .CreateDelegate<Func<RpcEnvelope, RpcEnvelope>>(receiver);
            rpc.Register(RpcMethod.GatewayPush, env =>
            {
                if (env.PushLane == 1 && Volatile.Read(ref warmedUp) != 0) Thread.Sleep(SlowLaneMs);
                return handle(env);
            });
        }
        rpc.Start(IPAddress.Loopback);
        return rpc;
    }
    static long Number(string stats,string name)
        => long.Parse(Regex.Match(stats,@"\b"+name+@"=(\d+)").Groups[1].Value);

    public static void RunScene(int peerPort)
    {
        using var down = new SceneDownlink();
        var send = typeof(SceneDownlink).GetMethod("SendEncoded", Private).CreateDelegate<SendEncoded>(down);
        for (int pid=1; pid<=Window.Players; pid++) down.SetRoute(pid,"127.0.0.1",peerPort,1);
        down.Start();
        Console.WriteLine("READY");
        while (Console.ReadLine() is { } line && line != "STOP")
        {
            var args = line.Split(' ');
            int rate = int.Parse(args[1]);
            var w = new Window(int.Parse(args[0]),rate,int.Parse(args[2]),rate/80,long.Parse(args[3]),false);
            string before = down.Stats;
            int[] lag = new int[w.Seconds * 80];
            // Four producers, staggered by a quarter of a 20 Hz tick. Only already encoded bytes enter here.
            var threads = Enumerable.Range(0,4).Select(i => new Thread(() =>
            {
                for (int group=i; group<lag.Length; group+=4)
                {
                    int first = group*w.Chunk;
                    lag[group] = Window.Wait(w.Due(first));
                    for (int n=first; n<first+w.Chunk; n++)
                    {
                        var item = w.Item(n);
                        send(item.PlayerId,item.MsgId,item.Body,false,item.BodyLen);
                    }
                }
            }) { IsBackground=true }).ToArray();
            foreach (var t in threads) t.Start();
            foreach (var t in threads) t.Join();
            while (Stopwatch.GetTimestamp() < w.End) Thread.Sleep(1);
            var clock = Stopwatch.StartNew();
            while (Number(down.Stats,"pending") > 0 && clock.ElapsedMilliseconds < 4000) Thread.Sleep(5);
            string after = down.Stats;
            long Delta(string name) => Number(after,name)-Number(before,name);
            Console.WriteLine($"DONE {Window.P99(lag)} {Delta("dropped")} {Delta("sqDrop")} {Delta("qDrop")} {Delta("batches")} {Number(after,"pending")} {Delta("shed")} {Delta("criticalDrop")} {Delta("ageShed")} {Delta("expired")}");
        }
    }

    public static void RunGateway(int scenePort)
    {
        var gateway = new GatewayService(0,null,null,new SceneRouter("127.0.0.1",0));
        var server = (TcpServer)typeof(GatewayService).GetField("_server",Private).GetValue(gateway);
        server.Stop(); // The harness accepts only loopback sockets, then uses the original connection callback.
        using var push = new GatewayPushServer(0,gateway.TryPushRaw);
        var rpc = Loopback(push);
        using var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start(1024);
        Console.WriteLine($"PORT {rpc.Port} {((IPEndPoint)listener.LocalEndpoint).Port}");
        using var workers = SocketSendWorkers.FromEnvironment();
        var conns = new List<TcpConnection>();
        for (int pid=1;pid<=Window.Players;pid++)
        {
            var conn = new TcpConnection(listener.AcceptSocket(), workers);
            server.OnAccepted(conn);
            var s = gateway.Sessions.GetByConn(conn.Id);
            gateway.Sessions.BindAccount(s,pid);
            gateway.Sessions.BindPlayer(s,pid,1);
            gateway.Sessions.MarkInScene(s,1,pid);
            s.SceneHost = "127.0.0.1";
            s.ScenePort = scenePort;
            s.SceneKey = 1L << 32;
            conns.Add(conn);
            conn.Start();
        }
        listener.Stop();
        Console.WriteLine("READY");
        long last = 0;
        while (Console.ReadLine() is { } line && line != "STOP")
        {
            Volatile.Write(ref warmedUp, 1);
            long dropped = conns.Sum(c => c.DroppedFrames);
            Console.WriteLine($"DONE 0 {dropped-last} 0 0 0 {conns.Count(c=>c.IsClosed)}");
            last = dropped;
        }
        foreach(var c in conns) c.Close();
    }
}
