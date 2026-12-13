using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Game.Combat;
using Mmo.Game.Players;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Server.Scene;

public readonly record struct ExperienceOrder(long PlayerId, long Exp, string CommandId, bool Retry);

public sealed partial class WorldScene
{
    public Func<ExperienceOrder, Task<RpcProgressResult>> BeginExperience;
    private readonly Dictionary<long, ExperienceClaim> _experience = new();
    public int PendingExperienceCount => _experience.Count;

    private sealed class ExperienceClaim
    {
        public long Queued;
        public ExperienceOrder Order;
        public Task<RpcProgressResult> Pending;
        public long RetryAt;
        public int Backoff = 250;
    }

    // 每名玩家最多一单在途，后续击杀合并成下一笔，重试时不改变原单金额。
    private void GrantExp(PlayerEntity player, int exp)
    {
        if (exp <= 0) return;
        if (!_experience.TryGetValue(player.PlayerId, out var claim))
            _experience.Add(player.PlayerId, claim = new ExperienceClaim());
        claim.Queued = checked(claim.Queued + exp);
    }

    private void ResolveExperience(long nowMs)
    {
        foreach (var (pid, claim) in _experience)
        {
            if (claim.Pending == null)
            {
                if (nowMs < claim.RetryAt) continue;
                if (claim.Order.CommandId == null)
                {
                    claim.Order = new ExperienceOrder(pid, claim.Queued, Guid.NewGuid().ToString("N"), false);
                    claim.Queued = 0;
                }
                claim.Pending = BeginExperience?.Invoke(claim.Order);
            }
            if (claim.Pending is { IsCompleted: false }) continue;
            var r = claim.Pending?.IsCompletedSuccessfully == true ? claim.Pending.Result : null;
            if (r == null || (r.Code == 0 && r.Level <= 0))
            {
                if (claim.Pending != null) claim.Order = claim.Order with { Retry = true };
                claim.Pending = null;
                claim.RetryAt = nowMs + claim.Backoff;
                claim.Backoff = Math.Min(10000, claim.Backoff * 2);
                continue;
            }

            if (r.Code != 0)
                Log.Error($"[exp] 拒绝经验 pid={pid} cmd={claim.Order.CommandId} code={r.Code}");
            else if (_players.TryGetValue(pid, out var p) &&
                (r.Level > p.Level || (r.Level == p.Level && r.Exp >= p.Exp)))
            {
                bool levelUp = r.Level > p.Level;
                p.Level = r.Level;
                p.Exp = r.Exp;
                p.ExpNext = DamagePipeline.ExpToNext(r.Level);
                if (levelUp)
                {
                    p.RecalcStats();
                    p.Hp = p.MaxHp;
                    p.Mp = p.MaxMp;
                }
                _downlink.Send(pid, Msg.ResExpGain, new ResExpGain
                {
                    Exp = claim.Order.Exp, Level = p.Level, ExpNow = p.Exp, ExpNext = p.ExpNext, LevelUp = levelUp
                });
            }

            if (claim.Queued == 0) _experience.Remove(pid);
            else
            {
                claim.Pending = null;
                claim.Order = default;
                claim.Backoff = 250;
            }
        }
    }
}
