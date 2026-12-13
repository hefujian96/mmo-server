using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MySqlConnector;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Protocol;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using ProtoBuf;

namespace Mmo.Server.Global;

// =====================================================================
//  内存模型（三个服务共用）
// =====================================================================

public sealed class Guild
{
    public long Id;
    public string Name;
    public int Level = 1;
    public long LeaderPid;
    public readonly List<GuildMember> Members = new();
    public string Notice = "";

    /// <summary>公会经验（预留玩法，DB 列已有）。</summary>
    public long Exp;

    /// <summary>成员数（= Members.Count，DB 冗余列，用于人数上限与展示）。</summary>
    public int MemberCount;

    /// <summary>深拷贝快照（异步持久化时用，避免与 actor 的后续修改竞争）。</summary>
    public Guild Clone()
    {
        var g = new Guild
        {
            Id = Id,
            Name = Name,
            Level = Level,
            LeaderPid = LeaderPid,
            Notice = Notice,
            Exp = Exp,
            MemberCount = Members.Count,
        };

        foreach (var m in Members)
        {
            g.Members.Add(new GuildMember
            {
                PlayerId = m.PlayerId,
                Name = m.Name,
                Position = m.Position,
                Contribution = m.Contribution,
                JoinAt = m.JoinAt,
            });
        }

        return g;
    }

}

public sealed class GuildMember
{
    public long PlayerId;
    public string Name;
    public byte Position;      // 0 成员 1 副会长 2 会长
    public long Contribution;
    public long JoinAt;
}

/// <summary>入会申请（DB 表 guild_apply）。</summary>
public sealed class GuildApply
{
    public long GuildId;
    public long PlayerId;
    public string Name = "";
    public int Level;
    public long CreatedAt;
}

/// <summary>好友申请（DB 表 friend_apply）。</summary>
public sealed class FriendApply
{
    public long PlayerId;
    public long TargetPid;
    public string Name = "";
    public long CreatedAt;
}

public sealed class Auction
{
    public long Id;
    public long SellerPid;
    public long InstanceId;
    public int Tid;
    public int Num;

    /// <summary>一口价：售价；竞价：起拍价。</summary>
    public long Price;

    public byte Status;        // 0 在售 1 已售 2 下架 3 过期
    public long ExpireAt;      // 一口价：下架时间；竞价：结束时间

    // ---- 竞价（mode=1）----
    public byte Mode;          // 0 一口价 1 竞价
    public long BuyoutPrice;   // 一口价（0 = 没有）
    public long CurBid;        // 当前最高价（对应金币已从出价人扣除/冻结）
    public long CurBidder;     // 当前最高出价人（0 = 无人出价）
    public int BidCount;

    /// <summary>快照（异步持久化用，避免与 actor 的后续修改竞争）。</summary>
    public Auction Clone() => new()
    {
        Id = Id, SellerPid = SellerPid, InstanceId = InstanceId, Tid = Tid,
        Num = Num, Price = Price, Status = Status, ExpireAt = ExpireAt,
        Mode = Mode, BuyoutPrice = BuyoutPrice, CurBid = CurBid,
        CurBidder = CurBidder, BidCount = BidCount,
    };
}

public sealed class Mail
{
    public long Id;
    public long ToPid;
    public long FromPid;
    public string Title;
    public string Content;
    public long Coin;
    public int ItemTid;
    public int ItemNum;
    public long InstanceId;
    public byte Status;        // 0 未读 1 已读 2 已领
    public long CreatedAt;
    public long ExpireAt;

    /// <summary>快照（异步持久化用）。</summary>
    public TradeMailWrite ToWrite() => new()
    {
        // TradeMailWrite 反序列化缺省值为空串，首次持久化与恢复时必须得到相同的字节摘要。
        Id = Id, ToPid = ToPid, FromPid = FromPid, Title = Title ?? "", Content = Content ?? "",
        CreatedAt = CreatedAt, ExpireAt = ExpireAt,
        Attachment = new MailAttachment(Coin, ItemTid, ItemNum, InstanceId).Encode()
    };

