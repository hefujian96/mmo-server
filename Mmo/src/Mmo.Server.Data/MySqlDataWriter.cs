using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using MySqlConnector;
using Mmo.Game.Items;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Data;

/// <summary>
/// MySQL 写入器。一个批次放在**一个事务**里，减少往返。
/// </summary>
public sealed partial class MySqlDataWriter : IDataWriter, IDisposable
{
    private readonly string _cs;

    public MySqlDataWriter(string connectionString) => _cs = connectionString;

    public int Write(IReadOnlyList<DataChange> batch)
    {
        if (batch == null || batch.Count == 0) return 0;

        var perf = PerfStats.For("mysql", "batch");
        using var conn = new MySqlConnection(_cs);
        try
        {
            using (perf?.Measure(PerfStats.Stage.Open)) conn.Open();
            MySqlTransaction transaction;
            using (perf?.Measure(PerfStats.Stage.Begin)) transaction = conn.BeginTransaction();
            using var tx = transaction;
            int count;
            try
            {
                using (perf?.Measure(PerfStats.Stage.Apply)) count = Apply(conn, tx, batch);
                using (perf?.Measure(PerfStats.Stage.Commit)) tx.Commit();
            }
            catch
            {
                try { using (perf?.Measure(PerfStats.Stage.Rollback)) tx.Rollback(); }
                catch (Exception) { /* 保留最初的写入或提交异常 */ }
                throw;
            }
            perf?.Finish(0);
            return count;
        }
        catch { perf?.Finish(500); throw; }
    }

