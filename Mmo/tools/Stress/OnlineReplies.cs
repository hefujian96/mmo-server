using System;
using System.Collections.Generic;
using System.Linq;

namespace Mmo.Tools.Stress;

internal static partial class Program
{
    // 与原报告的两位小数精度一致。长稳时按耗时计数，避免保留、复制和排序数百万个响应对象。
    private sealed class ReplyWindow
    {
        private sealed class Totals
        {
            public readonly Dictionary<int, int> Codes = new();
            private readonly Dictionary<long, int> _hundredths = new();
            public int Count, Success;

            public void Add(Reply reply)
            {
                Count++;
                Codes[reply.Code] = Codes.GetValueOrDefault(reply.Code) + 1;
                if (reply.Code != 0) return;
                Success++;
                long bucket = (long)Math.Round(reply.Ms * 100);
                _hundredths[bucket] = _hundredths.GetValueOrDefault(bucket) + 1;
            }

            public double? P99()
            {
                if (Success == 0) return null;
                long rank = (Success * 99L + 99) / 100;
                foreach (var kv in _hundredths.OrderBy(x => x.Key))
                    if ((rank -= kv.Value) <= 0) return kv.Key / 100.0;
                throw new InvalidOperationException("Incomplete latency histogram");
            }
        }

        private readonly Totals _all = new();
        private readonly Dictionary<string, Totals> _byOp = new();
        private bool _closed;

        public void Enqueue(Reply reply)
        {
            lock (_all)
            {
                if (_closed) return;
                _all.Add(reply);
                if (!_byOp.TryGetValue(reply.Name, out var totals)) _byOp[reply.Name] = totals = new Totals();
                totals.Add(reply);
            }
        }

        public (int Requests, int Success, int Timeouts, double? Latency, object Operations) Close()
        {
            lock (_all)
            {
                _closed = true;
                var ops = _byOp.ToDictionary(x => x.Key, x => new {counts = x.Value.Codes, p99Ms = x.Value.P99()});
                return (_all.Count, _all.Success, _all.Codes.GetValueOrDefault(-1), _all.P99(), ops);
            }
        }
    }
}