    public Mail Clone() => new()
    {
        Id = Id, ToPid = ToPid, FromPid = FromPid, Title = Title, Content = Content,
        Coin = Coin, ItemTid = ItemTid, ItemNum = ItemNum, InstanceId = InstanceId,
        Status = Status, CreatedAt = CreatedAt, ExpireAt = ExpireAt,
    };
}

public sealed class ChatLineRec
{
    public long FromPid;
    public string FromName = "";
    public byte Channel;
    public string Content = "";
    public long CreatedAt;
}

// =====================================================================
//  RPC 辅助
// =====================================================================

/// <summary>
/// 全局服务的 RPC 辅助：反序列化请求 → 调 handler → 序列化响应。
/// <para>三个服务共用，避免每个类重复写一遍。</para>
/// </summary>
public static class GlobalRpc
{
    /// <summary>从 OpId 里取调用者玩家 id（约定 <c>pid:123|acc:45|trace:xxx</c>）。</summary>
    public static long PidOf(RpcEnvelope env) => RpcCodec.PidOf(env.OpId);

    public static T Deserialize<T>(byte[] payload) where T : class, IMessage, new()
    {
        if (payload == null || payload.Length == 0) return new T();
        using var ms = new MemoryStream(payload);
        return Serializer.Deserialize<T>(ms);
    }

    /// <summary>序列化复用缓冲（线程静态，编码不嵌套）。</summary>
    [ThreadStatic] private static MemoryStream _serMs;

    public static byte[] Serialize(IMessage msg)
    {
        if (msg == null) return Array.Empty<byte>();

        var ms = _serMs ??= new MemoryStream(256);
        ms.Position = 0;
        ms.SetLength(0);
        Serializer.Serialize(ms, msg);

        int len = (int)ms.Length;
        if (len == 0) return Array.Empty<byte>();

        var buf = new byte[len];
        Buffer.BlockCopy(ms.GetBuffer(), 0, buf, 0, len);
        return buf;
    }

    /// <summary>异步版本：handler 内部会投递到单线程 actor 并 await 结果。</summary>
    public static async System.Threading.Tasks.Task<RpcEnvelope> HandleAsync<T>(
        RpcEnvelope env, Func<long, T, System.Threading.Tasks.Task<IMessage>> handler)
        where T : class, IMessage, new()
    {
        long pid = PidOf(env);
        var req = Deserialize<T>(env.Payload);

        try
        {
            var resp = await handler(pid, req).ConfigureAwait(false);
            return new RpcEnvelope { Code = 0, Payload = Serialize(resp) };
        }
        catch (Exception ex)
        {
            Log.Error("[global] handler failed (async)", ex);
            return new RpcEnvelope { Code = 500, Error = ex.Message };
        }
    }

    /// <summary>标准包装：解析请求 → 执行 → 包成 RpcEnvelope。</summary>
    public static RpcEnvelope Handle<T>(RpcEnvelope env, Func<long, T, IMessage> handler)
        where T : class, IMessage, new()
    {
        long pid = PidOf(env);
        var req = Deserialize<T>(env.Payload);

        try
        {
            var resp = handler(pid, req);
            return new RpcEnvelope { Code = 0, Payload = Serialize(resp) };
        }
        catch (Exception ex)
        {
            Log.Error("[global] handler failed", ex);
            return new RpcEnvelope { Code = 500, Error = ex.Message };
        }
    }
}

// =====================================================================
//  持久化（Center 用公会表；Trade 用拍卖/邮件表）
// =====================================================================

/// <summary>
/// 全局服务的 DB 访问。**每个服务只用自己的那部分**：
/// Center 用公会，Trade 用拍卖/邮件。拆进程后它们连不同的库也没问题。
/// </summary>
public sealed class GlobalDb
{
    private readonly string _cs;

    public GlobalDb(string connectionString) => _cs = connectionString;

    private MySqlConnection Open()
    {
        var c = new MySqlConnection(_cs);
        c.Open();
        return c;
    }

    // ---------------- 公会（Center） ----------------

