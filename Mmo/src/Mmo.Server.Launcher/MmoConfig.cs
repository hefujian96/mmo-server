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

    /// <summary>为空则强制使用文件存储。</summary>
    public string MySql { get; set; } =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;Pooling=true;" +
        "MinimumPoolSize=2;MaximumPoolSize=20;ConnectionTimeout=5;";

    /// <summary>MySQL 不可用时的兜底文件路径（为空则用默认路径）。</summary>
    public string DataFile { get; set; } = "";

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

        return cfg;
    }
}
