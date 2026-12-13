using System;
using System.Threading;

namespace Mmo.Shared.Common;

/// <summary>
/// 环境配置统一入口：连接串/密钥都从这里取。
/// <para>
/// 生产环境**必须**通过环境变量注入；未注入时回退到内置开发连接串并打印一次警告，
/// 避免把开发口令硬编码散落在十几个进程里（原先是每个 Host 各写一份）。
/// </para>
/// </summary>
public static class EnvConfig
{
    /// <summary>内置开发用连接串（仅本机 127.0.0.1，禁止用于生产）。</summary>
    public const string DevMySql =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;Pooling=true;" +
        "MinimumPoolSize=0;MaximumPoolSize=8;ConnectionTimeout=5;";

    private static int _warned;

    /// <summary>MySQL 连接串（优先 <c>MMO_MYSQL</c>）。</summary>
    public static string MySql()
    {
        string cs = Environment.GetEnvironmentVariable("MMO_MYSQL");
        if (!string.IsNullOrWhiteSpace(cs)) return cs;

        if (Interlocked.Exchange(ref _warned, 1) == 0)
            Console.WriteLine("[config] 未设置 MMO_MYSQL，使用内置开发连接串（生产环境必须注入）");

        return DevMySql;
    }

    /// <summary>Redis 连接串（可为空：组件内部有默认值）。</summary>
    public static string Redis() => Environment.GetEnvironmentVariable("MMO_REDIS");

    /// <summary>服务标识（跨服榜用；默认 s1）。</summary>
    public static string ServerId()
    {
        string id = Environment.GetEnvironmentVariable("MMO_SERVER_ID");
        return string.IsNullOrWhiteSpace(id) ? "s1" : id;
    }
}