    public void LoadGuilds(Dictionary<long, Guild> guilds, Dictionary<long, long> playerGuild, out long nextId)
    {
        nextId = 1;

        try
        {
            using var conn = Open();

            using (var cmd = conn.CreateCommand())
            {
                // 包 1：notice / exp / memberCnt 三列一直存在但之前从没读写过
                cmd.CommandText = "SELECT id,name,level,leaderPid,notice,exp,memberCnt FROM guild";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var g = new Guild
                    {
                        Id = r.GetInt64(0),
                        Name = r.GetString(1),
                        Level = r.GetInt32(2),
                        LeaderPid = r.GetInt64(3),
                        Notice = r.IsDBNull(4) ? "" : r.GetString(4),
                        Exp = r.IsDBNull(5) ? 0 : r.GetInt64(5),
                        MemberCount = r.IsDBNull(6) ? 0 : r.GetInt32(6),
                    };
                    guilds[g.Id] = g;
                    nextId = Math.Max(nextId, g.Id + 1);
                }
            }

            foreach (var g in guilds.Values)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT pid,name,position,contribution,joinAt FROM guild_member WHERE gid=@g";
                cmd.Parameters.AddWithValue("@g", g.Id);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    g.Members.Add(new GuildMember
                    {
                        PlayerId = r.GetInt64(0),
                        Name = r.GetString(1),
                        Position = r.GetByte(2),
                        Contribution = r.GetInt64(3),
                        JoinAt = r.IsDBNull(4) ? 0 : r.GetInt64(4),
                    });
                    playerGuild[r.GetInt64(0)] = g.Id;
                }

                // 内存里以成员表为准（DB 的 memberCnt 只作展示冗余，避免自增漂移）
                g.MemberCount = g.Members.Count;
            }

            Log.Info($"[center] 载入 {guilds.Count} 个公会（成员 {playerGuild.Count} 人）");
        }
        catch (Exception ex)
        {
            Log.Warn($"[center] 载入公会失败（可能是首次启动）：{ex.Message}");
        }
    }

    /// <summary>只写公会主表（不再整表重写成员）。</summary>
    public void SaveGuildMeta(Guild g)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO guild (id,name,level,leaderPid,notice,exp,memberCnt,createdAt)
VALUES (@id,@n,@l,@lp,@no,@e,@mc,@t)
ON DUPLICATE KEY UPDATE name=VALUES(name), level=VALUES(level), leaderPid=VALUES(leaderPid),
  notice=VALUES(notice), exp=VALUES(exp), memberCnt=VALUES(memberCnt)";
            cmd.Parameters.AddWithValue("@id", g.Id);
            cmd.Parameters.AddWithValue("@n", g.Name);
            cmd.Parameters.AddWithValue("@l", g.Level);
            cmd.Parameters.AddWithValue("@lp", g.LeaderPid);
            cmd.Parameters.AddWithValue("@no", g.Notice ?? "");
            cmd.Parameters.AddWithValue("@e", g.Exp);
            cmd.Parameters.AddWithValue("@mc", g.MemberCount);
            cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] SaveGuildMeta 失败：{ex.Message}"); }
    }

    /// <summary>增量：加一个成员（1 条 SQL，不再整表重写）。</summary>
    public void AddGuildMember(long gid, GuildMember m)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO guild_member (gid,pid,name,position,contribution,joinAt)