    private static int Apply(MySqlConnection conn, MySqlTransaction tx, IReadOnlyList<DataChange> batch, string commandId = null)
    {
        int n = 0;
        int entry = 0;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;

        for (int i = 0; i < batch.Count; i++)
        {
            var c = batch[i];
            cmd.Parameters.Clear();

            switch (c.Kind)
            {
                case DataChangeKind.TradeSettlement:
                    Settle(cmd, c.Key, c.Settlement);
                    n++;
                    continue;

                case DataChangeKind.UpsertPlayer:
                    if (c.ExpectedCoin.HasValue)
                    {
                        // 在同一事务锁住余额，阻止过期缓存把其他已提交的扣款覆盖掉。
                        cmd.CommandText = "SELECT ucoin FROM player WHERE id=@pid FOR UPDATE";
                        cmd.Parameters.AddWithValue("@pid", c.Player.PlayerId);
                        object balance = cmd.ExecuteScalar();
                        if (balance == null || Convert.ToInt64(balance) != c.ExpectedCoin.Value)
                            throw new InvalidOperationException($"Balance conflict {c.Player.PlayerId}");
                        cmd.Parameters.Clear();
                    }
                    // 进度和位置由 UpdateProgress、UpdatePosition 独立更新。
                    cmd.CommandText = @"
INSERT INTO player (id, accountId, name, job, level, exp, hp, maxHp, mp, maxMp, ucoin, mapId, posX, posZ, updatedAt)
VALUES (@id, @acc, @name, @job, @lv, @exp, @hp, @mhp, @mp, @mmp, @coin, @map, @x, @z, @t)
ON DUPLICATE KEY UPDATE
  hp=VALUES(hp), maxHp=VALUES(maxHp),
  mp=VALUES(mp), maxMp=VALUES(maxMp), ucoin=VALUES(ucoin),
  updatedAt=VALUES(updatedAt)";
                    cmd.Parameters.AddWithValue("@id", c.Player.PlayerId);
                    cmd.Parameters.AddWithValue("@acc", c.Player.AccountId);
                    cmd.Parameters.AddWithValue("@name", c.Player.Name);
                    cmd.Parameters.AddWithValue("@job", c.Player.Job);
                    cmd.Parameters.AddWithValue("@lv", c.Player.Level);
                    cmd.Parameters.AddWithValue("@exp", c.Player.Exp);
                    cmd.Parameters.AddWithValue("@hp", c.Player.Hp);
                    cmd.Parameters.AddWithValue("@mhp", c.Player.MaxHp);
                    cmd.Parameters.AddWithValue("@mp", c.Player.Mp);
                    cmd.Parameters.AddWithValue("@mmp", c.Player.MaxMp);
                    cmd.Parameters.AddWithValue("@coin", c.Player.Coin);
                    cmd.Parameters.AddWithValue("@map", c.Player.MapId);
                    cmd.Parameters.AddWithValue("@x", c.Player.X);
                    cmd.Parameters.AddWithValue("@z", c.Player.Z);
                    cmd.Parameters.AddWithValue("@t", Now());
                    break;

                case DataChangeKind.UpsertItem:
                    cmd.CommandText = @"
INSERT INTO item_instance (id, ownerId, tid, num, strengthen, bound, affixes, updatedAt)
VALUES (@id, @owner, @tid, @num, @st, @bd, @af, @t)
ON DUPLICATE KEY UPDATE num=VALUES(num), strengthen=VALUES(strengthen),
  bound=VALUES(bound), affixes=VALUES(affixes), ownerId=VALUES(ownerId), updatedAt=VALUES(updatedAt)";
                    cmd.Parameters.AddWithValue("@id", c.Item.Id);
                    cmd.Parameters.AddWithValue("@owner", c.OwnerId);
                    cmd.Parameters.AddWithValue("@tid", c.Item.Tid);
                    cmd.Parameters.AddWithValue("@num", c.Item.Num);
                    cmd.Parameters.AddWithValue("@st", c.Item.Strengthen);
                    cmd.Parameters.AddWithValue("@bd", c.Item.Bound);
                    cmd.Parameters.AddWithValue("@af", c.Item.Affixes);
                    cmd.Parameters.AddWithValue("@t", Now());
                    break;

                case DataChangeKind.DeleteItem:
                    cmd.CommandText = "DELETE FROM item_instance WHERE id=@id";
                    cmd.Parameters.AddWithValue("@id", c.Key);
                    break;

                case DataChangeKind.AppendLog:
                    cmd.CommandText = @"
INSERT INTO item_log (commandId, entryNo, traceId, playerId, op, instanceId, tid, deltaNum, deltaCoin, reason, createdAt)
VALUES (@command, @entry, @tr, @pid, @op, @inst, @tid, @dn, @dc, @rs, @t)";
                    cmd.Parameters.AddWithValue("@command", commandId);
                    cmd.Parameters.AddWithValue("@entry", commandId == null ? (int?)null : ++entry);
                    cmd.Parameters.AddWithValue("@tr", Truncate(c.Log.TraceId, 32));
                    cmd.Parameters.AddWithValue("@pid", c.Log.PlayerId);
                    cmd.Parameters.AddWithValue("@op", (byte)c.Log.Op);
                    cmd.Parameters.AddWithValue("@inst", c.Log.InstanceId);
                    cmd.Parameters.AddWithValue("@tid", c.Log.Tid);
                    cmd.Parameters.AddWithValue("@dn", c.Log.DeltaNum);
                    cmd.Parameters.AddWithValue("@dc", c.Log.DeltaCoin);
                    cmd.Parameters.AddWithValue("@rs", Truncate(c.Log.Reason, 64));
                    cmd.Parameters.AddWithValue("@t", c.Log.CreatedAt);
                    break;

                case DataChangeKind.UpdatePosition:
                {
                    int count = WritePositions(cmd, batch, i);
                    n += count;
                    i += count - 1;
                    continue;
                }

                case DataChangeKind.UpdateProgress:
                    // 版本比较：旧进度（重试/回刷）不会把新进度覆盖掉
                    cmd.CommandText = "UPDATE player SET level=@lv, exp=@exp, progressVersion=@v, updatedAt=@t WHERE id=@id AND progressVersion<@v";
                    cmd.Parameters.AddWithValue("@lv", c.Level);
                    cmd.Parameters.AddWithValue("@exp", c.Exp);
                    cmd.Parameters.AddWithValue("@v", c.Version);
                    cmd.Parameters.AddWithValue("@t", Now());
                    cmd.Parameters.AddWithValue("@id", c.Key);
                    break;

                case DataChangeKind.UpsertEquip:
                {
                    // 整份替换：先删后插，和批次共用同一个事务
                    cmd.CommandText = "DELETE FROM player_equip WHERE playerId=@p";
                    cmd.Parameters.AddWithValue("@p", c.Key);
                    cmd.ExecuteNonQuery();

                    int count = c.EquipSlots?.Length ?? 0;
                    for (int k = 0; k < count; k++)
                    {
                        cmd.Parameters.Clear();
                        cmd.CommandText = "INSERT INTO player_equip (playerId, slot, instanceId) VALUES (@p, @s, @i)";
                        cmd.Parameters.AddWithValue("@p", c.Key);
                        cmd.Parameters.AddWithValue("@s", (byte)c.EquipSlots[k]);
                        cmd.Parameters.AddWithValue("@i", c.EquipInstanceIds[k]);
                        cmd.ExecuteNonQuery();
                    }

                    n++;
                    continue;
                }

                default:
                    throw new InvalidOperationException($"Unknown change {c.Kind}");
            }

            int affected = cmd.ExecuteNonQuery();
            if (commandId != null && c.Kind == DataChangeKind.UpdateProgress && affected != 1)
                throw new InvalidOperationException($"Progress version conflict pid={c.Key}");
            n++;
        }

        return n;
    }

