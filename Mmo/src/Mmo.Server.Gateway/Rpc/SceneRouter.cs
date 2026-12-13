using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Gateway.Rpc;

/// <summary>Line 服务返回的线路分配结果。</summary>
public sealed class LineAssignResult
{
    public long SceneKey;
    public string Host = "";
    public int Port;
    public int LineId;
}

/// <summary>
/// 场景路由：**按玩家被分配到的场景地址**维护客户端，并向 Line 服务申请线路。
///
/// <para>
/// 1 万 CCU 的单区有多个场景进程。网关不能像以前那样"scene 服务发现一个实例并长连接"，
/// 否则同一个玩家的指令会打到没有他实体的场景。正确做法：
/// </para>
/// <list type="number">
/// <item>进图前调用 <see cref="AssignAsync"/> 向 Line 服务申请 (SceneKey, Host, Port)；</item>
/// <item>把结果记在会话上（<c>Session.SceneHost/ScenePort/SceneKey</c>）；</item>
/// <item>之后该玩家的所有场景指令都走 <see cref="For"/> 返回的客户端。</item>
/// </list>
/// </summary>
public sealed class SceneRouter
{
    private readonly ConcurrentDictionary<string, SceneRpcClient> _clients = new();
    private readonly string _pushHost;
    private readonly int _pushPort;

    private long _assignOk;
    private long _assignFail;

    public SceneRouter(string pushHost, int pushPort)
    {
        _pushHost = pushHost;
        _pushPort = pushPort;
    }

    /// <summary>本机的推送地址（聊天/场景共用这一条回推通道）。</summary>
    public string PushHost => _pushHost;

    /// <summary>本机的推送端口（即网关 RPC 端口，Chat 事件和场景推送都发这里）。</summary>
    public int PushPort => _pushPort;

    /// <summary>拿到（或创建）指向某个场景进程的客户端。</summary>
    public SceneRpcClient For(string host, int port)
        => _clients.GetOrAdd(host + ":" + port,
            _ => new SceneRpcClient(_pushHost, _pushPort, host, port));

    /// <summary>向 Line 服务申请一条线路；失败返回 null。</summary>
    public async Task<LineAssignResult> AssignAsync(long playerId, int mapId, long sessionEpoch)
    {
        try
        {
            var resp = await RpcClient.For("line").CallAsync(RpcMethod.LineAssign,
                new RpcLineAssignReq { PlayerId = playerId, MapId = mapId },
                2000, idempotent: false, opId: "", sessionEpoch: sessionEpoch).ConfigureAwait(false);

            if (resp.Code != 0 || resp.Payload == null || resp.Payload.Length == 0)
            {
                Interlocked.Increment(ref _assignFail);
                Log.Warn($"[scene-router] 分配线路失败 pid={playerId} map={mapId} code={resp.Code} {resp.Error}");
                return null;
            }

            var r = RpcCodec.Deserialize<RpcLineAssignResp>(resp.Payload);
            if (r.Code != 0 || string.IsNullOrEmpty(r.Host) || r.Port <= 0)
            {
                Interlocked.Increment(ref _assignFail);
                Log.Warn($"[scene-router] 无可用线路 pid={playerId} map={mapId} code={r.Code}");
                return null;
            }

            Interlocked.Increment(ref _assignOk);
            return new LineAssignResult
            {
                SceneKey = r.SceneKey,
                Host = r.Host,
                Port = r.Port,
                LineId = r.LineId,
            };
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _assignFail);
            Log.Warn($"[scene-router] Line 服务异常 pid={playerId} map={mapId}: {ex.Message}");
            return null;
        }
    }

    public Task<bool> CompleteAsync(long playerId, long epoch, long sceneKey, bool entered)
        => RpcClient.For("line").PostAsync(RpcMethod.LineRelease,
            new RpcLineReleaseReq { PlayerId = playerId, Entered = entered },
            2000, opId: "", sceneKey: sceneKey, sessionEpoch: epoch);

    public string Stats =>
        $"sceneClients={_clients.Count} assign={Interlocked.Read(ref _assignOk)} fail={Interlocked.Read(ref _assignFail)}";
}
