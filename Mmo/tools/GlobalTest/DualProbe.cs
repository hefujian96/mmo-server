using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Tools.GlobalTest;

/// <summary>只有脚本启用双 Gateway、双 Base 时执行。强制把重试交给另一个节点。</summary>
internal static class DualProbe
{
    public static async Task<int> RunAsync(MySqlConnection conn, TestClient player)
    {
        using var a = RpcClient.ForEndpoint("base", "127.0.0.1", 7201);
        using var b = RpcClient.ForEndpoint("base", "127.0.0.1", 7301);
        long pid = player.PlayerId;
        string Op() => RpcCodec.MakeOpId(pid, 0, Guid.NewGuid().ToString("N"));
        async Task<ResBackpack> Bag(RpcClient client)
        {
            var reply = await client.CallAsync(RpcMethod.Backpack, new ReqPullBackpack(), opId: Op());
            if (reply.Code != 0) throw new InvalidOperationException($"Backpack read failed {reply.Code}");
            return RpcCodec.Deserialize<ResBackpack>(reply.Payload);
        }

        var before = await Task.WhenAll(Bag(a), Bag(b));
        if (before[0].Coin != before[1].Coin) throw new InvalidOperationException("Initial balances differ");
        var order = new ReqShopBuy { Tid = 5009, Num = 1, OrderId = "transfer" };
        var bought = await player.CallAsync<ResShopBuy>(Msg.ReqShopBuy, order);
        if (bought?.Code != 0 || bought.Cost <= 0) throw new InvalidOperationException("Initial purchase failed");

        using var next = new TestClient(player.Name, 8080);
        next.ForceGateway("127.0.0.1", player.GatewayPort == 7001 ? 7011 : 7001);
        if (!await next.ConnectAsync() || next.PlayerId != pid || next.GatewayPort == player.GatewayPort ||
            next.Position.WorldId == 0 || next.Position.WorldId != player.Position.WorldId)
            throw new InvalidOperationException("Cross-gateway takeover did not preserve the scene entity");
        try
        {
            var stale = await player.CallAsync<ResShopBuy>(Msg.ReqShopBuy,
                new ReqShopBuy { Tid = 5009, Num = 1, OrderId = "stale" }, 650);
            if (stale?.Code == 0) throw new InvalidOperationException("Stale gateway wrote assets");
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // 正常接管会关闭旧连接。后面仍要核对旧订单未入库。
        }
        var replay = await next.CallAsync<ResShopBuy>(Msg.ReqShopBuy, order);
        if (replay?.Code != 0 || replay.Coin != bought.Coin) throw new InvalidOperationException("Shop replay changed");

        var shared = new RpcAddCoinReq { Delta = 17, Reason = "dual-duplicate" };
        var same = await Task.WhenAll(a.SubmitAsync(RpcMethod.AddCoin, shared, Op(), "dual-same", false),
                                     b.SubmitAsync(RpcMethod.AddCoin, shared, Op(), "dual-same", false));
        if (same.Any(e => e.Code != 0 || RpcCodec.Deserialize<RpcAck>(e.Payload).Code != 0))
            throw new InvalidOperationException("Same-key replay failed");
        var changed = await b.SubmitAsync(RpcMethod.AddCoin, new RpcAddCoinReq { Delta = 99 }, Op(), "dual-same", true);
        if (changed.Code != 409) throw new InvalidOperationException("Changed payload accepted");

        async Task<long> Grant(RpcClient client, string id, int tid)
        {
            var req = new RpcAddItemReq { Tid = tid, Num = 1, Reason = "dual-grant" };
            for (int i = 0; i < 3; i++)
            {
                var r = await client.SubmitAsync(RpcMethod.AddItem, req, Op(), id, i > 0);
                if (r.Code == 0 && RpcCodec.Deserialize<RpcAck>(r.Payload) is { Code: 0, InstanceId: > 0 } ok)
                    return ok.InstanceId;
                if (r.Code < 500) break;
            }
            throw new InvalidOperationException($"Grant failed {id}");
        }
        var items = await Task.WhenAll(Grant(a, "dual-a", 5004), Grant(b, "dual-b", 5005));
        var final = await Task.WhenAll(Bag(a), Bag(b));
        long expected = before[0].Coin - bought.Cost + 17;
        if (items[0] == items[1] || final.Any(bag => bag.Coin != expected ||
            !items.All(id => bag.Items.Count(it => it.InstanceId == id) == 1)))
            throw new InvalidOperationException("Stale backpack or duplicated item ID");

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT COUNT(*) FROM player p WHERE p.id=@pid AND p.ucoin=@balance
AND (SELECT COUNT(*) FROM shop_order WHERE pid=@pid)=1
AND (SELECT COUNT(*) FROM asset_command WHERE playerId=@pid AND commandId LIKE 'dual-%' AND resultCode=0)=3
AND (SELECT COUNT(*) FROM item_instance WHERE ownerId=@pid AND id IN (@a,@b))=2";
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@balance", expected);
        cmd.Parameters.AddWithValue("@a", items[0]);
        cmd.Parameters.AddWithValue("@b", items[1]);
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) != 1) throw new InvalidOperationException("Dual ledger mismatch");
        Console.WriteLine($"DUAL pid={pid} gateways={player.GatewayPort}/{next.GatewayPort} bases=7201/7301 charges=1 grants=2");
        return 0;
    }
}
