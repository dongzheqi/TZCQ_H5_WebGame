using System.Text.Json;

namespace WebGame.Server;

/// <summary>处理脚本位移，施法者与受击者各自持有真实位置，怪物刷新原点保持独立。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>按真实位移类型移动施法者；准确龙爪改为拉动目标，击退在命中后单独执行。</summary>
    /// <param name="owner">准确主人。</param><param name="context">当前来源与目标快照。</param>
    /// <param name="action">位移动作。</param><param name="target">仍存活的主目标。</param>
    /// <param name="peers">已锁场景参与者。</param><returns>权威坐标及原生0/13同步完成。</returns>
    private async Task ApplySkillTeleportAsync(ClientSession owner, SkillContext context, SkillAction action,
        SkillTarget? target, ClientSession[] peers)
    {
        if (action.TeleportType == 2)
            return;
        // 龙爪说明明确移动受击者，不能复用teleport4的施法者突进语义。
        if (context.SkillId == 83110000 && target is not null &&
            SkillUiRuleHelper.Has(context.Source, config, 13, 1, 1))
        {
            await PullSkillTargetAsync(owner, context, target, peers);
            return;
        }
        RoleInfo source = context.Source.Clone();
        // 已持主人账号门，只读权威坐标，不再为一次位移克隆整角色。
        RoleInfo actual = roles.Peek(owner);
        bool isSummon = TryGetSkillSummon(context.SourceHandle, out SkillSummonInfo? summon) && summon is not null;
        // 子技能和延迟动作也不能绕过试炼的固定站位；宝宝不借此改变主人坐标。
        if (!isSummon && MainlandTrialIsActive(owner))
            return;
        source.X = isSummon ? summon!.X : actual.X;
        source.Y = isSummon ? summon!.Y : actual.Y;
        int x, y;
        if (action.TeleportType is 6 or 7)
        {
            (x, y) = (action.X, action.Y);
            if (!IsEmptySkillPosition(source, context.SourceHandle, x, y, peers))
                throw new GameplayException("技能位移落点不可通行或已被占用。");
            if (action.TeleportType == 6 &&
                !MapHelper.CanMove(config.GetMap(source.InstanceId, source.MapId), source.X, source.Y, x, y))
                throw new GameplayException("冲锋路径受到阻挡。");
        }
        else
        {
            if (target is null)
                return;
            (x, y) = FindSkillTeleportPosition(source, target.X, target.Y, peers);
            if (action.TeleportType == 4 &&
                !MapHelper.CanMove(config.GetMap(source.InstanceId, source.MapId), source.X, source.Y, x, y))
                throw new GameplayException("突进路径受到阻挡。");
        }
        if (isSummon)
        {
            // 服务端技能位移取代尚未走完的客户端路径，不能随后被旧路径拉回。
            summon!.ClientMovement = null;
            Volatile.Write(ref summon.LastClientStopAt, 0);
            summon!.X = x;
            summon.Y = y;
        }
        else
        {
            owner.Movement = null;
            roles.Update(owner, candidate => { candidate.X = x; candidate.Y = y; });
        }
        await BroadcastCombatAsync(source, 0, 13,
            ForcedSkillPosition(context.SourceHandle, action.TeleportType, x, y));
    }

    /// <summary>命中后逐格推移合法敌方实体，不穿墙、不覆写静态刷新记录。</summary>
    /// <param name="context">本段真实来源位置。</param><param name="target">仍存活的敌方实体。</param>
    /// <param name="entry">技能配置。</param><param name="peers">已锁参与者。</param>
    /// <returns>可移动格数大于零时的位置同步任务。</returns>
    private async Task RepelSkillTargetAsync(SkillContext context, SkillTarget target, JsonElement entry,
        ClientSession[] peers)
    {
        // 位移限制属于实际受击角色，不能用其他来源的击退改变天劫站位。
        if (target.Session is ClientSession trialTarget && MainlandTrialIsActive(trialTarget))
            return;
        int distance = Math.Clamp(CombatEffectHelper.Number(entry, "repelDistance", 1), 0, 32);
        int dx = Math.Sign(target.X - context.Source.X), dy = Math.Sign(target.Y - context.Source.Y);
        if (dx == 0 && dy == 0)
            return;
        int x = target.X, y = target.Y;
        for (int step = 0; step < distance; step++)
        {
            int nextX = x + dx, nextY = y + dy;
            if (!IsEmptySkillPosition(context.Source, target.Handle, nextX, nextY, peers) ||
                !MapHelper.CanMove(config.GetMap(context.Source.InstanceId, context.Source.MapId),
                    x, y, nextX, nextY))
                break;
            (x, y) = (nextX, nextY);
        }
        if (x == target.X && y == target.Y)
            return;
        if (target.Session is ClientSession peer)
        {
            peer.Movement = null;
            roles.Update(peer, candidate => { candidate.X = x; candidate.Y = y; });
        }
        else if (target.Monster is MonsterInfo monster)
        {
            // Spawn是本实例的当前位置副本；HomeSpawn用于复生，固定配置对象从不修改。
            monster.Spawn = monster.Spawn with { X = x, Y = y };
        }
        else if (target.Summon is SkillSummonInfo summon)
        {
            summon.ClientMovement = null;
            Volatile.Write(ref summon.LastClientStopAt, 0);
            summon.X = x;
            summon.Y = y;
        }
        await BroadcastCombatAsync(context.Source, 0, 13, ForcedSkillPosition(target.Handle, 2, x, y));
    }

    /// <summary>将准确目标拉到施法者相邻合法格，不穿墙、不覆盖其他存活实体。</summary>
    /// <param name="owner">持有当前战斗门的主人连接。</param>
    /// <param name="context">真实施法来源及来源句柄。</param>
    /// <param name="target">仍在同一场景中的受击实体。</param>
    /// <param name="peers">已锁定的同场景角色。</param>
    /// <returns>目标位置变更及0/13同步完成的任务。</returns>
    private async Task PullSkillTargetAsync(ClientSession owner, SkillContext context, SkillTarget target,
        ClientSession[] peers)
    {
        if (!IsCombatOwner(owner))
            return;
        if (target.Session is ClientSession trialTarget && MainlandTrialIsActive(trialTarget))
            return;
        RoleInfo source = context.Source.Clone();
        bool isSummon = TryGetSkillSummon(context.SourceHandle, out SkillSummonInfo? summon) &&
            summon is not null;
        if (isSummon)
        {
            source.X = summon!.X;
            source.Y = summon.Y;
        }
        else
        {
            RoleInfo actual = roles.Peek(owner);
            source.X = actual.X;
            source.Y = actual.Y;
        }
        (int x, int y) = FindSkillPullPosition(source, target, peers);
        if (target.Session is ClientSession peer)
        {
            peer.Movement = null;
            roles.Update(peer, candidate => { candidate.X = x; candidate.Y = y; });
        }
        else if (target.Monster is MonsterInfo monster)
        {
            // 只更新本实例当前位置；复生原点仍由既有生命周期维护。
            monster.Spawn = monster.Spawn with { X = x, Y = y };
        }
        else if (target.Summon is SkillSummonInfo targetSummon)
        {
            targetSummon.ClientMovement = null;
            Volatile.Write(ref targetSummon.LastClientStopAt, 0);
            targetSummon.X = x;
            targetSummon.Y = y;
        }
        await BroadcastCombatAsync(source, 0, 13, ForcedSkillPosition(target.Handle, 2, x, y));
    }

    /// <summary>选择施法者周围的目标落点，优先保持目标移动距离最短并固定坐标排序。</summary>
    /// <param name="source">当前施法者位置和场景。</param>
    /// <param name="target">待拉拽实体。</param>
    /// <param name="peers">已锁定的同场景角色。</param>
    /// <returns>目标相邻合法落点；周围无合法格时抛出业务异常。</returns>
    private (int X, int Y) FindSkillPullPosition(RoleInfo source, SkillTarget target,
        ClientSession[] peers)
    {
        List<(int X, int Y)> choices = [];
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0)
                    continue;
                int x = source.X + dx, y = source.Y + dy;
                if (!IsEmptySkillPosition(source, target.Handle, x, y, peers) ||
                    !MapHelper.CanMove(config.GetMap(source.InstanceId, source.MapId),
                        target.X, target.Y, x, y))
                    continue;
                choices.Add((x, y));
            }
        }
        if (choices.Count == 0)
            throw new GameplayException("目标身前没有合法拉拽落点。");
        return choices.OrderBy(value => Distance(target.X, target.Y, value.X, value.Y))
            .ThenBy(value => value.X).ThenBy(value => value.Y).First();
    }

    /// <summary>验证位移空格，所有检查只读取当前已锁场景的角色、怪物和召唤。</summary>
    /// <param name="source">决定场景。</param><param name="moving">允许占据原格的实体。</param>
    /// <param name="x">候选横坐标。</param><param name="y">候选纵坐标。</param>
    /// <param name="peers">已锁角色。</param><returns>可通行且未被其他存活实体占用时为真。</returns>
    private bool IsEmptySkillPosition(RoleInfo source, long moving, int x, int y, ClientSession[] peers)
    {
        if (!config.IsWalkable(source.InstanceId, source.MapId, x, y))
            return false;
        if (peers.Select(peer => roles.Peek(peer)).Any(role =>
                role.Hp > 0 && EntityHandle(role) != moving && role.X == x && role.Y == y))
            return false;
        if (monsters.TryGetValue((source.InstanceId, source.MapId, SceneOwnerActorId(source)), out List<MonsterInfo>? list) &&
            list.Any(monster => monster.Handle != moving && monster.Hp > 0 &&
                monster.Spawn.X == x && monster.Spawn.Y == y))
            return false;
        return !GetSkillSummons(source).Any(summon =>
            summon.Handle != moving && summon.Hp > 0 && summon.X == x && summon.Y == y);
    }

    /// <summary>沿固定客户端c2sEntityForceMove布局编码真实技能位移。</summary>
    /// <param name="handle">实际移动实体。</param><param name="type">原生位移类型。</param>
    /// <param name="x">目标横坐标。</param><param name="y">目标纵坐标。</param>
    /// <returns>0/13 Protobuf正文。</returns>
    private static byte[] ForcedSkillPosition(long handle, int type, int x, int y) => PacketHelper.Write(output =>
    {
        PacketHelper.Double(output, 1, handle);
        PacketHelper.Int(output, 2, type);
        PacketHelper.Nested(output, 3, PacketHelper.Position(x, y));
        PacketHelper.Int(output, 4, 100);
        PacketHelper.Int(output, 5, 0);
    });
}
