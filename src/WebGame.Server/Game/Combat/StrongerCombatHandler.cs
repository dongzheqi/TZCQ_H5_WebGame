using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>变强战斗的事务触发、自动复活及所属角色时钟同步。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>一个根命中固定的随机结果，预测和正式扣血复用同一结果。</summary>
    private sealed record StrongerHit(bool ClearStone = false,
        bool Peace = false, bool Disarm = false, bool Freeze = false, bool BanBody = false,
        bool BanAll = false, bool Brand = false, bool BreakShield = false, bool RedName = false);

    /// <summary>复活戒指冷却的本地秒数；固定UI和配置未给出具体时长。</summary>
    private const int ReviveRingCooldownSeconds = 15;

    /// <summary>在来源独立候选中固定一次触发和冷却，不让预测伤害重复抽取。</summary>
    /// <param name="session">真实玩家来源会话。</param><param name="target">当前目标。</param>
    /// <param name="now">单调毫秒。</param><returns>目标候选稍后执行的准确结果。</returns>
    private async Task<StrongerHit> PrepareStrongerHitAsync(ClientSession session, RoleInfo target, long now)
    {
        StrongerHit result = new();
        // 命中路径已持来源账号门，只读权威成长状态，避免每次攻击命中克隆整角色。
        RoleInfo currentSource = roles.Peek(session);
        if (!new[] { 138, 139, 140, 141 }.Any(type => LevelGrowthHelper.Level(currentSource, type, 3) > 0) &&
            LevelGrowthHelper.Level(currentSource, 147, 3) == 0 &&
            currentSource.Game.Attributes.GetValueOrDefault(144) <= 0 &&
            currentSource.Game.Attributes.GetValueOrDefault(170) <= 0 &&
            MainlandEngravingHelper.KillGoldenRate(currentSource, config) <= 0 &&
            !new[] { 2, 3, 5, 6 }.Any(id => CreationGrowthHelper.IsActive(currentSource, 259, id)) &&
            !CreationGrowthHelper.IsActive(currentSource, 258, 6))
            return result;
        await CommitGameplayAsync(session, source =>
        {
            /// <summary>当前已激活来源每次命中只抽一次，并在候选内登记其独立冷却。</summary>
            /// <param name="type">成长类型。</param><param name="id">分支号。</param><param name="key">冷却键。</param>
            /// <returns>本次触发时为真。</returns>
            bool Proc(int type, int id, string key) => LevelGrowthHelper.Level(source, type, id) > 0 &&
                StrongerCombatHelper.Roll(StrongerCombatHelper.Percent(
                    StrongerCombatHelper.Description(source, config, type, id))) &&
                StrongerCombatHelper.Cooldown(source, key, 15);
            Dictionary<int, int> resistance = PrivilegeHelper.SpecialAttributes(target, config);
            bool clear = Proc(138, 3, "holy:stone");
            bool redName = Proc(139, 3, "holy:red-name");
            bool peace = LevelGrowthHelper.Level(source, 140, 3) > resistance.GetValueOrDefault(66) &&
                Proc(140, 3, "holy:peace");
            bool disarm = LevelGrowthHelper.Level(source, 141, 3) > resistance.GetValueOrDefault(65) &&
                Proc(141, 3, "holy:disarm");
            bool freeze = StrongerCombatHelper.CompareLevel(source, target) > 0 &&
                StrongerCombatHelper.Roll((decimal)source.Game.Attributes.GetValueOrDefault(170) / 10000m) &&
                StrongerCombatHelper.Cooldown(source, "level:freeze", 15);
            // 当前通天灵宝等级说明禁全部复活；刻印禁金身保持独立来源和冷却。
            bool body = StrongerCombatHelper.Roll(
                    (decimal)MainlandEngravingHelper.KillGoldenRate(source, config) / 10000m) &&
                StrongerCombatHelper.Cooldown(source, "engraving:body-ban", 15);
            // 抗复活概率有真实面板编号144；按其准确来源仅登记禁全部复活，不复用金身禁断。
            bool all = StrongerCombatHelper.Roll((decimal)source.Game.Attributes.GetValueOrDefault(144) / 10000m) &&
                StrongerCombatHelper.Cooldown(source, "revive:ban", 15);
            all |= Proc(147, 3, "treasure:revive-ban");
            bool brand = CreationGrowthHelper.IsActive(source, 259, 2) && StrongerCombatHelper.Roll(.10m) &&
                StrongerCombatHelper.Cooldown(source, "destruction:brand", 120);
            bool breakShield = StrongerCombatHelper.Active(target, "creation:shield") &&
                CreationGrowthHelper.IsActive(source, 259, 5) && StrongerCombatHelper.Roll(.50m) &&
                StrongerCombatHelper.Cooldown(source, "destruction:break", 120);
            StrongerCombatState state = source.Combat.Stronger;
            if (CreationGrowthHelper.IsActive(source, 258, 6) && StrongerCombatHelper.Cooldown(source, "creation:power", 300))
                state.Ends["creation:power"] = now + 5000;
            if (CreationGrowthHelper.IsActive(source, 259, 6) && StrongerCombatHelper.Cooldown(source, "destruction:power", 300))
                state.Ends["destruction:power"] = now + 5000;
            if (StrongerCombatHelper.Active(source, "creation:power") && StrongerCombatHelper.Roll(.10m)) freeze = true;
            decimal maximum = (decimal)source.Game.Attributes.GetValueOrDefault(867);
            decimal current = source.Combat.Resources.GetValueOrDefault(866);
            if (state.CreationForm > 0 && current < maximum * .40m && CreationGrowthHelper.IsActive(source, 259, 3) &&
                StrongerCombatHelper.Cooldown(source, "destruction:leech", 120))
                state.Ends["destruction:leech"] = now + 5000;
            if (state.CreationForm > 0)
            {
                if (StrongerCombatHelper.Active(source, "destruction:leech")) current += decimal.Floor((maximum - current) * .02m);
                if (StrongerCombatHelper.Active(source, "destruction:power")) current += decimal.Floor(maximum * .002m);
                source.Combat.Resources[866] = Math.Min(maximum, current);
            }
            RoleAttrHelper.Recalculate(source, config);
            result = new(clear, peace, disarm, freeze, body, all, brand, breakShield, redName);
        });
        return result;
    }

    /// <summary>仅在目标伤害候选内落地缴械、回城石和状态，保存失败不提前通知。</summary>
    /// <param name="target">独立目标候选。</param><param name="source">准确玩家来源。</param>
    /// <param name="hit">固定随机结果。</param><param name="now">单调毫秒。</param>
    private void ApplyStrongerHit(RoleInfo target, RoleInfo source, StrongerHit hit, long now)
    {
        StrongerCombatState state = target.Combat.Stronger;
        bool changed = false;
        // 当前有效UI明确增加200罪恶，不能只推送红色而未保存实际数值。
        if (hit.RedName)
        {
            PkFactHelper.Add(target, config, 200);
            changed = true;
        }
        if (hit.ClearStone)
        {
            int stone = CombatEffectHelper.Number(config.Table("SceneBaseConfig"), "backCityStone");
            target.Game.Items.RemoveAll(item => item.ItemId == stone && item.EquipSlot < 0);
            changed = true;
        }
        if (hit.Peace)
        {
            target.Game.PkMode = 2;
            state.Ends["peace"] = now + 3000;
            changed = true;
        }
        if (hit.Disarm)
        {
            ItemInfo? weapon = target.Game.Items.FirstOrDefault(item => item.EquipSlot == 0);
            if (weapon is not null)
            {
                // 无法放入背包时保留武器；不能删除、复制或越过真实背包容量。
                try
                {
                    int index = BagHelper.FreeIndex(target);
                    weapon.EquipSlot = -1;
                    weapon.BagType = 1;
                    weapon.Index = index;
                    state.Ends["disarm"] = now + 3000;
                    changed = true;
                }
                catch (GameplayException) { }
            }
        }
        if (hit.Freeze)
        {
            state.Ends["control"] = now + 3000;
            changed = true;
        }
        if (hit.BanBody)
        {
            state.Ends["body:ban"] = now + 3000;
            changed = true;
        }
        if (hit.BanAll)
        {
            state.Ends["revive:ban"] = now + 3000;
            changed = true;
        }
        if (hit.Brand)
        {
            state.Marks["brand:" + source.ActorId] = now + 5000;
            changed = true;
        }
        if (hit.BreakShield)
        {
            state.Marks["break:" + source.ActorId] = now + 3000;
            changed = true;
        }
        // 没有任何命中附加状态时不重建整份属性面板。
        if (changed)
            RoleAttrHelper.Recalculate(target, config);
    }

    /// <summary>受击之前登记圣龙之魂，怪物和玩家统一消费本次伤害上限。</summary>
    /// <param name="target">独立目标候选。</param><param name="now">单调毫秒。</param>
    private void PrepareStrongerDefense(RoleInfo target, long now)
    {
        StrongerCombatState state = target.Combat.Stronger;
        // 圣龙之魂必须在本次扣血前生效，不能等受击后事件错过致死首击。
        if (LevelGrowthHelper.Level(target, 150, 1) > 0 &&
            StrongerCombatHelper.Cooldown(target, "health:cap", 30))
        {
            state.Ends["health:cap"] = now + 2000;
            state.Values["health:cap"] = StrongerCombatHelper.Percent(
                StrongerCombatHelper.Description(target, config, 150, 1));
            // 只有真正写入圣龙之魂减伤状态时才需要重建属性面板。
            RoleAttrHelper.Recalculate(target, config);
        }
    }

    /// <summary>死亡候选按已激活金身、复活戒指顺序恢复，各来源独立保留冷却。</summary>
    /// <param name="role">已扣到零的候选。</param><returns>实际恢复并保存冷却时为真。</returns>
    private bool TryStrongerAutoRevive(RoleInfo role)
    {
        if (StrongerCombatHelper.Active(role, "revive:ban")) return false;
        if (!StrongerCombatHelper.Active(role, "body:ban") &&
            role.Game.OpenSystems.Contains(875) && LevelGrowthHelper.Level(role, 157, 1) > 0 &&
            StrongerCombatHelper.Roll(role.Game.Attributes.GetValueOrDefault(152) > 0
                ? (decimal)role.Game.Attributes[152] / 10000m : 1) &&
            StrongerCombatHelper.Cooldown(role, "revive:body", (int)Math.Max(15, role.Game.Attributes.GetValueOrDefault(151) / 1000)))
        {
            decimal rate = role.Game.Attributes.GetValueOrDefault(150) > 0
                ? (decimal)role.Game.Attributes[150] / 10000m : .30m;
            role.Hp = Math.Clamp((long)decimal.Floor(role.HpMax * Math.Clamp(rate, 0, 1)), 1, role.HpMax);
            return true;
        }
        if (role.Game.Items.Any(item => item.EquipSlot == 117) &&
            StrongerCombatHelper.Roll(role.Game.Attributes.GetValueOrDefault(140) > 0
                ? (decimal)role.Game.Attributes[140] / 10000m : 1) &&
            StrongerCombatHelper.Cooldown(role, "revive:ring", ReviveRingCooldownSeconds))
        {
            decimal rate = role.Game.Attributes.GetValueOrDefault(141) > 0
                ? (decimal)role.Game.Attributes[141] / 10000m : .30m;
            role.Hp = Math.Clamp((long)decimal.Floor(role.HpMax * Math.Clamp(rate, 0, 1)), 1, role.HpMax);
            return true;
        }
        return false;
    }

    /// <summary>所属角色100ms回调维护创灭恢复与临时状态，不遍历其他角色或场景。</summary>
    /// <param name="session">已经持账号门的准确会话。</param><param name="now">单调毫秒。</param>
    /// <returns>恢复和必要状态同步完成的任务。</returns>
    private async Task TickStrongerCombatAsync(ClientSession session, long now)
    {
        // 只读判定是否有创灭形态或到期状态，普通回调不复制整份角色。
        RoleInfo role = roles.Peek(session);
        StrongerCombatState state = role.Combat.Stronger;
        if (state.CreationForm == 0 && !state.Ends.Any(pair => pair.Value <= now) &&
            !state.Marks.Any(pair => pair.Value <= now)) return;
        bool peaceEnded = state.Ends.TryGetValue("peace", out long peace) && peace <= now;
        RoleInfo after = roles.Update(session, candidate =>
        {
            CreationCombatHelper.Tick(candidate, now);
            foreach (string key in candidate.Combat.Stronger.Ends.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
            {
                candidate.Combat.Stronger.Ends.Remove(key);
                candidate.Combat.Stronger.Values.Remove(key);
            }
            foreach (string key in candidate.Combat.Stronger.Marks.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                candidate.Combat.Stronger.Marks.Remove(key);
            RoleAttrHelper.Recalculate(candidate, config);
        });
        if (peaceEnded) await SendPkModeAsync(session, after);
        if (role.Combat.Stronger.CreationForm != after.Combat.Stronger.CreationForm ||
            role.Combat.Resources.GetValueOrDefault(866) != after.Combat.Resources.GetValueOrDefault(866))
        {
            await SendAsync(session, 0, 8, AttributeState(after));
            await BroadcastCombatAsync(after, 0, 24, EntityAttributeState(after));
            await BroadcastCombatAsync(after, 0, 42, PropertyState(after));
        }
    }

    /// <summary>下发真实S2/70 required double cd；客户端按服务器绝对秒计算剩余。</summary>
    /// <param name="session">接收连接。</param><returns>创灭冷却发送任务。</returns>
    private Task SendStrongerCombatStateAsync(ClientSession session) => SendAsync(session, 2, 70,
        PacketHelper.Write(output => PacketHelper.Double(output, 1,
            // 状态包只读创灭冷却字段，直接读取权威角色，不再为一次同步克隆整角色。
            roles.Peek(session).Game.Counters.GetValueOrDefault("stronger:cd:fusion"))));

    /// <summary>按固定客户端S2/58单个原始double字段同步戒指冷却绝对Unix秒截止时间。</summary>
    /// <param name="session">当前准确角色连接。</param>
    /// <returns>复活戒指冷却状态发送完成的任务。</returns>
    private Task SendReviveRingCooldownAsync(ClientSession session)
    {
        using GameByteWriter writer = new();
        writer.Double(roles.Peek(session).Game.Counters.GetValueOrDefault("stronger:cd:revive:ring"));
        return SendAsync(session, 2, 58, writer.ToArray());
    }
}
