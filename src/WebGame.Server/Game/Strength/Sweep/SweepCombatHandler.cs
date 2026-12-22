using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>横扫只在主角色主动施法的真实怪物命中后判定，沿普通防御和死亡事务结算。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>一次主施法最多尝试一轮横扫；子段、额外命中与旧被动扫描不能增加判定次数。</summary>
    /// <param name="owner">已持账号门的准确来源会话。</param>
    /// <param name="runtime">本次根施法，拥有概率去重事实。</param>
    /// <param name="context">主动伤害的施放快照。</param><param name="actualHit">已经真实受伤的中心怪物。</param>
    /// <param name="peers">已按账号升序锁定的场景参与者。</param><param name="depth">当前事件深度。</param>
    /// <returns>横扫广播、逐怪伤害及命石状态处理完成的任务。</returns>
    private async Task TryTriggerSweepAsync(ClientSession owner, SkillCastRuntime runtime,
        SkillContext context, MonsterInfo actualHit, ClientSession[] peers, int depth)
    {
        int level = LevelGrowthHelper.Level(context.Source, SweepSkillHelper.Type, 1);
        int skill = 74000 + level;
        if (level is < 1 or > 7 || depth >= 8 || runtime.Stopped ||
            context.SourceHandle != EntityHandle(context.Source) || context.IsRepeat ||
            roles.Get(owner).Hp <= 0 || runtime.Chain.RootSkillId <= 0 ||
            !config.Table("SkillsConfig").TryGetProperty(
                runtime.Chain.RootSkillId.ToString(CultureInfo.InvariantCulture), out JsonElement root) ||
            root.TryGetProperty("passive", out _) ||
            !config.Table("SkillsConfig").TryGetProperty(
                context.SkillId.ToString(CultureInfo.InvariantCulture), out JsonElement currentSkill) ||
            currentSkill.TryGetProperty("passive", out _) ||
            SweepSkillHelper.IsSkill(context.SkillId) ||
            !runtime.Chain.TryAttemptPassive(context.SourceHandle, skill) ||
            !RollCritical(500))
            return;
        RoleInfo current = roles.Get(owner);
        if (current.InstanceId != context.Source.InstanceId || current.MapId != context.Source.MapId ||
            current.ActorId != context.Source.ActorId ||
            !monsters.TryGetValue((current.InstanceId, current.MapId, SceneOwnerActorId(current)),
                out List<MonsterInfo>? sceneMonsters))
            return;
        JsonElement entry = config.Entry("SkillsConfig", skill);
        // UI明确为目标周围一格；按方格邻域选目标，不沿旧表半径三格扩大范围。
        MonsterInfo[] victims = sceneMonsters.Where(monster => !monster.Removed && !monster.Reserved &&
                monster.Hp > 0 && Math.Abs((long)monster.Spawn.X - actualHit.Spawn.X) <= 1 &&
                Math.Abs((long)monster.Spawn.Y - actualHit.Spawn.Y) <= 1 &&
                IsLegalSkillTarget(context.Source,
                    new SkillTarget(monster.Handle, monster.Spawn.X, monster.Spawn.Y, Monster: monster),
                    entry, context.SourceHandle))
            .OrderBy(monster => monster.Handle == actualHit.Handle ? 0 : 1)
            .ThenBy(monster => monster.Handle).Take(short.MaxValue).ToArray();
        long visualTarget = actualHit.Hp > 0 && !actualHit.Removed
            ? actualHit.Handle : victims.FirstOrDefault()?.Handle ?? context.SourceHandle;
        // S2/1使用主技能740xx，让客户端按desc7001/effect901播放一次横扫，子段不再重复播动画。
        await BroadcastCombatAsync(current, 2, 1,
            SkillResult(context.SourceHandle, visualTarget, skill, actualHit.Spawn.X, actualHit.Spawn.Y,
                victims.Select(monster => monster.Handle).ToArray()));
        SkillContext sweep = context with { SkillId = skill, Now = Environment.TickCount64 };
        JsonElement normal = config.Table("SkillsConfig")
            .GetProperty((75100 + level).ToString(CultureInfo.InvariantCulture));
        bool poison = LevelGrowthHelper.Level(context.Source, SweepSkillHelper.Type, 2) > 0;
        bool frozen = LevelGrowthHelper.Level(context.Source, SweepSkillHelper.Type, 3) > 0;
        bool execution = LevelGrowthHelper.Level(context.Source, SweepSkillHelper.Type, 4) > 0;
        bool thunder = LevelGrowthHelper.Level(context.Source, SweepSkillHelper.Type, 5) > 0;
        foreach (MonsterInfo monster in victims)
        {
            if (monster.Hp <= 0 || monster.Removed || monster.Reserved ||
                runtime.Stopped || roles.Get(owner).Hp <= 0)
                continue;
            SkillTarget target = new(monster.Handle, monster.Spawn.X, monster.Spawn.Y, Monster: monster);
            var hit = CalculateSkillHit(sweep, normal, target,
                new SkillAction { Kind = SkillActionKind.ResolveSkill, SkillId = 75100 + level }, skill);
            decimal damage = hit.Damage;
            // 轰雷只放大普通伤害；固定652及当前生命10%分量不乘三，不消费旧子技能rev68镜像。
            if (thunder && RollCritical(2000))
                damage *= 3;
            decimal cutting = Math.Max(0, (decimal)context.Source.Game.Attributes.GetValueOrDefault(652));
            if (execution && RollCritical(1000))
                cutting += decimal.Floor(monster.Hp * .1m);
            decimal actual = await SettleMonsterDamageAsync(owner, context.Source, monster, damage,
                cutting, hit.Critical, skill, sweep.Now, false, context.SourceHandle, peers, depth);
            // 无敌、专属副本伤害资格或保护挡下的命中不能先给怪物挂毒、冻结。
            if (actual <= 0 || monster.Hp <= 0 || monster.Removed || monster.Reserved ||
                runtime.Stopped || roles.Get(owner).Hp <= 0)
                continue;
            if (poison)
                await AddMonsterCombatEffectAsync(context.Source, monster, skill,
                    SweepSkillHelper.PoisonEffect, sweep.Now, context.SourceHandle, peers, depth, sweep);
            if (frozen && RollCritical(2000))
                await AddMonsterCombatEffectAsync(context.Source, monster, skill,
                    SweepSkillHelper.FrozenEffect, sweep.Now, context.SourceHandle, peers, depth, sweep);
        }
    }
}