VALUES (@g,@p,@n,@s,@c,@j)
ON DUPLICATE KEY UPDATE name=VALUES(name), position=VALUES(position)";
            cmd.Parameters.AddWithValue("@g", gid);
            cmd.Parameters.AddWithValue("@p", m.PlayerId);
            cmd.Parameters.AddWithValue("@n", m.Name ?? "");
            cmd.Parameters.AddWithValue("@s", m.Position);
            cmd.Parameters.AddWithValue("@c", m.Contribution);
            cmd.Parameters.AddWithValue("@j", m.JoinAt == 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : m.JoinAt);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] AddGuildMember 失败 gid={gid} pid={m.PlayerId}：{ex.Message}"); }
    }

    public void RemoveGuildMember(long gid, long pid)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM guild_member WHERE gid=@g AND pid=@p";
            cmd.Parameters.AddWithValue("@g", gid);
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] RemoveGuildMember 失败 gid={gid} pid={pid}：{ex.Message}"); }
    }

    public void UpdateGuildMemberPosition(long gid, long pid, byte position)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE guild_member SET position=@s WHERE gid=@g AND pid=@p";
            cmd.Parameters.AddWithValue("@s", position);
            cmd.Parameters.AddWithValue("@g", gid);
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] UpdateGuildMemberPosition 失败：{ex.Message}"); }
    }

    public void DeleteGuild(long gid)
    {
        try
        {
            using var conn = Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM guild_member WHERE gid=@g";
                cmd.Parameters.AddWithValue("@g", gid);
                cmd.ExecuteNonQuery();
            }

            using (var cmd2 = conn.CreateCommand())
            {
                cmd2.CommandText = "DELETE FROM guild_apply WHERE gid=@g";
                cmd2.Parameters.AddWithValue("@g", gid);
                cmd2.ExecuteNonQuery();
            }

            using var cmd3 = conn.CreateCommand();
            cmd3.CommandText = "DELETE FROM guild WHERE id=@g";
            cmd3.Parameters.AddWithValue("@g", gid);
            cmd3.ExecuteNonQuery();
        }
        catch { }
    }

    // ---------------- 入会申请（Center） ----------------

    public List<GuildApply> LoadGuildApplies()
    {
        var list = new List<GuildApply>();

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT gid,pid,name,level,createdAt FROM guild_apply";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new GuildApply
                {
                    GuildId = r.GetInt64(0),
                    PlayerId = r.GetInt64(1),
                    Name = r.IsDBNull(2) ? "" : r.GetString(2),
                    Level = r.IsDBNull(3) ? 0 : r.GetInt32(3),
                    CreatedAt = r.IsDBNull(4) ? 0 : r.GetInt64(4),
                });
            }
        }
        catch (Exception ex) { Log.Warn($"[center] 载入入会申请失败：{ex.Message}"); }

        return list;
    }

    public void SaveGuildApply(GuildApply a)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO guild_apply (gid,pid,name,level,createdAt) VALUES (@g,@p,@n,@l,@t)
ON DUPLICATE KEY UPDATE name=VALUES(name), level=VALUES(level)";
            cmd.Parameters.AddWithValue("@g", a.GuildId);
            cmd.Parameters.AddWithValue("@p", a.PlayerId);
            cmd.Parameters.AddWithValue("@n", a.Name ?? "");
            cmd.Parameters.AddWithValue("@l", a.Level);
            cmd.Parameters.AddWithValue("@t", a.CreatedAt);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] SaveGuildApply 失败：{ex.Message}"); }
    }

    public void DeleteGuildApply(long gid, long pid)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM guild_apply WHERE gid=@g AND pid=@p";
            cmd.Parameters.AddWithValue("@g", gid);
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] DeleteGuildApply 失败：{ex.Message}"); }
    }

    // ---------------- 好友（Center） ----------------

    public void LoadFriends(Dictionary<long, HashSet<long>> friends)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT pid,friendPid FROM friend";

            int n = 0;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long pid = r.GetInt64(0), fid = r.GetInt64(1);
                if (!friends.TryGetValue(pid, out var set))
                {
                    set = new HashSet<long>();
                    friends[pid] = set;
                }
                set.Add(fid);
                n++;
            }

            Log.Info($"[center] 载入好友关系 {n} 条");
        }
        catch (Exception ex)
        {
            Log.Warn($"[center] 载入好友失败（可能是首次启动）：{ex.Message}");
        }
    }

    public void AddFriendDb(long pid, long friendPid)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO friend (pid,friendPid,createdAt) VALUES (@p,@f,@t) ON DUPLICATE KEY UPDATE createdAt=createdAt";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@f", friendPid);
            cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] AddFriend 失败 {pid}->{friendPid}：{ex.Message}"); }
    }

    public void RemoveFriendDb(long pid, long friendPid)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM friend WHERE pid=@p AND friendPid=@f";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@f", friendPid);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] RemoveFriend 失败：{ex.Message}"); }
    }

    // ---------------- 好友申请（Center） ----------------

    public List<FriendApply> LoadFriendApplies()
    {
        var list = new List<FriendApply>();

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT pid,targetPid,name,createdAt FROM friend_apply";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new FriendApply
                {
                    PlayerId = r.GetInt64(0),
                    TargetPid = r.GetInt64(1),
                    Name = r.IsDBNull(2) ? "" : r.GetString(2),
                    CreatedAt = r.IsDBNull(3) ? 0 : r.GetInt64(3),
                });
            }
        }
        catch (Exception ex) { Log.Warn($"[center] 载入好友申请失败：{ex.Message}"); }

        return list;
    }

    public void SaveFriendApply(FriendApply a)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO friend_apply (pid,targetPid,name,createdAt) VALUES (@p,@t,@n,@c)
