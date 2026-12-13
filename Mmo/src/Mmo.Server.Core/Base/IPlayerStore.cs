using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;

namespace Mmo.Server.Core.Base;

/// <summary>
/// 玩家数据仓库接口（**只读**；写入统一走 DataService）。
/// <para>
/// 唯一实现是 <see cref="MySqlPlayerStore"/>：玩家数据只落 MySQL，不提供文件存储。
/// 业务只依赖本接口，换实现不影响 BaseService。
/// </para>
/// </summary>
public interface IPlayerStore : IDisposable
{
    AccountRecord GetOrCreateAccount(string name, out bool created);

    PlayerRecord GetOrCreatePlayer(long accountId);

    List<PlayerRecord> GetPlayersOfAccount(long accountId);

    PlayerRecord GetPlayer(long playerId);

    PlayerRecord GetPlayerOfAccount(long accountId);

    int PlayerCount { get; }

    int AccountCount { get; }

    // ------------------------------------------------------------------
    //  每日标记（签到 / 每日首登）
    //  表：player_daily(pid, dayKey)，主键 (pid, dayKey)
    // ------------------------------------------------------------------

    /// <summary>标记某个每日 key。返回 1 = 首次成功，0 = 今天已标记过，-1 = 存储失败。</summary>
    int TryMarkDaily(long playerId, string dayKey);

    /// <summary>统计以某个前缀开头的每日记录数（例如本月签到天数用 "202612"）。</summary>
    int CountDaily(long playerId, string prefix);

    /// <summary>撤销某个每日标记（发奖失败时回滚，让玩家可以重试）。</summary>
    bool UnmarkDaily(long playerId, string dayKey);

    // ------------------------------------------------------------------
    //  异步查询
    //
    //  默认实现退化为同步调用；MySqlPlayerStore 用真正的 *Async ADO 覆盖它们。
    //
    //  为什么要异步：同步查库会阻塞线程池线程，高并发登录时线程池被吃光，
    //  连 accept 的续体都排不上队 → 端口 backlog 溢出 → 内核回 RST。
    // ------------------------------------------------------------------

    Task<(AccountRecord rec, bool created)> GetOrCreateAccountAsync(string name)
    {
        var rec = GetOrCreateAccount(name, out bool created);
        return Task.FromResult((rec, created));
    }

    Task<PlayerRecord> GetOrCreatePlayerAsync(long accountId)
        => Task.FromResult(GetOrCreatePlayer(accountId));

    Task<List<PlayerRecord>> GetPlayersOfAccountAsync(long accountId)
        => Task.FromResult(GetPlayersOfAccount(accountId));

    Task<PlayerRecord> GetPlayerAsync(long playerId)
        => Task.FromResult(GetPlayer(playerId));

    Task<PlayerRecord> GetPlayerOfAccountAsync(long accountId)
        => Task.FromResult(GetPlayerOfAccount(accountId));

    /// <summary>实现名，用于日志。</summary>
    string Kind { get; }
}

/// <summary>
/// 存储工厂：只创建 MySQL 实现。
/// <para>
/// MySQL 不可用时抛异常，由宿主记录错误并以非 0 退出码终止——本项目不做文件兜底。
/// </para>
/// </summary>
public static class StoreFactory
{
    public static IPlayerStore Create(string mysqlConnectionString)
    {
        if (string.IsNullOrWhiteSpace(mysqlConnectionString))
            throw new InvalidOperationException("[store] 未配置 MySQL 连接串（MMO_MYSQL）");

        if (!MySqlPlayerStore.Test(mysqlConnectionString, out string err))
            throw new InvalidOperationException($"[store] MySQL 不可用：{err}");

        Log.Info($"[store] 使用 MySQL：{MySqlPlayerStore.SafeDescription(mysqlConnectionString)}");
        return new MySqlPlayerStore(mysqlConnectionString);
    }
}
