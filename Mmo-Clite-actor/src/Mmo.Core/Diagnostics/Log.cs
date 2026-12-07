using System;
using System.Threading;

namespace Mmo.Core.Diagnostics;

public enum LogLevel : byte { Debug = 0, Info = 1, Warn = 2, Error = 3 }

/// <summary>极简日志：带时间戳、线程名、级别。写控制台并加锁。</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly DateTime Start = DateTime.Now;

    public static LogLevel MinLevel = LogLevel.Info;

    /// <summary>同时输出到文件（可选）。为空则不写文件。</summary>
    public static string FilePath;

    public static void Debug(string msg) => Write(LogLevel.Debug, msg);
    public static void Info(string msg) => Write(LogLevel.Info, msg);
    public static void Warn(string msg) => Write(LogLevel.Warn, msg);

    public static void Error(string msg, Exception ex = null)
        => Write(LogLevel.Error, ex == null ? msg : msg + " :: " + ex);

    private static void Write(LogLevel level, string msg)
    {
        if (level < MinLevel) return;

        var now = DateTime.Now;
        string line = $"[{now:HH:mm:ss.fff}] [{Thread.CurrentThread.Name ?? "main"}] [{Tag(level)}] {msg}";

        lock (Gate)
        {
            var old = Console.ForegroundColor;
            Console.ForegroundColor = level switch
            {
                LogLevel.Error => ConsoleColor.Red,
                LogLevel.Warn => ConsoleColor.Yellow,
                LogLevel.Debug => ConsoleColor.DarkGray,
                _ => old,
            };
            Console.WriteLine(line);
            Console.ForegroundColor = old;

            if (!string.IsNullOrEmpty(FilePath))
            {
                try { System.IO.File.AppendAllText(FilePath, line + Environment.NewLine); }
                catch { /* 日志写失败不影响业务 */ }
            }
        }
    }

    private static string Tag(LogLevel level) => level switch
    {
        LogLevel.Debug => "DBG",
        LogLevel.Info => "INF",
        LogLevel.Warn => "WRN",
        _ => "ERR",
    };

    public static TimeSpan Uptime => DateTime.Now - Start;
}