ON DUPLICATE KEY UPDATE name=VALUES(name)";
            cmd.Parameters.AddWithValue("@p", a.PlayerId);
            cmd.Parameters.AddWithValue("@t", a.TargetPid);
            cmd.Parameters.AddWithValue("@n", a.Name ?? "");
            cmd.Parameters.AddWithValue("@c", a.CreatedAt);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] SaveFriendApply 失败：{ex.Message}"); }
    }

    public void DeleteFriendApply(long pid, long targetPid)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM friend_apply WHERE pid=@p AND targetPid=@t";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@t", targetPid);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] DeleteFriendApply 失败：{ex.Message}"); }
    }

    // ---------------- 好友备注 / 社交黑名单（P1） ----------------

    public void LoadFriendRemarks(Dictionary<long, Dictionary<long, string>> remarks)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT pid,friendPid,remark FROM friend_remark";

            int n = 0;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long pid = r.GetInt64(0), fid = r.GetInt64(1);
                string remark = r.IsDBNull(2) ? "" : r.GetString(2);

                if (!remarks.TryGetValue(pid, out var d))
                {
                    d = new Dictionary<long, string>();
                    remarks[pid] = d;
                }

                d[fid] = remark;
                n++;
            }

            if (n > 0) Log.Info($"[center] 载入好友备注 {n} 条");
        }
        catch (Exception ex) { Log.Warn($"[center] 载入好友备注失败：{ex.Message}"); }
    }

    public void SaveFriendRemark(long pid, long friendPid, string remark)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();

            if (string.IsNullOrEmpty(remark))
            {
                cmd.CommandText = "DELETE FROM friend_remark WHERE pid=@p AND friendPid=@f";
            }
            else
            {
                cmd.CommandText = @"INSERT INTO friend_remark (pid,friendPid,remark,updatedAt) VALUES (@p,@f,@r,@t)
ON DUPLICATE KEY UPDATE remark=VALUES(remark), updatedAt=VALUES(updatedAt)";
                cmd.Parameters.AddWithValue("@r", remark);
                cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }

            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@f", friendPid);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] SaveFriendRemark 失败：{ex.Message}"); }
    }

    public void LoadSocialBlocks(Dictionary<long, HashSet<long>> blocks)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT pid,targetPid FROM social_block";

            int n = 0;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long pid = r.GetInt64(0), target = r.GetInt64(1);

                if (!blocks.TryGetValue(pid, out var set))
                {
                    set = new HashSet<long>();
                    blocks[pid] = set;
                }

                set.Add(target);
                n++;
            }

            if (n > 0) Log.Info($"[center] 载入社交黑名单 {n} 条");
        }
        catch (Exception ex) { Log.Warn($"[center] 载入社交黑名单失败：{ex.Message}"); }
    }

    public void AddSocialBlockDb(long pid, long targetPid)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO social_block (pid,targetPid,createdAt) VALUES (@p,@t,@c)
