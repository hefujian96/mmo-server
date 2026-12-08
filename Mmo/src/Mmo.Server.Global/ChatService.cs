using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

/// <summary>
/// Chat 服务：**频道 + 历史**。
///
/// <para>
/// 线程模型：**单线程 actor**。频道状态（<see cref="_world"/> / <see cref="_byPlayer"/>）
/// 只在 actor 线程上读写，所以不需要锁，且"世界频道顺序"天然确定。
/// 这个服务没有任何 I/O，是固定线程模型最纯粹的适用场景。
/// </para>
///
/// <para>
/// 纯内存（消息不落库），进程重启即丢——这是有意的：聊天是"即时消费"数据。
/// </para>
/// </summary>
public sealed class ChatService : IDisposable
{
    private const int MaxHistory = 200;
    private const int MaxContentLength = 200;

    /// <summary>频道状态只在这个线程上读写，因此不需要锁。</summary>
    private readonly SingleThreadActor _state = new("chat-state");

    private readonly List<ChatLineRec> _world = new();
    private readonly Dictionary<long, List<ChatLineRec>> _byPlayer = new();

    private readonly RpcServer _rpc;

    public ChatService(int port)
    {
        _rpc = new RpcServer("chat", port);
        Register();
    }

    public void Start() => _rpc.Start();

    public void Dispose()
    {
        _rpc.Dispose();
        _state.Dispose();
    }

    public string Stats => $"queue={_state.Depth}";

    private void Register()
    {
        _rpc.Register(RpcMethod.ChatSend, env => GlobalRpc.HandleAsync<ReqChatSend>(env, ChatSendAsync));
        _rpc.Register(RpcMethod.ChatHistory, env => GlobalRpc.HandleAsync<ReqChatHistory>(env, ChatHistoryAsync));
    }

    private Task<IMessage> ChatSendAsync(long pid, ReqChatSend req)
    {
        if (string.IsNullOrWhiteSpace(req.Content))
            return Task.FromResult<IMessage>(new ResChat { Code = ErrorCode.InvalidParam });

        if (req.Content.Length > MaxContentLength)
            req.Content = req.Content.Substring(0, MaxContentLength);

        return _state.RunAsync<IMessage>(() =>
        {
            AppendLine(pid, req);
            return new ResChat { Code = 0 };
        });
    }

    private Task<IMessage> ChatHistoryAsync(long pid, ReqChatHistory req)
        => _state.RunAsync<IMessage>(() => BuildHistory(pid, req));

    /// <summary>只在 actor 线程执行。</summary>
    private void AppendLine(long pid, ReqChatSend req)
    {
        var line = new ChatLineRec
        {
            FromPid = pid,
            FromName = $"玩家{pid}",
            Channel = req.Channel,
            Content = req.Content,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };

        if (req.Channel == 0)
        {
            _world.Add(line);
            if (_world.Count > MaxHistory) _world.RemoveAt(0);
        }
        else
        {
            if (!_byPlayer.TryGetValue(pid, out var list))
            {
                list = new List<ChatLineRec>();
                _byPlayer[pid] = list;
            }

            list.Add(line);
            if (list.Count > MaxHistory) list.RemoveAt(0);
        }
    }

    /// <summary>只在 actor 线程执行。</summary>
    private IMessage BuildHistory(long pid, ReqChatHistory req)
    {
        int count = req.Count <= 0 ? 20 : Math.Min(req.Count, 100);

        var src = req.Channel == 0
            ? _world
            : (_byPlayer.TryGetValue(pid, out var l) ? l : new List<ChatLineRec>());

        var lines = src.Skip(Math.Max(0, src.Count - count))
            .Select(x => new ChatLine
            {
                FromPid = x.FromPid,
                FromName = x.FromName,
                Channel = x.Channel,
                Content = x.Content,
                CreatedAt = x.CreatedAt,
            })
            .ToArray();

        return new ResChat { Code = 0, Lines = lines };
    }
}
