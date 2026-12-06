using System;
using System.Threading.Tasks;
using Mmo.Server.Launcher;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // Linux 上若 stdout 被重定向 / locale 非 UTF-8，赋值可能抛异常，
        // 而此时日志还没初始化，不能让进程起不来。
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }

        var launcher = new Launcher();
        await launcher.RunAsync().ConfigureAwait(false);
        return 0;
    }
}
