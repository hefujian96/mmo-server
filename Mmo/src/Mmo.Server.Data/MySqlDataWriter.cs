using System;
using System.Collections.Generic;
using MySqlConnector;
using Mmo.Game.Items;

namespace Mmo.Server.Data;

/// <summary>
/// MySQL 写入器。一个批次放在**一个事务**里，减少往返。
/// </summary>
public sealed class MySqlDataWriter : IDataWriter, IDisposable
{
    private readonly string _cs;

    public MySqlDataWriter(string connectionString) => _cs = connectionString;

    public int Write(IReadOnlyList<DataChange> batch)
    {
        if (batch == null || batch.Count == 0) return 0;

        using var conn = new MySqlConnection(_cs);
        conn.Open();
        using var tx = conn.BeginTransaction();

        int n = 0;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;

        for (int i = 0; i < batch.Count; i++)
        {
            var c = batch[i];
            cmd.Parameters.Clear();

            switch (c.Kind)
            {
                case DataChangeKind.UpsertPlayer:
                    // level/exp 归 UpdateProgress 管，这里不能覆盖（资产缓存里的进度可能比库旧）
                    cmd.CommandText = @"
INSERT INTO player (id, accountId, name, job, level, exp, hp, maxHp, mp, maxMp, ucoin, mapId, posX, posZ, updatedAt)
VALUES (@id, @acc, @name, @job, @lv, @exp, @hp, @mhp, @mp, @mmp, @coin, @map, @x, @z, @t)
ON DUPLICATE KEY UPDATE
  hp=VALUES(hp), maxHp=VALUES(maxHp),
  mp=VALUES(mp), maxMp=VALUES(maxMp), ucoin=VALUES(ucoin),
  mapId=VALUES(mapId), posX=VALUES(posX), posZ=VALUES(posZ), updatedAt=VALUES(updatedAt)";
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
INSERT INTO item_log (traceId, playerId, op, instanceId, tid, deltaNum, deltaCoin, reason, createdAt)
VALUES (@tr, @pid, @op, @inst, @tid, @dn, @dc, @rs, @t)";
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
                    cmd.CommandText = "UPDATE player SET mapId=@map, posX=@x, posZ=@z, updatedAt=@t WHERE id=@id";
                    cmd.Parameters.AddWithValue("@map", c.MapId);
                    cmd.Parameters.AddWithValue("@x", c.X);
                    cmd.Parameters.AddWithValue("@z", c.Z);
                    cmd.Parameters.AddWithValue("@t", Now());
                    cmd.Parameters.AddWithValue("@id", c.Key);
                    break;

                case DataChangeKind.UpdateProgress:
                    cmd.CommandText = "UPDATE player SET level=@lv, exp=@exp, updatedAt=@t WHERE id=@id";
                    cmd.Parameters.AddWithValue("@lv", c.Level);
                    cmd.Parameters.AddWithValue("@exp", c.Exp);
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
                    continue;
            }

            cmd.ExecuteNonQuery();
            n++;
        }

        tx.Commit();
        return n;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s.Substring(0, max));

    public void Dispose() { }
}
