using System;
using System.Collections.Generic;
using System.Threading;
using Mmo.Core.Diagnostics;

namespace Mmo.Server.Gateway.Net;

/// <summary>
/// 可选的 TCP 发送调度。每个连接最多占一个就绪位置，帧仍留在连接自己的限额队列。
/// 工作线程只发起异步写，慢连接等待套接字时不会占住线程。
/// </summary>
public sealed class SocketSendWorkers : IDisposable
{
    private const int MaxReady = 8192;
    private readonly Queue<TcpConnection>[] _queues;
    private readonly Thread[] _threads;
    private int _closing;
    private long _fallback;

    public static SocketSendWorkers FromEnvironment()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("MMO_GATEWAY_SEND_WORKERS"), out int n)
            || n is < 1 or > 8) return null;
        return new SocketSendWorkers(n);
    }

    public SocketSendWorkers(int count)
    {
        if (count is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(count));
        _queues = new Queue<TcpConnection>[count];
        _threads = new Thread[count];
        for (int i = 0; i < count; i++)
        {
            var ready = _queues[i] = new Queue<TcpConnection>();
            _threads[i] = new Thread(() => Run(ready)) { Name = $"gateway-send-{i}", IsBackground = true };
            _threads[i].Start();
        }
        Log.Info($"[gateway] sendWorkers={count} maxReadyPerWorker={MaxReady}");
    }

    internal void Post(TcpConnection conn)
    {
        var ready = _queues[(int)((ulong)conn.Id % (uint)_queues.Length)];
        lock (ready)
        {
            if (Volatile.Read(ref _closing) == 0 && ready.Count < MaxReady)
            {
                ready.Enqueue(conn);
                if (ready.Count == 1) Monitor.Pulse(ready);
                return;
            }
        }
        // 退出竞态或就绪队列满时，保留连接的独占标记，交给线程池处理这一次唤醒。
        Interlocked.Increment(ref _fallback);
        ThreadPool.UnsafeQueueUserWorkItem(static c => c.StartWrite(), conn, preferLocal: false);
    }

    private void Run(Queue<TcpConnection> ready)
    {
        while (true)
        {
            TcpConnection conn;
            lock (ready)
            {
                while (ready.Count == 0)
                {
                    if (Volatile.Read(ref _closing) != 0) return;
                    Monitor.Wait(ready);
                }
                conn = ready.Dequeue();
            }
            conn.StartWrite();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        foreach (var queue in _queues) lock (queue) Monitor.Pulse(queue);
        foreach (var thread in _threads) thread.Join(2000);
        Log.Info($"[gateway] sendWorkersStopped fallback={Interlocked.Read(ref _fallback)}");
    }
}
