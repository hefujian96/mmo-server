using System;
using System.IO;
using System.Text.Json;
using Mmo.Core.Diagnostics;

namespace Mmo.Server.Launcher;

/// <summary>
/// 启动配置。<c>server.json</c> 存在时覆盖默认值。
/// </summary>
public sealed class MmoConfig
{
    public int GatewayPort { get; set; } = 7001;
    public int HttpPort { get; set; } = 8080;

    /// <summary>网关的内部 RPC 端口（接收场景推送）。</summary>
    public int GatewayRpcPort { get; set; } = 7002;

    // ---- 全局服务端口 ----
    public int CenterPort { get; set; } = 7204;
    public int TradePort { get; set; } = 7205;
    public int ChatPort { get; set; } = 7206;

    /// <summary>MySQL 连接串；连不上时进程拒绝启动。</summary>
    public string MySql { get; set; } =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;Pooling=true;" +
        "MinimumPoolSize=2;MaximumPoolSize=50;ConnectionTimeout=5;";

    public int LooperCount { get; set; } = 2;
    public int TargetFps { get; set; } = 20;

    public static MmoConfig Load(string baseDir)
    {
        var cfg = new MmoConfig();

        foreach (var path in new[]
                 {
                     Path.Combine(baseDir, "server.json"),
                     Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "server.json")),
                 })
        {
            try
            {
                if (!File.Exists(path)) continue;
                var loaded = JsonSerializer.Deserialize<MmoConfig>(
                    File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (loaded != null)
                {
                    cfg = loaded;
                    Log.Info($"[config] 载入 {path}");
                }
                break;
            }
            catch (Exception ex)
            {
                Log.Warn($"[config] 读取 {path} 失败：{ex.Message}");
            }
        }

        ApplyEnvironmentOverrides(cfg);
        return cfg;
    }

    /// <summary>
    /// 环境变量覆盖。容器/systemd 里改配置不用重新打镜像：
    /// <code>
    /// MMO_MYSQL          完整连接串
    /// MMO_GATEWAY_PORT   网关端口
    /// MMO_GATEWAY_RPC_PORT 网关内部 RPC 端口（接收场景推送；同机多网关必须各用一个）
    /// MMO_HTTP_PORT      登录服端口
    /// MMO_LOOPER         looper 线程数
    /// MMO_FPS            逻辑帧率
    /// </code>
    /// </summary>
    private static void ApplyEnvironmentOverrides(MmoConfig cfg)
    {
        string env;

        env = Environment.GetEnvironmentVariable("MMO_MYSQL");
        if (!string.IsNullOrWhiteSpace(env)) cfg.MySql = env;

        env = Environment.GetEnvironmentVariable("MMO_GATEWAY_PORT");
        if (int.TryParse(env, out int gw) && gw > 0) cfg.GatewayPort = gw;

        // 同机跑第二台网关时，server.json 是共用的，只能靠环境变量区分 RPC 端口。
        // 场景按 host:port 回推，两台网关共用 7002 会直接 bind 失败。
        env = Environment.GetEnvironmentVariable("MMO_GATEWAY_RPC_PORT");
        if (int.TryParse(env, out int gwRpc) && gwRpc > 0) cfg.GatewayRpcPort = gwRpc;

        env = Environment.GetEnvironmentVariable("MMO_HTTP_PORT");
        if (int.TryParse(env, out int http) && http > 0) cfg.HttpPort = http;

        env = Environment.GetEnvironmentVariable("MMO_LOOPER");
        if (int.TryParse(env, out int looper) && looper > 0) cfg.LooperCount = looper;

        env = Environment.GetEnvironmentVariable("MMO_FPS");
        if (int.TryParse(env, out int fps) && fps > 0) cfg.TargetFps = fps;
    }
}
