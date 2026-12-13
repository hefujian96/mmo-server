using System;

namespace Mmo.Shared.Rpc;

/// <summary>RPC 日志钩子。Shared 在依赖链最底层，不能引用 Core 的 Log，所以用委托注入。</summary>
public static class RpcLog
{
    public static Action<string> Info = s => Console.WriteLine($"[rpc] {s}");
    public static Action<string> Warn = s => Console.WriteLine($"[rpc][WRN] {s}");
    public static Action<string> Debug = s => { };
    public static Action<string, Exception> Error = (s, e) => Console.WriteLine($"[rpc][ERR] {s} {e?.Message}");
}