ON DUPLICATE KEY UPDATE createdAt=createdAt";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@t", targetPid);
            cmd.Parameters.AddWithValue("@c", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] AddSocialBlock 失败：{ex.Message}"); }
    }

    public void RemoveSocialBlockDb(long pid, long targetPid)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM social_block WHERE pid=@p AND targetPid=@t";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@t", targetPid);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[center] RemoveSocialBlock 失败：{ex.Message}"); }
    }

    // ---------------- 拍卖（Trade） ----------------

    /// <summary>启动加载在售/历史拍卖（最多 2 万条，避免大表拖慢启动）。</summary>
    public List<Auction> LoadAuctions(int limit = 20_000)
    {
        var list = new List<Auction>();

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT id,sellerPid,instanceId,tid,num,price,status,expireAt,mode,buyoutPrice,curBid,curBidder,bidCount
FROM auction WHERE status=0 OR id >= (SELECT COALESCE(MAX(id),0) FROM auction) - @window ORDER BY id DESC";
            cmd.Parameters.AddWithValue("@window", Math.Max(1, limit));

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new Auction
                {
                    Id = r.GetInt64(0),
                    SellerPid = r.GetInt64(1),
                    InstanceId = r.GetInt64(2),
                    Tid = r.GetInt32(3),
                    Num = r.GetInt32(4),
                    Price = r.GetInt64(5),
                    Status = r.GetByte(6),
                    ExpireAt = r.GetInt64(7),
                    Mode = r.GetByte(8),
                    BuyoutPrice = r.GetInt64(9),
                    CurBid = r.GetInt64(10),
                    CurBidder = r.GetInt64(11),
                    BidCount = r.GetInt32(12),
                });
            }

            Log.Info($"[trade] 载入拍卖 {list.Count} 条");
        }
        catch (Exception ex) { throw new InvalidOperationException("拍卖恢复失败，停止启动以保护已有订单", ex); }

        return list;
    }

    /// <summary>仅新增拍品，主键冲突不得覆盖已售记录。返回 false 表示落库失败（调用方要计数并记 Error，不能静默）。</summary>
    public bool SaveAuction(Auction a)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO auction (id,sellerPid,instanceId,tid,num,price,itemBucket,status,expireAt,createdAt,mode,buyoutPrice,curBid,curBidder,bidCount)
VALUES (@id,@s,@i,@t,@n,@p,@b,@st,@e,@c,@m,@bp,@cb,@cbd,@bc)";
            cmd.Parameters.AddWithValue("@id", a.Id);
            cmd.Parameters.AddWithValue("@s", a.SellerPid);
            cmd.Parameters.AddWithValue("@i", a.InstanceId);
            cmd.Parameters.AddWithValue("@t", a.Tid);
            cmd.Parameters.AddWithValue("@n", a.Num);
            cmd.Parameters.AddWithValue("@p", a.Price);
            cmd.Parameters.AddWithValue("@b", (byte)(a.Tid % 16));
            cmd.Parameters.AddWithValue("@st", a.Status);
            cmd.Parameters.AddWithValue("@e", a.ExpireAt);
            cmd.Parameters.AddWithValue("@c", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("@m", a.Mode);
            cmd.Parameters.AddWithValue("@bp", a.BuyoutPrice);
            cmd.Parameters.AddWithValue("@cb", a.CurBid);
            cmd.Parameters.AddWithValue("@cbd", a.CurBidder);
            cmd.Parameters.AddWithValue("@bc", a.BidCount);
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[trade] SaveAuction 失败 id={a.Id}", ex);
            return false;
        }
    }

    // ---------------- 邮件（Trade） ----------------

    /// <summary>恢复未过期的待领取邮件，并保留最近 ID 窗口以恢复序号。</summary>
    public List<Mail> LoadMails(int limit = 50_000)
    {
        var list = new List<Mail>();

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT id,toPid,fromPid,title,content,status,expireAt,createdAt,attachment
FROM mail WHERE (status<>2 AND (expireAt=0 OR expireAt>UNIX_TIMESTAMP()))
OR id >= (SELECT COALESCE(MAX(id),0) FROM mail) - @window ORDER BY id DESC";
            cmd.Parameters.AddWithValue("@window", Math.Max(1, limit));

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var attachment = MailAttachment.Decode(r.IsDBNull(8) ? null : (byte[])r.GetValue(8));
                list.Add(new Mail
                {
                    Coin = attachment.Coin, ItemTid = attachment.Tid,
                    ItemNum = attachment.Num, InstanceId = attachment.InstanceId,
                    Id = r.GetInt64(0),
                    ToPid = r.GetInt64(1),
                    FromPid = r.GetInt64(2),
                    Title = r.IsDBNull(3) ? "" : r.GetString(3),
                    Content = r.IsDBNull(4) ? "" : r.GetString(4),
                    Status = r.GetByte(5),
                    ExpireAt = r.GetInt64(6),
                    CreatedAt = r.GetInt64(7),
                });
            }

            Log.Info($"[trade] 载入邮件 {list.Count} 条");
        }
        catch (Exception ex) { throw new InvalidOperationException("邮件恢复失败，停止启动以保护已有附件", ex); }

        return list;
    }

    /// <summary>拍品状态和关联邮件在一个事务内提交。版本冲突时不生成邮件。</summary>
    public bool TransitionAuction(Auction next, int previousBidCount, params Mail[] mails)
    {
        if (next.Status is not (1 or 2 or 3) || mails?.Length != (next.Status == 1 ? 2 : 1)) return false;
        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"UPDATE auction SET status=@status,curBid=@bid,curBidder=@bidder,bidCount=@count,
deliveryTracked=1,sellerMailId=@sellerMail,buyerMailId=@buyerMail,
buyerPid=@buyer WHERE id=@id AND sellerPid=@seller AND instanceId=@item AND mode=@mode
AND status=0 AND bidCount=@previous";
            cmd.Parameters.AddWithValue("@id", next.Id);
            cmd.Parameters.AddWithValue("@seller", next.SellerPid);
            cmd.Parameters.AddWithValue("@item", next.InstanceId);
            cmd.Parameters.AddWithValue("@mode", next.Mode);
            cmd.Parameters.AddWithValue("@sellerMail", mails[0].Id);
            cmd.Parameters.AddWithValue("@buyerMail", next.Status == 1 ? mails[1].Id : (long?)null);
            cmd.Parameters.AddWithValue("@status", next.Status);
            cmd.Parameters.AddWithValue("@bid", next.CurBid);
            cmd.Parameters.AddWithValue("@bidder", next.CurBidder);
            cmd.Parameters.AddWithValue("@buyer", next.Status == 1 ? next.CurBidder : 0);
            cmd.Parameters.AddWithValue("@count", next.BidCount);
            cmd.Parameters.AddWithValue("@previous", previousBidCount);
            if (cmd.ExecuteNonQuery() != 1) return false;
            foreach (var mail in mails) WriteMail(cmd, mail, updateStatus: false);
            tx.Commit();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[trade] 拍品状态写入未确认 id={next.Id}", ex);
            return false;
        }
    }

    private static void WriteMail(MySqlCommand cmd, Mail m, bool updateStatus)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = @"INSERT INTO mail (id,toPid,fromPid,title,content,status,expireAt,createdAt,attachment)
