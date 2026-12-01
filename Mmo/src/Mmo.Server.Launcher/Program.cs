using System;
using System.IO;
using System.Threading.Tasks;
using Mmo.Server.Launcher;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // Linux 上若 stdout 被重定向 / locale 非 UTF-8，赋值可能抛异常，
        // 而此时日志还没初始化，不能让进程起不来。
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }

        string dataPath;
        if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
        {
            dataPath = args[0];
        }
        else
        {
            // 默认放在项目目录下的 data/，便于反复运行保留数据
            var baseDir = AppContext.BaseDirectory;
            dataPath = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "data", "store.json"));
        }

        var launcher = new Launcher(dataPath);
        await launcher.RunAsync().ConfigureAwait(false);
        return 0;
    }
}
