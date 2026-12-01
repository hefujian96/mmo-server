using System;
using System.Collections.Generic;
using Mmo.Core.Diagnostics;

namespace Mmo.Server.Core.Base;

/// <summary>
/// 玩家数据仓库接口。
/// <para>
/// M1 有两个实现：<see cref="MySqlPlayerStore"/>（正式）与 <see cref="FilePlayerStore"/>（兜底）。
/// M3 换成 DataService 的批量写时，只替换实现，BaseService 不动。
/// </para>
/// </summary>
public interface IPlayerStore : IDisposable
{
    AccountRecord GetOrCreateAccount(string name, out bool created);

    PlayerRecord GetOrCreatePlayer(long accountId);

    List<PlayerRecord> GetPlayersOfAccount(long accountId);

    PlayerRecord GetPlayer(long playerId);

    PlayerRecord GetPlayerOfAccount(long accountId);

    void UpdatePosition(long playerId, int mapId, float x, float z);

    bool AddItem(long playerId, int tid, int num);

    /// <summary>更新等级/经验（M2 打怪升级用）。</summary>
    void UpdateProgress(long playerId, int level, long exp);

    int PlayerCount { get; }

    int AccountCount { get; }

    void Flush();

    /// <summary>实现名，用于日志。</summary>
    string Kind { get; }
}

/// <summary>
/// 存储工厂：优先 MySQL，连不上自动回退文件存储。
/// <para>
/// 为什么要回退：开发/演示环境不一定有库；而且 DB 短暂不可用时至少还能跑起来看日志。
/// </para>
/// </summary>
public static class StoreFactory
{
    public static IPlayerStore Create(string mysqlConnectionString, string filePath)
    {
        if (!string.IsNullOrWhiteSpace(mysqlConnectionString))
        {
            try
            {
                if (MySqlPlayerStore.Test(mysqlConnectionString, out string err))
                {
                    var store = new MySqlPlayerStore(mysqlConnectionString);
                    Log.Info($"[store] 使用 MySQL：{MySqlPlayerStore.SafeDescription(mysqlConnectionString)}");
                    return store;
                }

                Log.Warn($"[store] MySQL 不可用，回退文件存储。原因：{err}");
            }
            catch (Exception ex)
            {
                Log.Warn($"[store] MySQL 初始化失败，回退文件存储：{ex.Message}");
            }
        }

        Log.Info($"[store] 使用文件存储：{filePath}");
        return new FilePlayerStore(filePath);
    }
}