    // 合并相邻位置更新的网络往返。仍按原顺序逐条检查版本，重复玩家、等版本、
    // 后续非位置变更及回滚的语义不变。每个命令最多 64 条，事务边界由外层控制。
    private const int MaxPositionStatements = 64;
    private static readonly ConcurrentDictionary<int, string> PositionSql = new();

    private static int WritePositions(MySqlCommand cmd, IReadOnlyList<DataChange> batch, int start)
    {
        int count = 1;
        while (count < MaxPositionStatements && start + count < batch.Count &&
               batch[start + count].Kind == DataChangeKind.UpdatePosition) count++;

        cmd.CommandText = PositionSql.GetOrAdd(count, static size =>
        {
            var sql = new StringBuilder();
            for (int j = 0; j < size; j++)
                sql.Append($"UPDATE player SET mapId=@m{j},posX=@x{j},posZ=@z{j},posVersion=@v{j},updatedAt=@t WHERE id=@p{j} AND posEpoch=0 AND posVersion<@v{j};");
            return sql.ToString();
        });
        cmd.Parameters.AddWithValue("@t", Now());
        for (int j = 0; j < count; j++)
        {
            var change = batch[start + j];
            cmd.Parameters.AddWithValue($"@m{j}", change.MapId);
            cmd.Parameters.AddWithValue($"@x{j}", change.X);
            cmd.Parameters.AddWithValue($"@z{j}", change.Z);
            cmd.Parameters.AddWithValue($"@v{j}", change.Version);
            cmd.Parameters.AddWithValue($"@p{j}", change.Key);
        }
        cmd.ExecuteNonQuery();
        // 过期快照是已处理的空操作，不能用 affected rows 判断批次是否完整。
        return count;
    }

    private static void Settle(MySqlCommand cmd, long pid, RpcTradeSettlement op)
    {
        if (op == null || !op.ValidFor(pid)) throw new InvalidOperationException("Invalid settlement");
        if (op.ClaimId > 0)
        {
            cmd.CommandText = @"UPDATE mail SET status=2 WHERE id=@id AND toPid=@pid AND status IN (0,1)
AND (expireAt=0 OR expireAt>UNIX_TIMESTAMP()) AND attachment <=> @attachment";
            cmd.Parameters.AddWithValue("@id", op.ClaimId);
            cmd.Parameters.AddWithValue("@pid", pid);
            cmd.Parameters.AddWithValue("@attachment", new MailAttachment(op.Coin, op.Tid, op.Num, op.InstanceId).Encode());
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException($"Mail claim conflict {op.ClaimId}");
            return;
        }

        if (op.AuctionId > 0)
        {
            var item = MailAttachment.Decode(op.BuyerMail.Attachment);
            cmd.CommandText = @"UPDATE auction SET status=1,buyerPid=@pid,deliveryTracked=1,sellerMailId=@sellerMail,buyerMailId=@buyerMail
WHERE id=@id AND mode=0 AND status=0 AND expireAt>UNIX_TIMESTAMP() AND sellerPid=@seller
  AND price=@price AND instanceId=@instance AND tid=@tid AND num=@num";
            cmd.Parameters.AddWithValue("@sellerMail", op.Mail.Id);
            cmd.Parameters.AddWithValue("@buyerMail", op.BuyerMail.Id);
            cmd.Parameters.AddWithValue("@id", op.AuctionId);
            cmd.Parameters.AddWithValue("@pid", pid);
            cmd.Parameters.AddWithValue("@seller", op.Mail.ToPid);
            cmd.Parameters.AddWithValue("@price", -op.Coin);
            cmd.Parameters.AddWithValue("@instance", item.InstanceId);
            cmd.Parameters.AddWithValue("@tid", item.Tid);
            cmd.Parameters.AddWithValue("@num", item.Num);
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException($"Auction conflict {op.AuctionId}");
            InsertMail(cmd, op.BuyerMail);
        }
        InsertMail(cmd, op.Mail);
    }

    private static void InsertMail(MySqlCommand cmd, TradeMailWrite mail)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = @"INSERT INTO mail (id,toPid,fromPid,title,content,attachment,status,expireAt,createdAt)
VALUES (@id,@to,@from,@title,@content,@attachment,0,@expires,@created)";
        cmd.Parameters.AddWithValue("@id", mail.Id);
        cmd.Parameters.AddWithValue("@to", mail.ToPid);
        cmd.Parameters.AddWithValue("@from", mail.FromPid);
        cmd.Parameters.AddWithValue("@title", mail.Title);
        cmd.Parameters.AddWithValue("@content", mail.Content);
        cmd.Parameters.AddWithValue("@attachment", mail.Attachment);
        cmd.Parameters.AddWithValue("@expires", mail.ExpireAt);
        cmd.Parameters.AddWithValue("@created", mail.CreatedAt);
        cmd.ExecuteNonQuery();
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s.Substring(0, max));

    public void Dispose() { }
}
