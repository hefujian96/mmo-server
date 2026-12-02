using System;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Gateway.Rpc;

/// <summary>
/// 网关的 **RPC 服务端**（M5-2）：只做一件事——接收场景推来的批量数据包，写回客户端连接。
/// <para>
/// 为什么单独开一个端口而不是复用 7001：
/// 7001 是**客户端协议**（16 字节帧头 + 游戏消息），
/// 这里是**内部 RPC**（RpcEnvelope）。两者混在一起会让协议层互相污染。
/// </para>
/// </summary>
public sealed class GatewayPushServer : IDisposable
{
    private readonly RpcServer _server;
    private readonly Action<long, uint, byte[]> _deliver;

    private long _batches;
    private long _items;
    private long _missed;

    public GatewayPushServer(int port, Action<long, uint, byte[]> deliver)
    {
        _deliver = deliver;
        _server = new RpcServer("gatewayrpc", port);
        _server.Register(RpcMethod.GatewayPush, HandlePush);
    }

    public void Start() => _server.Start();

    public string Stats => $"batches={_batches} items={_items} missed={_missed}";

    private RpcEnvelope HandlePush(RpcEnvelope env)
    {
        var batch = RpcCodec.Deserialize<GatewayPushBatch>(env.Payload);
        var items = batch?.Items;

        if (items == null || items.Length == 0) return new RpcEnvelope { Code = 0 };

        _batches++;
        _items += items.Length;

        for (int i = 0; i < items.Length; i++)
        {
            var it = items[i];
            try { _deliver(it.PlayerId, it.MsgId, it.Body); }
            catch (Exception ex)
            {
                _missed++;
                Log.Debug($"[gateway-push] 投递失败 pid={it.PlayerId} msg=0x{it.MsgId:X8}: {ex.Message}");
            }
        }

        return new RpcEnvelope { Code = 0 };
    }

    public void Dispose() => _server.Dispose();
}
