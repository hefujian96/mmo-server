using Mmo.Core.Actor;
using Mmo.Game.Combat;
using Mmo.Game.Players;
using Mmo.Server.Scene;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;

namespace Mmo.SelfTest;

internal static partial class Program
{
    private static void TestSceneRespawn()
    {
        using var down = new SceneDownlink();
        var world = new WorldScene(3, 1, down);
        var service = new SceneService(world) { OnRoute = down.SetRoute };
        const long pid = 77;
        var entry = service.EnterSceneAsync(new SpatialSnapshot { PlayerId = pid, AccountId = 10, Level = 1,
            MapId = 1, Hp = 80, MaxHp = 100, Mp = 20, MaxMp = 50 }, "127.0.0.1", 1, 1, 10);
        var pump = typeof(SceneActor).GetMethod("Pump", PrivateInstance);
        pump.Invoke(world, null);
        var actor = (PlayerEntity)typeof(WorldScene).GetMethod("FindPlayerByWorldId", PrivateInstance)
            .Invoke(world, new object[] { entry.GetAwaiter().GetResult().WorldId });
        Check("角色 ID 与世界实体 ID 不同", actor.PlayerId == pid && actor.WorldId != pid);

        // 复现伤害系统已设置 Dead 后发出的死亡事件，直接推进真实地图帧与定时器。
        actor.Hp = 0;
        actor.Combat = CombatState.Dead;
        var deaths = new List<CombatEvent> { new() { Type = CombatEventType.Death, TargetWorldId = actor.WorldId } };
        typeof(WorldScene).GetMethod("CheckDeaths", PrivateInstance).Invoke(world, new object[] { deaths });
        int delay = MmoConst.TickRate * 5;
        for (int i = 1; i < delay; i++) world.Tick(i * 50L);
        Check("到期前仍死亡", actor.Combat == CombatState.Dead && actor.Hp == 0);
        world.Tick(delay * 50L);
        Check("实体死亡后第 100 帧按角色 ID 复活", actor.Hp == 100 && actor.Mp == 50 && actor.Combat == CombatState.Idle);
        service.MoveTo(pid, 2, 3, 1, 10);
        pump.Invoke(world, null);
        Check("复活后接受移动", actor.Moving && actor.TargetX == 2 && actor.TargetZ == 3);
        down.ClearRoute(pid);
    }
}
