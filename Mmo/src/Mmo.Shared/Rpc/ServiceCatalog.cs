using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Mmo.Shared.Rpc;

/// <summary>
/// 静态服务发现：所有进程启动时读同一份 <c>services.json</c>。
/// <para>
/// 为什么不用注册中心进程：那会引入单点。M5 阶段的进程数是固定的，
/// 静态配置更简单、更好排查；进程数上百再换 Redis/Consul。
/// </para>
/// </summary>
public static class ServiceCatalog
{
    private sealed class Entry
    {
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; }
    }

    private static readonly Dictionary<string, (string host, int port)> _map = new();

    public static void LoadFromFile(string path)
    {
        if (!File.Exists(path))
        {
            Console.WriteLine($"[catalog] 找不到 {path}，服务发现为空");
            return;
        }

        var json = File.ReadAllText(path);
        var doc = JsonSerializer.Deserialize<Dictionary<string, Entry>>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        _map.Clear();
        if (doc != null)
        {
            foreach (var kv in doc)
            {
                _map[kv.Key] = (kv.Value.Host, kv.Value.Port);
                ServiceRegistry.Register(kv.Key, kv.Value.Host, kv.Value.Port);
            }
        }

        Console.WriteLine($"[catalog] 载入 {_map.Count} 个服务：{string.Join(", ", _map.Keys)}");
    }

    /// <summary>自动在常见位置找 services.json。</summary>
    public static string FindDefault(string baseDir)
    {
        var candidates = new[]
        {
            Path.Combine(baseDir, "services.json"),
            Path.Combine(baseDir, "..", "services.json"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "services.json")),
        };

        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        return null;
    }
}
