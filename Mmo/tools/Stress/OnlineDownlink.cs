using System.Linq;
using System.Threading;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Tools.Stress;

internal static partial class Program
{
    private static volatile PushWindow _pushWindow;

    // 每个保持窗口独占直方图。下行按完整帧到达时入样，不留逐包对象。
    private sealed class PushWindow
    {
        private readonly long[] _toGateway = new long[65536];
        private readonly long[] _toClient = new long[65536];
        private readonly long[] _total = new long[65536];
        private long _invalid;
        private int _writers, _closed;

        public void Observe(in FrameHeader header)
        {
            if ((header.Flags & DownlinkProbe.Flag) == 0) return;
            Interlocked.Increment(ref _writers);
            if (Volatile.Read(ref _closed) == 0)
            {
                ushort now = DownlinkProbe.Now;
                int a = DownlinkProbe.Elapsed(header.Seq, header.Reserved);
                int b = DownlinkProbe.Elapsed(header.Reserved, now);
                if (a + b >= _total.Length) Interlocked.Increment(ref _invalid);
                else
                {
                    Interlocked.Increment(ref _toGateway[a]);
                    Interlocked.Increment(ref _toClient[b]);
                    Interlocked.Increment(ref _total[a + b]);
                }
            }
            Interlocked.Decrement(ref _writers);
        }

        // 每分钟只读直方图的增量，避免长稳结束后才发现某个时间段的退化。
        private long[] _last;
        public object Interval(int target, int live, double seconds)
        {
            _last ??= new long[_total.Length];
            var delta = new long[_total.Length];
            long count = 0, over50 = 0;
            for (int i = 0; i < delta.Length; i++)
            {
                long current = Interlocked.Read(ref _total[i]);
                long n = delta[i] = current - _last[i];
                _last[i] = current;
                count += n;
                if (i > 50) over50 += n;
            }
            long rank = (count * 99 + 99) / 100;
            int p99 = -1;
            for (int i = 0; rank > 0 && i < delta.Length; i++)
                if ((rank -= delta[i]) <= 0) p99 = i;
            return new { target, live, seconds = Math.Round(seconds, 2), count, p99, over50 };
        }

        public bool Valid => _invalid == 0 && _total.Sum() > 0;

        public object Report()
        {
            Interlocked.Exchange(ref _closed, 1);
            SpinWait.SpinUntil(() => Volatile.Read(ref _writers) == 0);
            long count = _total.Sum();
            int Percentile(long[] bins, int pct)
            {
                if (count == 0) return -1;
                long target = (count * pct + 99) / 100;
                for (int i = 0; i < bins.Length; i++)
                    if ((target -= bins[i]) <= 0) return i;
                return -1;
            }
            return new {
                count, invalid = _invalid, p50 = Percentile(_total, 50), p95 = Percentile(_total, 95),
                p99 = Percentile(_total, 99), over50 = _total.Skip(51).Sum(),
                sceneToGatewayP99 = Percentile(_toGateway, 99), gatewayToBotP99 = Percentile(_toClient, 99)
            };
        }
    }
}