VALUES (@id,@to,@from,@t,@c,@s,@e,@ca,@attachment)";
        if (updateStatus) cmd.CommandText += " ON DUPLICATE KEY UPDATE status=GREATEST(status,VALUES(status))";
        cmd.Parameters.AddWithValue("@attachment", m.ToWrite().Attachment);
        cmd.Parameters.AddWithValue("@id", m.Id);
        cmd.Parameters.AddWithValue("@to", m.ToPid);
        cmd.Parameters.AddWithValue("@from", m.FromPid);
        cmd.Parameters.AddWithValue("@t", m.Title);
        cmd.Parameters.AddWithValue("@c", m.Content);
        cmd.Parameters.AddWithValue("@s", m.Status);
        cmd.Parameters.AddWithValue("@e", m.ExpireAt);
        cmd.Parameters.AddWithValue("@ca", m.CreatedAt);
        cmd.ExecuteNonQuery();
    }

    /// <summary>写邮件。返回 false 表示落库失败。</summary>
    public bool SaveMail(Mail m)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            WriteMail(cmd, m, updateStatus: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[trade] SaveMail 失败 id={m.Id}", ex);
            return false;
        }
    }

    /// <summary>一键领取：一条 SQL 把所有勾选的邮件标记为已领（属于同一玩家才生效）。</summary>
    public bool MarkMailsClaimed(long toPid, long[] ids)
    {
        if (ids == null || ids.Length == 0) return true;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();

            var sb = new System.Text.StringBuilder(ids.Length * 12 + 64);
            sb.Append("UPDATE mail SET status=2 WHERE toPid=@p AND status<>2 AND id IN (");

            for (int i = 0; i < ids.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("@i").Append(i);
                cmd.Parameters.AddWithValue("@i" + i, ids[i]);
            }

            sb.Append(')');
            cmd.CommandText = sb.ToString();
            cmd.Parameters.AddWithValue("@p", toPid);
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[trade] MarkMailsClaimed 失败 pid={toPid} n={ids.Length}", ex);
            return false;
        }
    }
}
