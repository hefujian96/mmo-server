using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MySqlConnector;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Protocol;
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
        };

        foreach (var m in Members)
        {
            g.Members.Add(new GuildMember
            {
                PlayerId = m.PlayerId,
                Name = m.Name,
                Position = m.Position,
                Contribution = m.Contribution,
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
}

public sealed class Auction
{
    public long Id;
    public long SellerPid;
    public long InstanceId;
    public int Tid;
    public int Num;
    public long Price;
    public byte Status;        // 0 在售 1 已售 2 下架 3 过期
    public long ExpireAt;

    /// <summary>快照（异步持久化用，避免与 actor 的后续修改竞争）。</summary>
    public Auction Clone() => new()
    {
        Id = Id, SellerPid = SellerPid, InstanceId = InstanceId, Tid = Tid,
        Num = Num, Price = Price, Status = Status, ExpireAt = ExpireAt,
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
                cmd.CommandText = "SELECT id,name,level,leaderPid FROM guild";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var g = new Guild
                    {
                        Id = r.GetInt64(0),
                        Name = r.GetString(1),
                        Level = r.GetInt32(2),
                        LeaderPid = r.GetInt64(3),
                    };
                    guilds[g.Id] = g;
                    nextId = Math.Max(nextId, g.Id + 1);
                }
            }

            foreach (var g in guilds.Values)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT pid,name,position,contribution FROM guild_member WHERE gid=@g";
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
                    });
                    playerGuild[r.GetInt64(0)] = g.Id;
                }
            }

            Log.Info($"[center] 载入 {guilds.Count} 个公会");
        }
        catch (Exception ex)
        {
            Log.Warn($"[center] 载入公会失败（可能是首次启动）：{ex.Message}");
        }
    }

    public void SaveGuild(Guild g)
    {
        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO guild (id,name,level,leaderPid,createdAt) VALUES (@id,@n,@l,@lp,@t)
ON DUPLICATE KEY UPDATE name=VALUES(name), level=VALUES(level), leaderPid=VALUES(leaderPid)";
                cmd.Parameters.AddWithValue("@id", g.Id);
                cmd.Parameters.AddWithValue("@n", g.Name);
                cmd.Parameters.AddWithValue("@l", g.Level);
                cmd.Parameters.AddWithValue("@lp", g.LeaderPid);
                cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                cmd.ExecuteNonQuery();
            }

            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM guild_member WHERE gid=@g";
                del.Parameters.AddWithValue("@g", g.Id);
                del.ExecuteNonQuery();
            }

            foreach (var m in g.Members)
            {
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO guild_member (gid,pid,name,position,contribution) VALUES (@g,@p,@n,@s,@c)";
                ins.Parameters.AddWithValue("@g", g.Id);
                ins.Parameters.AddWithValue("@p", m.PlayerId);
                ins.Parameters.AddWithValue("@n", m.Name);
                ins.Parameters.AddWithValue("@s", m.Position);
                ins.Parameters.AddWithValue("@c", m.Contribution);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }
        catch (Exception ex) { Log.Warn($"[center] SaveGuild 失败：{ex.Message}"); }
    }

    public void DeleteGuild(long gid)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM guild WHERE id=@g";
            cmd.Parameters.AddWithValue("@g", gid);
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    // ---------------- 拍卖（Trade） ----------------

    public void SaveAuction(Auction a)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO auction (id,sellerPid,instanceId,tid,num,price,itemBucket,status,expireAt,createdAt)
VALUES (@id,@s,@i,@t,@n,@p,@b,@st,@e,@c)
ON DUPLICATE KEY UPDATE status=VALUES(status), price=VALUES(price)";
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
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[trade] SaveAuction 失败：{ex.Message}"); }
    }

    // ---------------- 邮件（Trade） ----------------

    public void SaveMail(Mail m)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO mail (id,toPid,fromPid,title,content,status,expireAt,createdAt)
VALUES (@id,@to,@from,@t,@c,@s,@e,@ca)
ON DUPLICATE KEY UPDATE status=VALUES(status)";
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
        catch (Exception ex) { Log.Warn($"[trade] SaveMail 失败：{ex.Message}"); }
    }
}
