using System;
using System.Collections.Generic;
using MySqlConnector;
using Mmo.Game.Items;

namespace Mmo.Server.Data;

/// <summary>
/// 玩家长期数据的读入口（写入口是 <see cref="DataService"/>）。
/// <para>
/// 读：直接查库（M3 规模小，够用；M4 再考虑缓存）。
/// 写：一律走 DataService，分级/批量/背压都在那边。
/// </para>
/// </summary>
public sealed class PlayerDataRepository
{
    private readonly string _cs;
    private readonly ItemConfig _items;

    public PlayerDataRepository(string connectionString, ItemConfig items)
    {
        _cs = connectionString;
        _items = items;
    }

    private MySqlConnection Open() => new MySqlConnection(_cs);

    /// <summary>读一个玩家的完整数据（含背包与装备）。</summary>
    public PlayerData Load(long playerId)
    {
        using var conn = Open();
        conn.Open();

        PlayerData p = null;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
SELECT id, accountId, name, job, level, exp, hp, maxHp, mp, maxMp, ucoin, mapId, posX, posZ
FROM player WHERE id=@id LIMIT 1";
            cmd.Parameters.AddWithValue("@id", playerId);

            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;

            p = new PlayerData
            {
                PlayerId = r.GetInt64(0),
                AccountId = r.GetInt64(1),
                Name = r.GetString(2),
                Job = r.GetInt32(3),
                Level = r.GetInt32(4),
                Exp = r.GetInt64(5),
                Hp = r.GetInt32(6),
                MaxHp = r.GetInt32(7),
                Mp = r.GetInt32(8),
                MaxMp = r.GetInt32(9),
                Coin = r.GetInt64(10),
                MapId = r.GetInt32(11),
                X = r.GetFloat(12),
                Z = r.GetFloat(13),
            };
        }

        LoadItems(conn, p);
        p.ApplyEquipStats(_items);
        return p;
    }

    private void LoadItems(MySqlConnection conn, PlayerData p)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, tid, num, strengthen, bound, affixes FROM item_instance WHERE ownerId=@o";
        cmd.Parameters.AddWithValue("@o", p.PlayerId);

        var loaded = new List<ItemInstance>();

        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                loaded.Add(new ItemInstance
                {
                    Id = r.GetInt64(0),
                    Tid = r.GetInt32(1),
                    Num = r.GetInt32(2),
                    Strengthen = r.GetInt32(3),
                    Bound = r.GetBoolean(4),
                    Affixes = r.IsDBNull(5) ? null : (byte[])r.GetValue(5),
                });
            }
        }

        // 装备位：M3 用 player.equippedWeapon 不够，改成"把带 slot 的物品放装备栏"
        // 简化：存在 item_instance 里的都先进背包，装备信息由 PlayerData.Equip 维护
        // （M3 的装备持久化见 SaveEquip，用 slot 编码在 strengthen 高 4 位暂存不可靠，
        //   所以这里加一张 player_equip 表）
        foreach (var it in loaded)
        {
            var def = _items?.Get(it.Tid);
            if (def != null && def.Type == ItemType.Equip) { /* 先入背包，等 player_equip 表 */ }
            p.Bag.Restore(it);
        }

        // 读装备表
        try
        {
            using var eq = conn.CreateCommand();
            eq.CommandText = "SELECT slot, instanceId FROM player_equip WHERE playerId=@p";
            eq.Parameters.AddWithValue("@p", p.PlayerId);

            using var r2 = eq.ExecuteReader();
            while (r2.Read())
            {
                byte slot = r2.GetByte(0);
                long instId = r2.GetInt64(1);

                var item = p.Bag.Get(instId);
                if (item == null) continue;

                p.Bag.RemoveAll(instId);
                p.Equip[(EquipSlot)slot] = item;
            }
        }
        catch (MySqlException)
        {
            // 表还没建（首次升级）——忽略
        }
    }

    /// <summary>把玩家数据翻译成一批变更（供 DataService 使用）。</summary>
    public List<DataChange> BuildChanges(PlayerData p)
    {
        var list = new List<DataChange>
        {
            DataChange.ForPlayer(p),
        };

        foreach (var it in p.Bag.All)
            list.Add(DataChange.ForItem(p.PlayerId, it));

        foreach (var kv in p.Equip)
            list.Add(DataChange.ForItem(p.PlayerId, kv.Value));

        return list;
    }

    /// <summary>装备位持久化（urgent）。</summary>
    public void SaveEquip(long playerId, IReadOnlyDictionary<EquipSlot, ItemInstance> equip)
    {
        using var conn = Open();
        conn.Open();
        using var tx = conn.BeginTransaction();

        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM player_equip WHERE playerId=@p";
            del.Parameters.AddWithValue("@p", playerId);
            del.ExecuteNonQuery();
        }

        foreach (var kv in equip)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO player_equip (playerId, slot, instanceId) VALUES (@p,@s,@i)";
            ins.Parameters.AddWithValue("@p", playerId);
            ins.Parameters.AddWithValue("@s", (byte)kv.Key);
            ins.Parameters.AddWithValue("@i", kv.Value.Id);
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }
}
