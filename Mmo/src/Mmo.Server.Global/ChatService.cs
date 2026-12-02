using System;
using System.Collections.Generic;
using System.Linq;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

/// <summary>
/// Chat 服务（M4/M5）：**频道 + 历史**。
/// <para>
/// 独立进程，RPC 服务名 <c>chat</c>。
/// 纯内存（消息不落库），进程重启即丢——这是有意的：
/// 聊天是"即时消费"数据，不需要持久化和回档。
/// </para>
/// <para>
/// 频道：0 世界（全服共享）、其他按玩家存（场景/公会/私聊的简化）。
/// </para>
/// </summary>
public sealed class ChatService : IDisposable
{
    private const int MaxHistory = 200;
    private const int MaxContentLength = 200;

    private readonly object _lock = new();

    private readonly List<ChatLineRec> _world = new();
    private readonly Dictionary<long, List<ChatLineRec>> _byPlayer = new();

    private readonly RpcServer _rpc;

    public ChatService(int port)
    {
        _rpc = new RpcServer("chat", port);
        Register();
    }

    public void Start() => _rpc.Start();

    public void Dispose() => _rpc.Dispose();

    private void Register()
    {
        _rpc.Register(RpcMethod.ChatSend, env => GlobalRpc.Handle<ReqChatSend>(env, ChatSend));
        _rpc.Register(RpcMethod.ChatHistory, env => GlobalRpc.Handle<ReqChatHistory>(env, ChatHistory));
    }

    private IMessage ChatSend(long pid, ReqChatSend req)
    {
        if (string.IsNullOrWhiteSpace(req.Content))
            return new ResChat { Code = ErrorCode.InvalidParam };

        if (req.Content.Length > MaxContentLength)
            req.Content = req.Content.Substring(0, MaxContentLength);

        var line = new ChatLineRec
        {
            FromPid = pid,
            FromName = $"玩家{pid}",
            Channel = req.Channel,
            Content = req.Content,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };

        lock (_lock)
        {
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

        return new ResChat { Code = 0 };
    }

    private IMessage ChatHistory(long pid, ReqChatHistory req)
    {
        int count = req.Count <= 0 ? 20 : Math.Min(req.Count, 100);

        lock (_lock)
        {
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
}
