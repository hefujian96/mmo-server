using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Mmo.Game.Items;
using Mmo.Server.Core.Base;
using Mmo.Server.Data;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.SelfTest;

internal static partial class Program
{
    private static async Task TestReceiptArchiveAsync(string cs, long pid, PlayerDataRepository repo, RpcEnvelope pickup,
        byte[] reply, RpcEnvelope conflict, RpcEnvelope insufficient)
    {
        var db = new MySqlConnectionStringBuilder(cs) { AllowUserVariables = true };
        if (db.Server != "127.0.0.1" || db.Port != 14876 || db.Database != "mmo_regression")
            throw new InvalidOperationException("Expected isolated archive fixture");
        using var conn = new MySqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT @@datadir";
        string path = (string)await cmd.ExecuteScalarAsync();
        if (!string.Equals(path.TrimEnd('\\', '/'), Environment.GetEnvironmentVariable("MMO_GT_TMPDIR"),
            StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected database directory");

        var scripts = Environment.GetEnvironmentVariable("MMO_GT_SQL");
        string archive = File.ReadAllText(Path.Combine(scripts, "archive-receipts.sql"));
        string restore = File.ReadAllText(Path.Combine(scripts, "restore-receipt.sql"));
        cmd.Parameters.AddWithValue("@pid", pid);
        async Task<long> Scalar(string sql)
        {
            cmd.CommandText = sql;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        async Task Exec(string sql)
        {
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
        var before = repo.Load(pid);
        long logs = await Scalar("SELECT COUNT(*) FROM item_log WHERE playerId=@pid");
        await Exec("UPDATE asset_command SET createdAt=1 WHERE playerId=@pid AND commandId IN ('pick','insufficient')");
        Check("未指定归档门槛时不迁移", await Scalar(archive) == 0);
        await Exec("SET @before_unix=2, @min_bytes=1");
        Check("成功及拒绝收据各归档一次", await Scalar(archive) == 2 && await Scalar(archive) == 0);
        using var data = new DataService(cs);
        using var restarted = new AssetService(repo, data, ItemConfig.Empty);
        var replay = await restarted.ExecuteAsync(pickup);
        var rejected = await restarted.ExecuteAsync(insufficient);
        Check("归档后重放原始字节，异参仍然拒绝", replay.Code == 0 && replay.Payload.SequenceEqual(reply) &&
            (await restarted.ExecuteAsync(conflict)).Code == 409 &&
            rejected.Code == 0 && RpcCodec.Deserialize<RpcAck>(rejected.Payload).Code == ErrorCode.NotEnoughCoin);
        await Exec("SET @restore_pid=@pid, @restore_command='pick'");
        await Exec("UPDATE asset_payload_archive SET resultPayload=X'01' WHERE playerId=@pid AND commandId='pick'");
        bool damaged = false;
        try { await repo.FindCommandAsync(pid, "pick"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("checksum")) { damaged = true; }
        Check("归档损坏时查单报错且不可错误还原", damaged && await Scalar(restore) == 0);
        cmd.Parameters.AddWithValue("@original", reply);
        await Exec("UPDATE asset_payload_archive SET resultPayload=@original WHERE playerId=@pid AND commandId='pick'");
        Check("恢复正文后原号可查且重复还原无副作用", await Scalar(restore) == 1 && await Scalar(restore) == 0 &&
            (await repo.FindCommandAsync(pid, "pick")).Result.SequenceEqual(reply));
        var after = repo.Load(pid);
        Check("归档、重放、还原全程不改变资产和流水", before.AssetVersion == after.AssetVersion &&
            before.Coin == after.Coin && before.Bag.CountOf(5004) == after.Bag.CountOf(5004) &&
            await Scalar("SELECT COUNT(*) FROM item_log WHERE playerId=@pid") == logs);
    }
}
