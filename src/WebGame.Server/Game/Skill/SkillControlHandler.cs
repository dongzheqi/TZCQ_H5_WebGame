using System.Text.Json;

namespace WebGame.Server;

/// <summary>在角色、场景怪物及召唤既有100ms推进路径内处理恐惧，不创建额外计时器。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>核对固定客户端StatusType.Fear=63及有效根依赖，阻挡类状态优先禁止恐惧位移。</summary>
    /// <param name="state">本实体的效果状态。</param><param name="now">当前单调毫秒。</param>
    /// <returns>恐惧有效且未被定身、冰冻等状态限制移动时为真。</returns>
    private bool CanAdvanceSkillFear(RoleCombatState state, long now)
    {
        bool fear = false;
        foreach (CombatEffectInfo effect in state.Effects.Values)
        {
            if (effect.ExpiresAt <= now || !CombatEffectHelper.HasParent(state, effect) ||
                !config.TryEntry("EffectsConfig", effect.Id, out JsonElement entry) ||
                CombatEffectHelper.Number(entry, "type") != 4 ||
                !entry.TryGetProperty("args", out JsonElement args))
                continue;
            int status = CombatEffectHelper.Number(args, "i", -1);
            if (status is 1 or 4 or 9 or 39 or 52 or 53 or 69)
                return false;
            fear |= status == 63;
        }
        return fear;
    }

    /// <summary>从八个相邻合法空格中随机选一格，不穿墙也不改变场景归属。</summary>
    /// <param name="source">决定场景与当前位置的快照。</param><param name="handle">真实移动实体。</param>
    /// <param name="peers">当前场景角色快照对应会话。</param>
    /// <param name="occupiedRoles">怪物回调在场景门内读取的不可变角色快照；玩家回调留空。</param>
    /// <returns>随机合法邻格；无落点时保持原位。</returns>
    private (int X, int Y) FindSkillFearPosition(RoleInfo source, long handle, ClientSession[] peers,
        RoleInfo[]? occupiedRoles = null)
    {
        List<(int X, int Y)> choices = [];
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0)
                    continue;
                int x = source.X + dx, y = source.Y + dy;
                if (IsEmptySkillPosition(source, handle, x, y, peers) &&
                    (occupiedRoles is null || !occupiedRoles.Any(role => role.Hp > 0 && role.X == x && role.Y == y)) &&
                    MapHelper.CanMove(config.GetMap(source.InstanceId, source.MapId), source.X, source.Y, x, y))
                    choices.Add((x, y));
            }
        }
        return choices.Count == 0 ? (source.X, source.Y) : choices[Random.Shared.Next(choices.Count)];
    }

    /// <summary>玩家自身回调每五次移动一个随机邻格；该节奏是本地规则，原技能只说明随机移动。</summary>
    /// <param name="session">已持账号门与场景门的玩家。</param><param name="role">当前可信角色。</param>
    /// <param name="peers">已锁定同场景参与者。</param><param name="now">当前单调毫秒。</param>
    /// <returns>权威坐标更新与原生0/13同步完成的任务。</returns>
    private async Task AdvanceRoleSkillFearOwnedAsync(ClientSession session, RoleInfo role,
        ClientSession[] peers, long now)
    {
        if (role.Hp <= 0 || session.RoleTimerTicks % 5 != 0 || !CanAdvanceSkillFear(role.Combat, now))
            return;
        // 恐惧接管移动，不允许解除后继续旧路径或沿用连续移动资格。
        session.Movement = null;
        session.ContinuousMoveStartedAt = 0;
        session.ContinuousMoveEndsAt = 0;
        (int x, int y) = FindSkillFearPosition(role, EntityHandle(role), peers);
        if (x == role.X && y == role.Y)
            return;
        await CancelSkillChantsAsync(session);
        // 强制位移只改坐标，原地更新避免复制整份角色。
        roles.MutateRuntime(session, candidate => { candidate.X = x; candidate.Y = y; });
        await BroadcastCombatAsync(role, 0, 13, ForcedSkillPosition(EntityHandle(role), 2, x, y));
    }

    /// <summary>在共享场景时钟的怪物回调内按活跃计数推进恐惧，复生原点保持不变。</summary>
    /// <param name="monster">自身时钟推进的唯一怪物。</param><param name="now">当前单调毫秒。</param>
    /// <returns>当前实例位置与原生0/13广播完成的任务。</returns>
    private async Task AdvanceMonsterSkillFearOwnedAsync(MonsterInfo monster, long now)
    {
        if (monster.Reserved || monster.Hp <= 0 || monster.TimerTicks % 5 != 0 ||
            !CanAdvanceSkillFear(monster.Combat, now))
            return;
        RoleInfo source = new()
        {
            ActorId = monster.SceneOwnerActorId, InstanceId = monster.InstanceId, MapId = monster.SceneId,
            X = monster.Spawn.X, Y = monster.Spawn.Y
        };
        // 不取得账号门，也不读取可能正在移交的会话存档；Find返回已发布的不可变快照。
        RoleInfo[] occupied = SceneGroup(monster.InstanceId, monster.SceneId, monster.SceneOwnerActorId).Members.Values
            .Select(peer => roles.Find(peer.ActorId)).OfType<RoleInfo>()
            .Where(role => role.InstanceId == monster.InstanceId && role.MapId == monster.SceneId &&
                SceneOwnerActorId(role) == monster.SceneOwnerActorId).ToArray();
        (int x, int y) = FindSkillFearPosition(source, monster.Handle, [], occupied);
        if (x == source.X && y == source.Y)
            return;
        // 仅替换当前坐标副本，死亡后仍从HomeSpawn重生。
        monster.Spawn = monster.Spawn with { X = x, Y = y };
        await BroadcastCombatAsync(monster.InstanceId, monster.SceneId, 0, 13,
            ForcedSkillPosition(monster.Handle, 2, x, y), ownerActorId: monster.SceneOwnerActorId);
    }

    /// <summary>召唤自身回调每五次推进恐惧，不借用主人的移动计数或位置。</summary>
    /// <param name="summon">已锁定的召唤实例。</param><param name="peers">已锁定同场景参与者。</param>
    /// <param name="now">当前单调毫秒。</param><returns>位置修改与原生0/13同步完成的任务。</returns>
    private async Task AdvanceSummonSkillFearOwnedAsync(SkillSummonInfo summon, ClientSession[] peers, long now)
    {
        if (summon.TimerTicks % 5 != 0 || !CanAdvanceSkillFear(summon.Combat, now))
            return;
        RoleInfo source = CurrentSummonSnapshot(summon);
        (int x, int y) = FindSkillFearPosition(source, summon.Handle, peers);
        if (x == summon.X && y == summon.Y)
            return;
        // 恐惧由服务端强制走位，原客户端路径失效，不能在控制结束后回跳。
        summon.ClientMovement = null;
        Volatile.Write(ref summon.LastClientStopAt, 0);
        summon.X = x;
        summon.Y = y;
        await BroadcastCombatAsync(source, 0, 13, ForcedSkillPosition(summon.Handle, 2, x, y));
    }
}
