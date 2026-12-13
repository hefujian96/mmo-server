using System;
using System.Collections.Generic;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Data;

/// <summary>远端明确拒绝本次尝试，尚未进入事务。</summary>
public sealed class AssetNotAdmittedException(int code) : Exception("Data did not admit asset write")
{
    public int Code { get; } = code;
}

/// <summary>
/// 远程写库：把一批变更通过 RPC 发给 Data 进程。
/// <para>
/// Base 不再直连 MySQL 写库——它只负责"攒批 + 背压"，
/// 真正的 SQL 执行在 Data 进程里。
/// </para>
/// </summary>
public sealed partial class RemoteDataWriter : IDataWriter, IAssetWriter
{
    public async System.Threading.Tasks.Task<AssetReceipt> SubmitAsync(AssetBatchWire batch)
    {
        var r = batch.Receipt;
        var resp = await Client.CallAsync(RpcMethod.DataAssetCommand, batch, batch.TimeoutMs > 0 ? Math.Min(batch.TimeoutMs, TimeoutMs) : TimeoutMs,
            opId: RpcCodec.MakeOpId(r.PlayerId, 0, r.CommandId), idempotent: false, commandId: r.CommandId);
        if (resp.Code is 503 or 504 && resp.Outcome == AssetOutcome.Rejected)
            throw new AssetNotAdmittedException(resp.Code);
        if (resp.Code != 0) throw new InvalidOperationException($"asset write failed {resp.Code} {resp.Error}");
        return RpcCodec.Deserialize<AssetReceipt>(resp.Payload);
    }

    private const int TimeoutMs = 10000;

    private static RpcClient Client => RpcClient.For("data");

    public int Write(IReadOnlyList<DataChange> batch)
    {
        if (batch == null || batch.Count == 0) return 0;

        // 线格式转换不做锁：batch 是调用方独有的
        var wires = new DataChangeWire[batch.Count];
        for (int i = 0; i < batch.Count; i++)
            wires[i] = DataWireConvert.ToWire(batch[i]);

        var req = new DataBatchWire { Changes = wires };

        // 注意：写库是"非幂等但可重试"的——重复写同一行是 upsert，无害；
        // 但流水表会重复插入，所以这里**不重试**（idempotent: false），失败交给上层回队。
        // 新结算请求使用独立方法号，旧 DataHost 必须拒绝，不能跳过单据仅写资产。
        var method = Array.Exists(wires, w => w.Settlement != null)
            ? RpcMethod.DataSettleBatch : RpcMethod.DataWriteBatch;
        var resp = Client.CallAsync(method, req, TimeoutMs,
                                    idempotent: false, opId: "")
                         .GetAwaiter().GetResult();

        if (resp.Code != 0)
            throw new InvalidOperationException($"data write failed code={resp.Code} {resp.Error}");

        return batch.Count;
    }
}
