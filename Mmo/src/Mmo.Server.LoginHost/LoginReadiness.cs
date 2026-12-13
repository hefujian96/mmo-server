using System;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Redis;
using MySqlConnector;

namespace Mmo.Server.LoginHost;

/// <summary>登录所需依赖只由单个后台任务探测。HTTP 请求仅检查最近的结果与时效。</summary>
internal sealed class LoginReadiness : IDisposable
{
    private static readonly string[] Required = { "gateway", "base", "line", "scene", "data" };
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private long _success;

    public LoginReadiness(string connection)
    {
        _loop = Task.Run(() => PollAsync(connection, _stop.Token));
    }

    public bool IsReady()
    {
        long last = Interlocked.Read(ref _success);
        return last != 0 && Environment.TickCount64 - last < 6000 && RedisBus.IsAvailable;
    }

    private static async Task<string> CheckAsync(string connection, CancellationToken ct)
    {
        if (!RedisBus.IsAvailable) return "redis";
        foreach (string service in Required)
            if (!RedisServiceRegistry.TryResolve(service, out _, out _)) return service;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(1500);
        using var conn = new MySqlConnection(connection);
        await conn.OpenAsync(deadline.Token);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT assetVersion FROM player LIMIT 0";
        cmd.CommandTimeout = 1;
        await cmd.ExecuteNonQueryAsync(deadline.Token);
        return null;
    }

    private async Task PollAsync(string connection, CancellationToken ct)
    {
        string previous = "starting";
        while (!ct.IsCancellationRequested)
        {
            string unavailable;
            try { unavailable = await CheckAsync(connection, ct); }
            catch (Exception ex) { unavailable = "mysql/" + ex.GetType().Name; }
            if (ct.IsCancellationRequested) return;
            Interlocked.Exchange(ref _success, unavailable == null ? Environment.TickCount64 : 0);
            if (unavailable != previous)
            {
                if (unavailable == null) Log.Info("[ready] login ready");
                else Log.Warn($"[ready] login unavailable dependency={unavailable}");
                previous = unavailable;
            }
            try { await Task.Delay(2000, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_loop.Wait(3000)) _stop.Dispose();
    }
}
