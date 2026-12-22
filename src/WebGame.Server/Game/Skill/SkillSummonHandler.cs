using System.Collections.Concurrent;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>管理技能召唤实体；主人共享100毫秒调度，生命、冷却和计数仍由实体独立持有。</summary>
public sealed partial class NetworkEngine
{
    private readonly ConcurrentDictionary<long, SkillSummonInfo> skillSummons = [];
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<long, SkillSummonInfo>> ownerSkillSummons = [];
    private readonly ConcurrentDictionary<(int Instance, int Scene, long Owner), ConcurrentDictionary<long, SkillSummonInfo>>
        sceneSkillSummons = [];
    private readonly ConcurrentDictionary<Guid, SkillSummonTimerInfo> ownerSkillSummonTimers = [];
    private readonly CancellationTokenSource skillSummonTimersStop = new();
    private long nextSkillSummonHandle = 2_000_000_000_000;

    /// <summary>准确连接拥有的一份召唤调度；任务登记、空列表退出及替换由admission保护。</summary>
    private sealed class SkillSummonTimerInfo
    {
        /// <summary>断线取消只作用于这一准确连接，不影响同账号的新会话。</summary>
        public required ClientSession Owner;
        /// <summary>所有回调及释放完成后结束，由停服和连接退出链在门外等待。</summary>
        public Task Completion = Task.CompletedTask;
    }

    /// <summary>一个真实召唤实例；可变字段由主人的账号门及所属战斗场景门保护。</summary>
    private sealed class SkillSummonInfo
    {
        public required long Handle;
        public required ClientSession Owner;
        public required RoleInfo Snapshot;
        public required long OwnerActorId;
        public required int AccountId;
        public required int InstanceId;
        public required int SceneId;
        public required long SceneOwnerActorId;
        public required int TemplateId;
        public required int RootSkillId;
        /// <summary>与模板共同确定召唤来源，防止军团、冥王和巫妖附属召唤因复用组号互相替换。</summary>
        public required int SourceGroup;
        /// <summary>国战实体所属赛期、剧本和阵营；零赛期表示普通职业召唤。</summary>
        public int CountryWarSeason, CountryWarStory, CountryWarCamp;
        /// <summary>道士职业宝宝在有效期内跨图随行，主人死亡保留，下线清理；不改变配置寿命。</summary>
        public required bool FollowsOwner;
        /// <summary>离开旧图后暂不参与战斗和目标选择，待新图有合法落点再恢复。</summary>
        public bool SceneDetached;
        public required bool IsClone;
        public required double CuttingRate;
        public required double DamageRate;
        public required bool IgnoreDefense;
        public required int[] Skills;
        public required HashSet<int> LearnedSkills;
        public required int[] BaseSkills;
        public required Dictionary<int, double> BaseAttributes;
        public required decimal HpMax;
        public decimal Hp;
        public int X;
        public int Y;
        public long ExpiresAt;
        public long TimerTicks;
        /// <summary>本实体异常后的剩余退避回调，其他宝宝继续正常推进。</summary>
        public int RetryTicks;
        public long NextAttackAt;
        public long NextMoveAt;
        /// <summary>最后一条通过完整资格校验的客户端驱动时间；冷却期间的合法请求仍维持驱动。</summary>
        public long LastClientDriveAt;
        /// <summary>客户端驱动保护截止；已批准移动或本次技能冷却结束后另留1500毫秒接管余量。</summary>
        public long ClientDriveUntil;
        /// <summary>最后一次在锁内接受原地停止包的时间，仅用于合并100毫秒内的重复停止。</summary>
        public long LastClientStopAt;
        /// <summary>客户端发起但仍按服务端耗时推进的路径，不用请求坐标直接改写实际位置。</summary>
        public MovementState? ClientMovement;
        public bool Removed;
        /// <summary>移除占位，防止寿命回调与重放请求重复执行死亡契约及清理。</summary>
        public int Removing;
        public readonly Dictionary<int, long> Cooldowns = [];
        public readonly List<SkillCastRuntime> Casts = [];
        /// <summary>本实体独立的效果状态，公开给同场景目标及防御执行层。</summary>
        public RoleCombatState Combat => Snapshot.Combat;
    }

    /// <summary>在调用方已持主人账号门及战斗场景门时创建独立实体，同类重施替换旧实例。</summary>
    /// <param name="owner">准确主人连接。</param><param name="source">主人的当前快照。</param>
    /// <param name="action">脚本或效果明确给出的召唤参数。</param>
    /// <param name="peers">已持账号门的同场景参与者，用于选择不重叠的落点。</param>
    /// <returns>实体及技能池通知完成的任务。</returns>
    private async Task CreateSkillSummonsAsync(ClientSession owner, RoleInfo source, SkillAction action,
        ClientSession[] peers)
    {
        if (!IsCombatOwner(owner) || source.Hp <= 0)
            return;
        if (action.Count is < 1 or > 32 || action.DurationMilliseconds < 0 ||
            !double.IsFinite(action.AttributeRate) || action.AttributeRate < 0 ||
            !double.IsFinite(action.CuttingRate) || action.CuttingRate < 0 ||
            !double.IsFinite(action.DamageRate) || action.DamageRate < 0)
            throw new InvalidDataException("召唤数量、时长或继承比例无效。");
        int templateId = action.IsClone ? 10 : action.SummonTemplateId;
        JsonElement template = default;
        if (!action.IsClone && !config.TryEntry("MonstersConfig", templateId, out template))
            throw new GameplayException("召唤模板不存在。");
        int[] skills = SummonSkills(source, action, template);
        if (skills.Length == 0)
            throw new GameplayException("召唤模板尚无可执行的攻击技能。");
        ConcurrentDictionary<long, SkillSummonInfo> owned = ownerSkillSummons.GetOrAdd(owner.Id, _ => new());
        int sourceGroup = action.SummonSourceGroup == 0 ? action.SkillId : action.SummonSourceGroup;
        bool followsOwner = source.Job == 3 && !action.IsClone;
        // 同一效果来源只保留最新一批；五个军团效果不能因根技能相同互相删除。
        SkillSummonInfo[] previous = owned.Values.Where(value => value.SourceGroup == sourceGroup &&
            value.TemplateId == templateId && !value.Removed && value.Hp > 0 &&
            (value.ExpiresAt == 0 || value.ExpiresAt > Environment.TickCount64)).ToArray();
        if (action.MaximumOwnedCount <= 0)
            foreach (SkillSummonInfo old in previous)
                await RemoveSkillSummonOwnedAsync(old, true);
        int count = action.MaximumOwnedCount <= 0 ? action.Count :
            Math.Min(action.Count, Math.Max(0, action.MaximumOwnedCount - previous.Length));
        for (int index = 0; index < count; index++)
        {
            // 每次创建重新选择空格，刚登记的同批实体也会占位；堵满时不堆叠在主人身上。
            (int X, int Y)? position = FindSkillSummonPosition(source, action.X, action.Y, peers);
            if (position is null)
                break;
            RoleInfo snapshot = SummonSnapshot(source, action, template);
            long handle = Interlocked.Increment(ref nextSkillSummonHandle);
            SkillSummonInfo summon = new()
            {
                Handle = handle, Owner = owner, Snapshot = snapshot, OwnerActorId = source.ActorId,
                AccountId = source.AccountId, InstanceId = source.InstanceId, SceneId = source.MapId,
                SceneOwnerActorId = SceneOwnerActorId(source), TemplateId = templateId,
                SourceGroup = sourceGroup, FollowsOwner = followsOwner,
                RootSkillId = action.SkillId, IsClone = action.IsClone, Skills = skills,
                BaseSkills = skills, LearnedSkills = action.InheritSkills
                    ? SkillHelper.AllSkillIds(source, config).ToHashSet() : skills.ToHashSet(),
                BaseAttributes = new(snapshot.Game.Attributes),
                CuttingRate = action.CuttingRate, DamageRate = action.DamageRate,
                IgnoreDefense = action.IgnoreDefense, X = position.Value.X, Y = position.Value.Y,
                HpMax = Math.Max(1, (decimal)snapshot.Game.Attributes.GetValueOrDefault(2, snapshot.HpMax)),
                LastClientDriveAt = Environment.TickCount64,
                ClientDriveUntil = checked(Environment.TickCount64 + 1500),
                // 跨图随行和寿命独立：有时限仍按原始截止时间到期，不因换图续时。
                ExpiresAt = action.DurationMilliseconds == 0 ? 0 :
                    checked(Environment.TickCount64 + action.DurationMilliseconds)
            };
            summon.Hp = summon.HpMax;
            // 两个职业召唤按明确周期首次释放，不能出生时立即嘲讽或新星。
            if (templateId is 99907000 or 99908000)
            {
                foreach (int skill in skills.Where(value => value is 89970000 or 89960000))
                {
                    JsonElement skillEntry = config.Entry("SkillsConfig", skill);
                    summon.Cooldowns[skill / 1000] = checked(Environment.TickCount64 +
                        (long)Math.Ceiling(CombatEffectHelper.Value(SkillDescription(skillEntry), "cd")));
                }
            }
            // 停服设置stopping与时钟登记共用短锁，确保等待快照不会漏掉刚创建的任务。
            lock (admission)
            {
                if (stopping || skillSummonTimersStop.IsCancellationRequested || !IsCombatOwner(owner))
                    return;
                skillSummons[handle] = summon;
                owned[handle] = summon;
                sceneSkillSummons.GetOrAdd((summon.InstanceId, summon.SceneId, summon.SceneOwnerActorId),
                    _ => new())[handle] = summon;
                StartSkillSummonTimerOwned(owner);
            }
            await BroadcastCombatAsync(source, 0, 4, SkillSummonState(summon));
            await BroadcastCombatAsync(source, 2, 20, SkillSummonSkills(summon));
            await ApplyOwnedSkillSummonAurasAsync(source, summon, peers);
        }
    }

    /// <summary>新实体出现后补齐主人准确已学的常驻召唤光环，不复制主动黄泉号令或预览能力。</summary>
    /// <param name="source">已持账号门的主人快照。</param><param name="summon">刚登记并同步的实体。</param>
    /// <param name="peers">同场景已锁角色。</param><returns>光环及面板同步完成的任务。</returns>
    private async Task ApplyOwnedSkillSummonAurasAsync(RoleInfo source, SkillSummonInfo summon,
        ClientSession[] peers)
    {
        foreach ((int slot, int skill) in new[] { (10, 89080000), (13, 89110000) })
        {
            // 两项真实配置均为cond13及八格召唤光环；远处尸体召唤不能提前取得范围外加持。
            if (!SkillUiRuleHelper.Has(source, config, slot, 3, 1) ||
                Distance(source.X, source.Y, summon.X, summon.Y) > 8)
                continue;
            SkillContext context = new(config, source, skill, EntityHandle(source), summon.Handle,
                summon.X, summon.Y, Environment.TickCount64, SkillHelper.AllSkillIds(source, config).ToHashSet());
            await AddSkillSummonEffectTreeAsync(context, summon, skill, [], 0, peers, 0);
            if (summon.Removed)
                return;
        }
    }

    /// <summary>在指定位置附近寻找可达空格，排除同场景角色、怪物及已经登记的召唤。</summary>
    /// <param name="source">可信主人位置和场景。</param><param name="centerX">脚本指定横坐标。</param>
    /// <param name="centerY">脚本指定纵坐标。</param><param name="peers">已经锁定的同场景角色。</param>
    /// <param name="radius">搜索半径，默认沿用技能召唤的三格范围。</param>
    /// <returns>最近合法空格；周围堵满时为空。</returns>
    private (int X, int Y)? FindSkillSummonPosition(RoleInfo source, int centerX, int centerY,
        ClientSession[] peers, int radius = 3)
    {
        HashSet<(int, int)> occupied = peers.Select(peer => roles.GetPosition(peer))
            .Where(position => position.Alive).Select(position => (position.X, position.Y)).ToHashSet();
        if (monsters.TryGetValue((source.InstanceId, source.MapId, SceneOwnerActorId(source)), out List<MonsterInfo>? list))
            occupied.UnionWith(list.Where(value => value.Hp > 0 && !value.Reserved)
                .Select(value => (value.Spawn.X, value.Spawn.Y)));
        occupied.UnionWith(GetSkillSummons(source).Select(value => (value.X, value.Y)));
        // 尚在保存的国战召唤已预留落点，普通职业召唤也不能抢占该空格。
        occupied.UnionWith(countryWarSummonReservations.Values.Where(value =>
            value.InstanceId == source.InstanceId && value.SceneId == source.MapId &&
            value.SceneOwnerActorId == SceneOwnerActorId(source)).Select(value => (value.X, value.Y)));
        SceneInfo map = config.GetMap(source.InstanceId, source.MapId);
        return (from dx in Enumerable.Range(-radius, radius * 2 + 1)
                from dy in Enumerable.Range(-radius, radius * 2 + 1)
                let x = centerX + dx
                let y = centerY + dy
                where !occupied.Contains((x, y)) &&
                    map.IsWalkable(x, y) && MapHelper.CanMove(map, centerX, centerY, x, y)
                orderby Distance(centerX, centerY, x, y), x, y
                select ((int X, int Y)?)(x, y)).FirstOrDefault();
    }

    /// <summary>从主人施法时的无Buff常驻面板取得独立召唤面板，切割按准确技能说明单独继承。</summary>
    /// <param name="source">包含装备和道具等持久来源的主人快照。</param><param name="action">继承规则。</param>
    /// <param name="template">普通召唤模板，分身可为空。</param>
    /// <returns>不共享属性分层、Buff、效果或冷却的快照；缺少移动耗时时使用本地300毫秒每格。</returns>
    private RoleInfo SummonSnapshot(RoleInfo source, SkillAction action, JsonElement template)
    {
        // 已结算的装备百分比只继承一次，不能从最终面板反扣临时Buff。
        Dictionary<int, double> inheritedAttributes = RoleAttrHelper.GetInheritableAttributes(source, config);
        RoleInfo result = source.Clone();
        result.Combat = new();
        result.Game.Buffs.Clear();
        result.AttributeLayers = new();
        result.SkillCooldownEnds.Clear();
        result.PublicAttackCooldownEnd = 0;
        result.Game.Attributes.Clear();
        if (action.IsClone)
        {
            double inheritance = action.AttributeRate + PermanentItemRuleHelper.CloneInheritanceBonus(source);
            bool inheritsCritical = PermanentItemRuleHelper.CloneInheritsCritical(source);
            foreach ((int type, double value) in inheritedAttributes)
            {
                // 普通分身不复制暴击与暴伤；永久资格明确激活后再授予对应继承来源。
                if (type is 79 or 81 or 83 && !inheritsCritical)
                    continue;
                // TQ328文案未给比例：本地按完整常驻暴击面板继承，独立于普通属性继承率。
                double rate = type is 79 or 81 or 83 ? 1 :
                    type == 68 ? action.CuttingRate : inheritance;
                result.Game.Attributes[type] = Math.Max(0, Math.Truncate(value * rate));
            }
        }
        else
        {
            // 模板的移动、抗性等固有能力保留，基础属性和切割不沿用占位值。
            foreach (JsonElement attribute in template.GetProperty("attrs").EnumerateArray())
            {
                int type = attribute.GetProperty("type").GetInt32();
                if (type is 0 or 1 or 68 or >= 2 and <= 13)
                    continue;
                result.Game.Attributes[type] = Math.Max(0, Math.Truncate(attribute.GetProperty("value").GetDouble()));
            }
            // 本地补足：UI未明确基础继承率时沿配置d倍率，来源按用户要求取装备道具结算后的无Buff面板。
            for (int type = 2; type <= 13; type++)
                result.Game.Attributes[type] = Math.Max(0,
                    Math.Truncate(inheritedAttributes.GetValueOrDefault(type) * action.AttributeRate));
            // 憎恶明确继承100%生命，不能受普通基础继承倍率影响。
            if (action.SummonTemplateId == 99907000 &&
                SkillUiRuleHelper.Has(source, config, 11, 3, 1))
                result.Game.Attributes[2] = Math.Max(1, inheritedAttributes.GetValueOrDefault(2, 1));
            // 召唤动作的默认CuttingRate=1不授予宝宝切割，只有准确已学技能的明确UI可以继承。
            result.Game.Attributes[68] = Math.Max(0, Math.Truncate(
                inheritedAttributes.GetValueOrDefault(68) * SkillSummonCuttingRate(source, action.SummonTemplateId)));
        }
        // 本地默认节奏只补缺值；客户端公布的73/75与服务端最终节奏在同一处换算。
        if (result.Game.Attributes.GetValueOrDefault(73) <= 0)
            result.Game.Attributes[73] = 1000;
        if (result.Game.Attributes.GetValueOrDefault(75) <= 0)
            result.Game.Attributes[75] = 300;
        NormalizeSkillSummonAttributes(result.Game.Attributes);
        result.AttributeLayers.WithoutBuff = new(result.Game.Attributes);
        // 实体和施法快照共享同一上限；不把主人的当前生命当上限，也不再按int截断继承。
        result.HpMax = (long)result.Game.Attributes[2];
        result.Hp = result.HpMax;
        result.MpMax = (long)result.Game.Attributes.GetValueOrDefault(3);
        result.Mp = result.MpMax;
        return result;
    }

    /// <summary>把召唤继承及自身Buff面板统一裁至double精确整数范围，保持真实实体与RoleInfo快照一致。</summary>
    /// <param name="attributes">本实体独立持有的属性面板；生命上限至少为一。</param>
    /// <exception cref="InvalidDataException">继承或Buff计算产生非有限数值。</exception>
    private static void NormalizeSkillSummonAttributes(Dictionary<int, double> attributes)
    {
        foreach (int type in attributes.Keys.ToArray())
        {
            if (!double.IsFinite(attributes[type]))
                throw new InvalidDataException("召唤属性计算溢出。");
            attributes[type] = Math.Clamp(Math.Truncate(attributes[type]), 0, BagHelper.MaximumExactInteger);
        }
        attributes[2] = Math.Max(1, attributes.GetValueOrDefault(2, 1));
    }

    /// <summary>按真实宝宝模板和主人准确学习分支读取独立切割继承率，未说明的召唤不继承。</summary>
    /// <param name="source">主人已学技能事实，不能使用展示槽或其他职业预览。</param>
    /// <param name="templateId">实际创建的MonstersConfig模板编号。</param>
    /// <returns>以无Buff常驻切割为基数的比例，没有明确继承来源时为零。</returns>
    private double SkillSummonCuttingRate(RoleInfo source, int templateId)
    {
        int slot = templateId switch
        {
            99901000 or 99918000 => 7,
            99909000 or 99919000 => 8,
            99902000 or 99903000 or 99904000 or 99905000 or 99906000 => 9,
            99907000 => 11,
            99908000 => 16,
            _ => 0
        };
        if (slot == 0 || !SkillUiRuleHelper.Has(source, config, slot, 3, 1))
            return 0;
        return slot switch { 9 => .01, 16 => .05, _ => .02 };
    }

    /// <summary>将月灵配置中尚未还原公式的攻击参数转为本地道术区间，其余攻击类型保持原值。</summary>
    /// <param name="sourceHandle">施法来源的独立实体句柄。</param>
    /// <param name="configuredAttribute">固定技能配置指定的攻击属性。</param>
    /// <returns>伤害计算使用的攻击下限属性编号；不修改或复用118/119真实面板值。</returns>
    private int ResolveSkillSummonAttackType(long sourceHandle, int configuredAttribute) =>
        configuredAttribute == 118 && TryGetSkillSummon(sourceHandle, out SkillSummonInfo? summon) &&
        summon!.TemplateId == 70000 ? 8 : configuredAttribute;

    /// <summary>按真实AI模板或已学技能继承生成技能池，并排除再召唤形成无限实体链。</summary>
    /// <param name="source">主人快照。</param><param name="action">技能继承标志。</param>
    /// <param name="template">怪物配置。</param><returns>能力已经登记且不会递归召唤的技能编号。</returns>
    private int[] SummonSkills(RoleInfo source, SkillAction action, JsonElement template)
    {
        IEnumerable<int> candidates;
        if (action.InheritSkills)
            candidates = SkillHelper.SkillIds(source, config);
        else
        {
            int aiId = CombatEffectHelper.Number(template, "ai");
            if (!config.TryEntry("AiCfgClient", aiId, out JsonElement ai) ||
                !ai.TryGetProperty("skills", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
                return [];
            int offset = CombatEffectHelper.Number(template, "skillLevel");
            candidates = list.EnumerateArray().Select(value => checked(value.GetInt32() + offset)).ToArray();
        }
        return candidates.Distinct().Where(id => !SkillContainsSummon(id, [], 0) &&
            CanExecuteSkillClosure(id, [])).ToArray();
    }

    /// <summary>在根施法扣费前验证普通召唤的模板和真实AI技能，先截断召唤递归再检查技能闭包。</summary>
    /// <param name="templateId">真实MonstersConfig编号。</param>
    /// <returns>模板具有属性和至少一个可执行非递归技能时为真。</returns>
    private bool CanCreateSkillSummonTemplate(int templateId)
    {
        if (!config.TryEntry("MonstersConfig", templateId, out JsonElement template) ||
            !template.TryGetProperty("attrs", out JsonElement attributes) ||
            attributes.ValueKind != JsonValueKind.Array)
            return false;
        return SummonSkills(new RoleInfo(), new SkillAction { SummonTemplateId = templateId }, template).Length > 0;
    }

    /// <summary>检查继承技能的召唤闭包；任何召唤子技能或召唤效果都禁止由召唤再次触发。</summary>
    /// <param name="id">候选技能。</param><param name="visited">当前依赖路径。</param>
    /// <param name="depth">递归深度。</param><returns>包含召唤、循环或不可解析依赖时为真。</returns>
    private bool SkillContainsSummon(int id, HashSet<int> visited, int depth)
    {
        if (depth >= 8 || !visited.Add(id) ||
            !config.TryEntry("SkillsConfig", id, out JsonElement entry))
            return true;
        if (CombatEffectHelper.Number(entry, "calcType", -1) == 8)
            return true;
        foreach (string field in new[] { "selfEff", "tarEff", "otarEff" })
        {
            if (!entry.TryGetProperty(field, out JsonElement effects) || effects.ValueKind != JsonValueKind.Array)
                continue;
            foreach (JsonElement effect in effects.EnumerateArray())
                if (config.TryEntry("EffectsConfig", effect.GetInt32(), out JsonElement definition) &&
                    EffectContainsSummon(definition, []))
                    return true;
        }
        // 被动追加技能同样属于技能闭包；遗漏它会让召唤绕过递归创建限制。
        foreach (string field in new[] { "otherSkills", "passsiveSkills" })
        {
            if (entry.TryGetProperty(field, out JsonElement children) &&
                children.ValueKind == JsonValueKind.Array && children.EnumerateArray().Any(child =>
                    SkillContainsSummon(child.GetInt32(), new(visited), depth + 1)))
                return true;
        }
        return false;
    }

    /// <summary>沿联合效果检查实体创建，不把普通联合容器误当成召唤。</summary>
    /// <param name="definition">效果配置。</param><param name="visited">已访问的效果编号。</param>
    /// <returns>包含实体创建或无界依赖时为真。</returns>
    private bool EffectContainsSummon(JsonElement definition, HashSet<int> visited)
    {
        if (visited.Count >= 32 || !visited.Add(CombatEffectHelper.Number(definition, "id")))
            return true;
        if (CombatEffectHelper.Number(definition, "type") is 5 or 13)
            return true;
        return LinkedCombatEffects(definition).Any(id =>
            !config.TryEntry("EffectsConfig", id, out JsonElement child) ||
            EffectContainsSummon(child, new(visited)));
    }

    /// <summary>在准入锁内登记准确连接的唯一召唤时钟；新实体不会和空列表退出发生丢失唤醒。</summary>
    /// <param name="owner">刚登记实体的准确主人；调用方持有admission短锁。</param>
    private void StartSkillSummonTimerOwned(ClientSession owner)
    {
        if (stopping || skillSummonTimersStop.IsCancellationRequested ||
            owner.InputStop.IsCancellationRequested || !IsCombatOwner(owner) ||
            ownerSkillSummonTimers.ContainsKey(owner.Id))
            return;
        SkillSummonTimerInfo scheduler = new() { Owner = owner };
        ownerSkillSummonTimers[owner.Id] = scheduler;
        scheduler.Completion = RunSkillSummonTimerAsync(scheduler);
    }

    /// <summary>每个主人只取一次场景及账号门，依次推进其宝宝；实体冷却、计数和异常退避独立。</summary>
    /// <param name="scheduler">准确连接本次登记的调度身份。</param>
    /// <returns>断线、停服或全部实体撤销且在途回调结束后完成的任务。</returns>
    private async Task RunSkillSummonTimerAsync(SkillSummonTimerInfo scheduler)
    {
        ClientSession owner = scheduler.Owner;
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(100));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            owner.InputStop.Token, skillSummonTimersStop.Token);
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                // 主动换图会短暂Ready=false，随行宝宝仍需保留调度，等新图入场后继续推进。
                if (stopping || owner.Superseded || owner.InputStop.IsCancellationRequested)
                    break;
                SkillSummonInfo[] batch;
                lock (admission)
                {
                    batch = ownerSkillSummons.TryGetValue(owner.Id, out var owned)
                        ? owned.Values.Where(value => !value.Removed).ToArray() : [];
                    if (batch.Length == 0)
                    {
                        // 与创建登记共用短锁；随后出现的新宝宝会启动新的调度，旧finally不能删除它。
                        ownerSkillSummonTimers.TryRemove(
                            new KeyValuePair<Guid, SkillSummonTimerInfo>(owner.Id, scheduler));
                        return;
                    }
                }
                List<SkillSummonInfo> due = [];
                foreach (SkillSummonInfo summon in batch)
                {
                    summon.TimerTicks = summon.TimerTicks == long.MaxValue ? 1 : summon.TimerTicks + 1;
                    if (summon.RetryTicks > 0)
                        summon.RetryTicks--;
                    else
                        due.Add(summon);
                }
                if (due.Count == 0)
                    continue;
                long startedAt = Environment.TickCount64;
                try
                {
                    // 没有脚本、效果或被动检查时只推进已批准路径，不为纯坐标插值锁住全场账号。
                    if (!await TryAdvanceClientSkillSummonMovementAsync(owner, due))
                    {
                        foreach (SkillSummonInfo summon in due)
                        {
                            if (stop.IsCancellationRequested)
                                break;
                            if (summon.Removed)
                                continue;
                            try
                            {
                                // 每只宝宝单独拿场景门，缩短单次持门时间，避免多只宝宝阻塞玩家请求。
                                await WithSkillSceneAsync(owner, async (ownerRole, sessions) =>
                                {
                                    // 等待门期间宝宝可能已被移除，进入回调后再确认一次。
                                    if (summon.Removed)
                                        return;
                                    // 每次重新进入共享门都使用最新主人权威引用。
                                    await AdvanceSkillSummonOwnedAsync(summon, ownerRole, sessions);
                                });
                            }
                            catch (Exception exception) when (exception is not OperationCanceledException ||
                                !stop.IsCancellationRequested)
                            {
                                summon.RetryTicks = 50;
                                UIMessage.SendLogger($"召唤 {summon.Handle} 时钟暂缓：{exception.GetType().Name}，{exception.Message}");
                            }
                        }
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException ||
                    !stop.IsCancellationRequested)
                {
                    // 取得共享门本身失败才让本批退避；单只脚本故障已在内部隔离。
                    foreach (SkillSummonInfo summon in due)
                        summon.RetryTicks = 50;
                    UIMessage.SendLogger($"角色 {owner.ActorId} 召唤调度暂缓：{exception.GetType().Name}，{exception.Message}");
                }
                // 超时回调丢弃合并的待处理tick，避免技能多段在锁释放后立即追赶。
                if (Environment.TickCount64 - startedAt >= 100)
                    await timer.WaitForNextTickAsync(stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            lock (admission)
                ownerSkillSummonTimers.TryRemove(
                    new KeyValuePair<Guid, SkillSummonTimerInfo>(owner.Id, scheduler));
        }
    }

    /// <summary>仅对活跃客户端驱动的无效果宝宝推进路径；需要战斗维护时释放当前门后交回完整场景路径。</summary>
    /// <param name="owner">本调度准确主人连接。</param><param name="due">本tick需要推进的宝宝快照。</param>
    /// <returns>全部只需纯位置推进且已完成时为真；返回假时未改变任何宝宝状态。</returns>
    private async Task<bool> TryAdvanceClientSkillSummonMovementAsync(ClientSession owner,
        List<SkillSummonInfo> due)
    {
        SemaphoreSlim account = AccountGate(owner.AccountId);
        await account.WaitAsync(owner.InputStop.Token);
        try
        {
            if (!IsCombatOwner(owner) || !roles.GetPosition(owner).Alive)
                return false;
            var sceneKey = owner.SceneKey;
            SemaphoreSlim scene = CombatGate(sceneKey.InstanceId, sceneKey.MapId, sceneKey.OwnerActorId);
            await scene.WaitAsync(owner.InputStop.Token);
            try
            {
                long now = Environment.TickCount64;
                // 成组校验完成前不推进任何实例；不能在持单账号门时升级为全场账号锁。
                if (!IsCombatOwner(owner) || due.Any(summon =>
                        !ReferenceEquals(summon.Owner, owner) || summon.Removed || summon.SceneDetached ||
                        summon.CountryWarSeason > 0 || summon.Hp <= 0 ||
                        summon.ExpiresAt != 0 && summon.ExpiresAt <= now ||
                        summon.InstanceId != sceneKey.InstanceId || summon.SceneId != sceneKey.MapId ||
                        summon.SceneOwnerActorId != sceneKey.OwnerActorId ||
                        now >= Volatile.Read(ref summon.ClientDriveUntil) && summon.ClientMovement is null ||
                        summon.Casts.Count != 0 || summon.Combat.Effects.Count != 0 ||
                        summon.TimerTicks % 10 == 0))
                    return false;
                foreach (SkillSummonInfo summon in due)
                {
                    AdvanceSkillSummonClientMovement(summon, now);
                    // 与完整维护的空效果回调保持相同计数，不改变后续周期的相位。
                    RoleCombatState state = summon.Combat;
                    state.Ticks = state.Ticks == long.MaxValue ? 1 : state.Ticks + 1;
                }
                return true;
            }
            finally { scene.Release(); }
        }
        finally { account.Release(); }
    }

    /// <summary>在账号与场景门内重新验证归属、寿命，逐段执行自身技能及按独立冷却选择攻击。</summary>
    /// <param name="summon">本次实例。</param><param name="ownerRole">重新验证后的主人。</param>
    /// <param name="sessions">已经升序锁定的同场景会话。</param><returns>本次动作同步完成的任务。</returns>
    private async Task AdvanceSkillSummonOwnedAsync(SkillSummonInfo summon, RoleInfo ownerRole,
        ClientSession[] sessions)
    {
        long now = Environment.TickCount64;
        // 换图期间不销毁道士宝宝；新图尚无空格时保留本体，后续自身回调再尝试。
        if (summon.SceneDetached)
        {
            await AttachFollowingSkillSummonOwnedAsync(summon, ownerRole, sessions);
            return;
        }
        if (!IsCombatOwner(summon.Owner) || ownerRole.Hp <= 0 && !summon.FollowsOwner ||
            ownerRole.InstanceId != summon.InstanceId || ownerRole.MapId != summon.SceneId ||
            SceneOwnerActorId(ownerRole) != summon.SceneOwnerActorId ||
            summon.Hp <= 0 || summon.ExpiresAt != 0 && summon.ExpiresAt <= now)
        {
            await RemoveSkillSummonOwnedAsync(summon, true, naturalEnd:
                IsCombatOwner(summon.Owner) && ownerRole.Hp > 0 &&
                ownerRole.InstanceId == summon.InstanceId && ownerRole.MapId == summon.SceneId &&
                (summon.Hp <= 0 || summon.ExpiresAt != 0 && summon.ExpiresAt <= now));
            return;
        }
        if (ownerRole.Hp > 0)
            AdvanceSkillSummonClientMovement(summon, now);
        else
        {
            summon.ClientMovement = null;
            Volatile.Write(ref summon.LastClientStopAt, 0);
        }
        await AdvanceSkillSummonEffectsOwnedAsync(summon, now, sessions);
        if (summon.Removed)
            return;
        // 主人死亡不清宝宝，也不让宝宝趁主人死亡继续发动技能；自身负面效果仍正常结算。
        if (ownerRole.Hp <= 0)
            return;
        if (summon.TimerTicks % 10 == 0)
        {
            SkillContext state = new(config, CurrentSummonSnapshot(summon), 0, summon.Handle,
                summon.Handle, summon.X, summon.Y, now, summon.LearnedSkills);
            SkillCastRuntime passive = new() { Context = state, Chain = new SkillExecution(0), RetainUntil = now };
            await TriggerSummonSkillPassivesAsync(summon.Owner, passive, state,
                new SkillEvent(SkillEventKind.StateCheck, 0, summon.Handle), sessions, 0);
            if (passive.Scripts.Any(value => !value.Script.IsFinished))
                summon.Casts.Add(passive);
        }
        if (summon.Removed || summon.Hp <= 0)
            return;
        foreach (SkillCastRuntime runtime in summon.Casts.ToArray())
        {
            foreach ((ISkillScript script, SkillContext original) in runtime.Scripts.ToArray())
            {
                // 每段重取目标效果与本体状态，移除后的脚本不能继续产生动作。
                if (summon.Removed || summon.Hp <= 0 || runtime.Stopped)
                    break;
                SkillContext context = RefreshSkillContext(original with
                { Source = CurrentSummonSnapshot(summon) }, ownerRole, sessions, now);
                foreach (SkillAction action in script.Tick(context))
                {
                    if (summon.Removed || summon.Hp <= 0 || runtime.Stopped)
                        break;
                    if (action.Kind != SkillActionKind.Summon)
                        await ResolveSkillActionAsync(summon.Owner, runtime, context, action, sessions, 0);
                }
            }
            if (runtime.Stopped || runtime.Scripts.All(value => value.Script.IsFinished))
            {
                // 正常完成也走统一终止链，保证后续脚本的清理钩子不会遗漏。
                StopSkillRuntime(runtime, now);
                summon.Casts.Remove(runtime);
            }
        }
        if (summon.Removed || summon.Hp <= 0)
            return;
        // 国战AI沿同一实例时钟、控制和效果推进，敌友及赛期生命周期由专属执行层验证。
        if (summon.CountryWarSeason > 0)
        {
            await AdvanceCountryWarSummonOwnedAsync(summon, ownerRole, sessions, now);
            return;
        }
        await AdvanceSummonSkillFearOwnedAsync(summon, sessions, now);
        // 本地规则：有效路径和本次技能冷却结束后再留1500毫秒，期间不让AI争抢客户端控制。
        if (now < Volatile.Read(ref summon.ClientDriveUntil) || summon.ClientMovement is not null)
            return;
        if (!CombatEffectHelper.CanCast(summon.Snapshot, config))
            return;
        // 地形边缘或障碍会让宝宝反复寻路失败，与主人超过6格时直接拉回身边，避免永久卡在远处。
        if (summon.FollowsOwner && Distance(summon.X, summon.Y, ownerRole.X, ownerRole.Y) > 6)
        {
            await TeleportSkillSummonToOwnerOwnedAsync(summon, ownerRole, sessions);
            return;
        }
        // 主动AI只寻找当前场景怪物，召唤不会自行发起玩家PK。
        MonsterInfo? target = monsters.TryGetValue((summon.InstanceId, summon.SceneId, summon.SceneOwnerActorId), out List<MonsterInfo>? list)
            ? list.Where(value => value.Hp > 0 && !value.Reserved &&
                    Distance(summon.X, summon.Y, value.Spawn.X, value.Spawn.Y) <= 16)
                .OrderByDescending(value => value.TargetActorId == summon.OwnerActorId)
                .ThenBy(value => Distance(summon.X, summon.Y, value.Spawn.X, value.Spawn.Y))
                .ThenBy(value => value.Handle).FirstOrDefault() : null;
        if (target is null)
        {
            // 无怪时贴到主人身边1格；主人跑过来压在同一格时由移动逻辑让位到相邻空格。
            if (Distance(summon.X, summon.Y, ownerRole.X, ownerRole.Y) > 1)
                await MoveSkillSummonOwnedAsync(summon, ownerRole.X, ownerRole.Y, sessions, followOwner: true);
            return;
        }
        if (now < summon.NextAttackAt)
            return;
        // 长周期技能就绪时优先施放，避免列表首位短CD普攻永久饿死新星与嘲讽。
        foreach (int skill in summon.Skills.OrderByDescending(id =>
                     CombatEffectHelper.Value(SkillDescription(
                         config.Entry("SkillsConfig", id)), "cd")))
        {
            if (await TryCastSkillSummonOwnedAsync(summon, ownerRole, skill, target.Handle,
                    target.Spawn.X, target.Spawn.Y, sessions, now))
                return;
        }
        await MoveSkillSummonOwnedAsync(summon, target.Spawn.X, target.Spawn.Y, sessions);
    }

    /// <summary>接受自有普通宝宝的原生技能请求；不完成主人路径，也不使用主人的技能资源和冷却。</summary>
    /// <param name="session">准确主人连接。</param><param name="request">已完整解码的原生技能请求。</param>
    /// <returns>同场景校验及本次技能动作完成的任务；无效或冷却中的请求不产生伤害。</returns>
    private Task AttackClientSkillSummonAsync(ClientSession session, Protocol.c2sUseSkill request)
    {
        // 只作无副作用的提前筛选；真正归属和场景资格仍在账号门、战斗门内重验。
        if (!double.IsFinite(request.Handle) || request.Handle != Math.Truncate(request.Handle) ||
            request.Handle <= 0 || request.Handle > 9_007_199_254_740_991d ||
            !TryGetSkillSummon((long)request.Handle, out SkillSummonInfo? initial) || initial is null ||
            !ReferenceEquals(initial.Owner, session) || initial.CountryWarSeason > 0)
            return Task.CompletedTask;
        return WithSkillSceneAsync(session, async (ownerRole, peers) =>
        {
            if (!double.IsFinite(request.Handle) || request.Handle != Math.Truncate(request.Handle) ||
                request.Handle <= 0 || request.Handle > 9_007_199_254_740_991d ||
                !TryGetSkillSummon((long)request.Handle, out SkillSummonInfo? summon) || summon is null ||
                !ReferenceEquals(summon.Owner, session) || summon.CountryWarSeason > 0 ||
                summon.OwnerActorId != ownerRole.ActorId || ownerRole.Hp <= 0 ||
                summon.InstanceId != ownerRole.InstanceId || summon.SceneId != ownerRole.MapId ||
                summon.SceneOwnerActorId != SceneOwnerActorId(ownerRole))
                return;
            long now = Environment.TickCount64;
            AdvanceSkillSummonClientMovement(summon, now);
            // 允许客户端预测坐标存在小幅偏差，实际范围仍按服务端权威坐标校验，避免抖动导致技能被静默丢弃。
            if (Math.Abs((long)request.CurX - summon.X) > 2 ||
                Math.Abs((long)request.CurY - summon.Y) > 2)
                return;
            await TryCastSkillSummonOwnedAsync(summon, ownerRole, request.Id,
                (long)request.TarHand, request.CenterX, request.CenterY, peers, now, clientDriven: true);
        });
    }

    /// <summary>客户端和补位AI共用宝宝施法；先核对实际技能、目标和范围，再消费宝宝自身资源。</summary>
    /// <param name="summon">已锁定的存活宝宝。</param><param name="ownerRole">准确主人快照。</param>
    /// <param name="skill">请求的真实技能编号。</param><param name="targetHandle">请求或AI选定的目标句柄。</param>
    /// <param name="centerX">地面技能中心横坐标。</param><param name="centerY">地面技能中心纵坐标。</param>
    /// <param name="peers">已锁定的同场景连接。</param><param name="now">当前单调毫秒。</param>
    /// <param name="clientDriven">通过完整目标校验后是否记录客户端仍在驱动。</param>
    /// <returns>已消费本次出手机会并启动脚本时为真；无效或冷却中的请求为假。</returns>
    private async Task<bool> TryCastSkillSummonOwnedAsync(SkillSummonInfo summon, RoleInfo ownerRole,
        int skill, long targetHandle, int centerX, int centerY, ClientSession[] peers, long now,
        bool clientDriven = false)
    {
        if (summon.Removed || summon.SceneDetached || summon.Hp <= 0 ||
            summon.ExpiresAt != 0 && summon.ExpiresAt <= now ||
            !summon.Skills.Contains(skill) ||
            !config.TryEntry("SkillsConfig", skill, out JsonElement definition) ||
            !CombatEffectHelper.CanCast(summon.Snapshot, config) ||
            !CombatEffectHelper.CanCastSkill(summon.Snapshot, config, skill))
            return false;
        JsonElement description = SkillDescription(definition);
        RoleInfo snapshot = CurrentSummonSnapshot(summon);
        int castType = CombatEffectHelper.Number(definition, "castType", 2);
        bool aroundSelf = castType == 3 && CombatEffectHelper.Number(definition, "targetType", 2) == 2;
        if (castType is 1 or 3 or 9)
            targetHandle = summon.Handle;
        SkillTarget? target = aroundSelf ? null : FindSkillTarget(snapshot, targetHandle, peers);
        if (aroundSelf)
            (centerX, centerY) = (summon.X, summon.Y);
        if (target is null && castType != 6 && !aroundSelf ||
            target is not null && !IsLegalSkillTarget(snapshot, target, definition, summon.Handle))
            return false;
        if (target is not null)
            (centerX, centerY) = (target.X, target.Y);
        if (!config.IsWalkable(summon.InstanceId, summon.SceneId, centerX, centerY) ||
            Distance(summon.X, summon.Y, centerX, centerY) >
                CombatEffectHelper.Number(description, "castRange", 1))
            return false;
        // 合法的冷却重发代表客户端仍在驱动，不能因此同时启用服务端AI争抢控制权。
        if (clientDriven)
        {
            Volatile.Write(ref summon.LastClientDriveAt, now);
            Volatile.Write(ref summon.ClientDriveUntil, Math.Max(summon.ClientDriveUntil, checked(now + 1500)));
        }
        // 客户端按固定节奏驱动宝宝技能，允许100ms时钟抖动避免边界请求被误拒造成掉血隔秒。
        const long clientTimingTolerance = 100;
        if (now + clientTimingTolerance < summon.NextAttackAt ||
            summon.Cooldowns.GetValueOrDefault(skill / 1000) > now + clientTimingTolerance)
            return false;
        ISkillScript? script = SkillRegistry.Create(skill, config);
        if (script is null)
            return false;
        SkillContext context = new(config, snapshot, skill, summon.Handle, targetHandle,
            centerX, centerY, now, summon.LearnedSkills)
        {
            TargetEffects = SnapshotSkillTargetEffects(target, now)
        };
        decimal beforeHp = summon.Hp;
        long beforeMp = summon.Snapshot.Mp;
        if (!TryConsumeSummonSkillCost(summon, definition))
            return false;
        if (summon.Hp != beforeHp || summon.Snapshot.Mp != beforeMp)
            await BroadcastCombatAsync(summon.Snapshot, 0, 24, SkillSummonAttributeState(summon));
        context = context with { Source = CurrentSummonSnapshot(summon) };
        SkillCastRuntime runtime = new() { Context = context, Chain = new SkillExecution(skill) };
        runtime.Chain.TryEnter(skill, 0);
        runtime.Scripts.Add((script, context));
        summon.Casts.Add(runtime);
        // 两条入口共用宝宝自身冷却，不修改主人资源、移动和技能状态。
        summon.Cooldowns[skill / 1000] = checked(now +
            Math.Max(100, (long)Math.Ceiling(CombatEffectHelper.Value(description, "cd"))));
        long attackBase = summon.NextAttackAt > 0 && now - summon.NextAttackAt < 100
            ? summon.NextAttackAt : now;
        summon.NextAttackAt = checked(attackBase + Math.Max(1, (long)Math.Ceiling(1_000_000 /
            (SkillSummonSpeeds(summon).AttackSpeed *
                MagicShieldAttackSpeedMultiplier(summon.Combat, ownerRole, peers, now)))));
        if (clientDriven)
            Volatile.Write(ref summon.ClientDriveUntil, Math.Max(summon.ClientDriveUntil,
                checked(Math.Max(summon.NextAttackAt, summon.Cooldowns[skill / 1000]) + 1500)));
        // 心灵负面归真实出手宝宝消费，保留统一未命中、被动和死亡结算链。
        if (await ConsumeThanosMindHitAsync(summon.Owner, runtime, context, peers))
        {
            await BroadcastCombatAsync(snapshot, 2, 1, SkillResult(summon.Handle,
                targetHandle, skill, context.TargetX, context.TargetY, []));
            StopSkillRuntime(runtime, now);
            return true;
        }
        foreach (SkillAction action in script.Start(context))
        {
            if (summon.Removed || summon.Hp <= 0 || runtime.Stopped)
                break;
            if (action.Kind != SkillActionKind.Summon)
                await ResolveSkillActionAsync(summon.Owner, runtime, context, action, peers, 0);
        }
        return true;
    }

    /// <summary>按服务端接受路径的时间推进宝宝坐标；中途禁止移动时仅停止路径，不瞬移至终点。</summary>
    /// <param name="summon">已持账号和场景门的宝宝。</param><param name="now">当前单调毫秒。</param>
    private void AdvanceSkillSummonClientMovement(SkillSummonInfo summon, long now)
    {
        if (summon.ClientMovement is not MovementState movement)
            return;
        if (summon.Removed || summon.SceneDetached || summon.Hp <= 0 ||
            !CombatEffectHelper.CanMove(summon.Snapshot, config))
        {
            summon.ClientMovement = null;
            return;
        }
        long distance = Distance(movement.FromX, movement.FromY, movement.ToX, movement.ToY);
        if (distance <= 0 || movement.Duration <= 0)
        {
            summon.ClientMovement = null;
            return;
        }
        double progress = Math.Clamp((double)Math.Max(0, now - movement.StartedAt) / movement.Duration, 0, 1);
        long completed = (long)Math.Floor(progress * distance);
        summon.X = summon.Snapshot.X = movement.FromX +
            (int)Math.Round((movement.ToX - movement.FromX) * (double)completed / distance);
        summon.Y = summon.Snapshot.Y = movement.FromY +
            (int)Math.Round((movement.ToY - movement.FromY) * (double)completed / distance);
        if (progress >= 1)
            summon.ClientMovement = null;
    }

    /// <summary>复制当前实体面板及位置，保留主人身份用于战利品归属而不回填主人的完整属性。</summary>
    /// <param name="summon">当前实体。</param><returns>独立施法快照。</returns>
    private static RoleInfo CurrentSummonSnapshot(SkillSummonInfo summon)
    {
        // 只复制外壳、战斗状态、玩法外壳和属性字典，宝宝其他集合共享只读，避免高频深拷贝。
        RoleInfo snapshot = summon.Snapshot.ShallowClone();
        snapshot.Combat = summon.Snapshot.Combat.Clone();
        snapshot.Game = summon.Snapshot.Game.ShallowClone();
        snapshot.Game.Attributes = new(summon.Snapshot.Game.Attributes);
        snapshot.X = summon.X;
        snapshot.Y = summon.Y;
        snapshot.Hp = (long)Math.Min(BagHelper.MaximumExactInteger, summon.Hp);
        snapshot.Game.Attributes[0] = (double)summon.Hp;
        snapshot.Game.Attributes[2] = (double)summon.HpMax;
        return snapshot;
    }

    /// <summary>先消费召唤自身资源，再允许设置冷却；子技能沿根施法不重复消费。</summary>
    /// <param name="summon">本实体。</param><param name="definition">根技能配置。</param>
    /// <returns>资源足够且已消费时为真；免费技能直接返回真。</returns>
    private static bool TryConsumeSummonSkillCost(SkillSummonInfo summon, JsonElement definition)
    {
        if (!definition.TryGetProperty("castCost", out JsonElement cost))
            return true;
        double value = CombatEffectHelper.Value(cost, "value");
        if (value <= 0)
            return true;
        int type = CombatEffectHelper.Number(cost, "type");
        decimal amount = decimal.Ceiling(type switch
        {
            1 or 3 => (decimal)value,
            2 => summon.HpMax * (decimal)value / 10000m,
            4 => summon.Snapshot.MpMax * (decimal)value / 10000m,
            _ => decimal.MaxValue
        });
        if (type is 1 or 2)
        {
            if (summon.Hp <= amount)
                return false;
            summon.Hp -= amount;
        }
        else
        {
            if (summon.Snapshot.Mp < amount)
                return false;
            summon.Snapshot.Mp -= (long)amount;
        }
        return true;
    }

    /// <summary>将普通效果树施加到召唤自身，不经RoleCache修改主人的生命、属性或冷却。</summary>
    /// <param name="owner">当前来源会话。</param><param name="context">来源技能上下文。</param>
    /// <param name="target">已经验证且锁定的召唤目标。</param><param name="id">效果编号。</param>
    /// <param name="peers">已持账号门的场景会话。</param><param name="depth">技能递归深度。</param>
    /// <param name="fieldAttached">领域执行层正在登记本体Buff时为真，防止重复创建同一领域。</param>
    /// <returns>效果及实体属性通知完成的任务。</returns>
    private Task ApplySkillSummonEffectAsync(ClientSession owner, SkillContext context, SkillTarget target,
        int id, ClientSession[] peers, int depth, bool fieldAttached = false) =>
        target.Summon is SkillSummonInfo summon && !summon.Removed
            ? AddSkillSummonEffectTreeAsync(context, summon, id, [], 0, peers, depth, !fieldAttached)
            : Task.CompletedTask;

    /// <summary>复用统一效果准备、叠加和驱散规则，联合效果只进入同一个召唤实例。</summary>
    /// <param name="context">来源快照与真实实体句柄。</param><param name="summon">目标召唤。</param>
    /// <param name="id">当前效果。</param><param name="visited">本次效果去重集合。</param>
    /// <param name="parent">联合根组。</param><param name="peers">已锁会话。</param>
    /// <param name="depth">派生深度。</param>
    /// <param name="createField">是否将领域本体交由领域入口创建；登记本体Buff时关闭以免自递归。</param>
    /// <returns>当前树通知完成的任务。</returns>
    private async Task AddSkillSummonEffectTreeAsync(SkillContext context, SkillSummonInfo summon,
        int id, HashSet<int> visited, int parent, ClientSession[] peers, int depth, bool createField = true)
    {
        if (summon.Removed || summon.Hp <= 0 || depth >= 8 || visited.Count >= 32 ||
            !visited.Add(id) || !IsSupportedEffect(id))
            return;
        JsonElement definition = config.Entry("EffectsConfig", id);
        int type = CombatEffectHelper.Number(definition, "type");
        if (type is 5 or 13 || createField && (type is 7 or 19))
        {
            // 联合效果中的实体与领域也走真实执行入口，不能仅存一个无实际功能的Buff。
            ClientSession? source = peers.FirstOrDefault(peer => peer.ActorId == context.Source.ActorId &&
                IsCombatOwner(peer));
            if (source is not null)
                await ApplySkillEffectAsync(source, context,
                    new SkillTarget(summon.Handle, summon.X, summon.Y, Summon: summon), id, peers, depth + 1);
            return;
        }
        RoleCombatState state = summon.Snapshot.Combat;
        if (IsEffectImmune(state, definition) ||
            !RollCritical(CombatEffectProbability(context.Source, context.SkillId, id, definition, context)))
            return;
        long now = Environment.TickCount64;
        int group = CombatEffectHelper.Number(definition, "group", id);
        CombatEffectInfo effect = CreateCombatEffect(context.Source, context.SkillId, id, now);
        effect.SourceHandle = context.SourceHandle;
        effect.ParentGroup = parent;
        PrepareEffect(effect, context.Source, definition, CurrentSummonSnapshot(summon).Game.Attributes,
            summon.Snapshot.Job);
        bool stored = false;
        if (type is 8 or 9)
        {
            foreach (CombatEffectInfo removed in DisperseCombatEffects(state, definition))
                await BroadcastCombatAsync(context.Source, 2, 3, RemoveCombatEffect(summon.Handle, removed.Id));
        }
        else if (type == 10)
        {
            JsonElement args = definition.GetProperty("args");
            int skill = CombatEffectHelper.Number(args, "i", context.SkillId);
            double reduction = CombatEffectHelper.Value(args, "a", 1);
            long end = reduction <= 1 ? now :
                Math.Max(now, summon.Cooldowns.GetValueOrDefault(skill / 1000) - checked((long)reduction));
            summon.Cooldowns[skill / 1000] = end;
            await BroadcastCombatAsync(context.Source, 2, 57,
                EffectCooldownState(summon.Handle, skill, (int)Math.Clamp(end - now, 0, int.MaxValue)));
        }
        else if (type == 17)
        {
            JsonElement args = definition.GetProperty("args");
            summon.NextAttackAt = Math.Max(now, checked(summon.NextAttackAt +
                (long)(CombatEffectHelper.Value(args, "a", 1) * CombatEffectHelper.Value(args, "c"))));
        }
        else
        {
            if (CombatEffectHelper.Number(definition, "duration") > 0)
            {
                stored = StoreCombatEffect(state, definition, effect, out int removed,
                    summon.Snapshot.Game.Attributes, summon.Snapshot.Job);
                // 拒绝较弱根效果时连同本次瞬时分量及联合子项一起中止。
                if (!stored)
                    return;
                if (removed != 0)
                    await BroadcastCombatAsync(context.Source, 2, 3, RemoveCombatEffect(summon.Handle, removed));
                await BroadcastCombatAsync(context.Source, 2, 2,
                    AddCombatEffect(summon.Handle, id, context.SourceHandle));
            }
            if (CombatEffectInterval(definition) <= 0 || CombatEffectHelper.Number(definition, "duration") <= 0)
                await ResolveSkillSummonEffectTickAsync(summon, effect, definition, 1, peers, depth);
        }
        if (summon.Removed)
            return;
        RebuildSkillSummonAttributes(summon);
        await RefreshSkillSummonSkillsAsync(summon);
        await BroadcastCombatAsync(context.Source, 0, 24, SkillSummonAttributeState(summon));
        if (summon.Hp <= 0)
        {
            await RemoveSkillSummonOwnedAsync(summon, true, naturalEnd: true);
            return;
        }
        foreach (int child in LinkedCombatEffects(definition))
            await AddSkillSummonEffectTreeAsync(context, summon, child, visited,
                parent == 0 && stored ? group : parent, peers, depth);
    }

    /// <summary>由召唤自身时钟推进持续效果及到期，绝不遍历其他玩家或其他召唤。</summary>
    /// <param name="summon">当前实例。</param><param name="now">单调毫秒。</param>
    /// <param name="peers">当前场景已锁会话，用于本实例受击和保命被动。</param>
    /// <returns>周期血字和到期移除完成的任务。</returns>
    private async Task AdvanceSkillSummonEffectsOwnedAsync(SkillSummonInfo summon, long now, ClientSession[] peers)
    {
        RoleCombatState state = summon.Snapshot.Combat;
        state.Ticks = state.Ticks == long.MaxValue ? 1 : state.Ticks + 1;
        bool changed = false;
        foreach ((int group, CombatEffectInfo effect) in state.Effects.ToArray())
        {
            JsonElement definition = config.Entry("EffectsConfig", effect.Id);
            if (!CombatEffectHelper.HasParent(state, effect))
                effect.ExpiresAt = Math.Min(effect.ExpiresAt, now);
            int interval = CombatEffectInterval(definition);
            long until = Math.Min(now, effect.ExpiresAt);
            long dueTicks = interval > 0 && effect.NextTickAt <= until
                ? (until - effect.NextTickAt) / interval + 1 : 0;
            // 与角色和怪物共用有限追赶规则，长时间退避不在单帧回放全部效果。
            long ticks = Math.Min(dueTicks, 2);
            if (ticks > 0)
            {
                effect.NextTickAt = dueTicks > ticks
                    ? checked(now + interval)
                    : checked(effect.NextTickAt + ticks * interval);
                AdvanceEffectController(state, definition, effect, ticks);
                await ResolveSkillSummonEffectTickAsync(summon, effect, definition,
                    ticks * effect.Stacks, peers, 0, ticks);
                if (summon.Removed)
                    return;
                changed = true;
            }
            if (effect.ExpiresAt <= now)
            {
                state.Effects.Remove(group);
                await BroadcastCombatAsync(summon.Snapshot, 2, 3, RemoveCombatEffect(summon.Handle, effect.Id));
                changed = true;
            }
        }
        if (!changed)
            return;
        RebuildSkillSummonAttributes(summon);
        await RefreshSkillSummonSkillsAsync(summon);
        await BroadcastCombatAsync(summon.Snapshot, 0, 24, SkillSummonAttributeState(summon));
        if (summon.Hp <= 0)
            await RemoveSkillSummonOwnedAsync(summon, true, naturalEnd: true);
    }

    /// <summary>结算召唤效果的生命、魔法及独立资源；伤害事件只归准确施法来源。</summary>
    /// <param name="summon">目标实例。</param><param name="effect">来源固定的效果。</param>
    /// <param name="definition">真实效果配置。</param><param name="ticks">本次有效次数。</param>
    /// <param name="peers">当前场景已锁会话。</param><param name="depth">派生深度。</param>
    /// <param name="hitCount">生命伤害的实际周期数，层数影响单跳数值而不增加命中次数。</param>
    /// <returns>实际生命变更的血字通知任务。</returns>
    private async Task ResolveSkillSummonEffectTickAsync(SkillSummonInfo summon, CombatEffectInfo effect,
        JsonElement definition, long ticks, ClientSession[] peers, int depth, long hitCount = 1)
    {
        int type = CombatEffectHelper.Number(definition, "type");
        if (type is 29 or 30 or 33)
        {
            ApplyCombatResourceEffect(summon.Snapshot.Combat, definition,
                summon.Snapshot.Game.Attributes, ticks);
            return;
        }
        if (type is not (1 or 2) || summon.Hp <= 0 || ticks <= 0)
            return;
        int resource = CombatEffectHelper.Number(definition.GetProperty("args"), "b");
        bool mana = resource is 1 or 3;
        decimal amount = (type == 1 ? effect.Damage : effect.Recovery) * ticks;
        if (type == 2 && resource is 2 or 3)
        {
            JsonElement args = definition.GetProperty("args");
            decimal maximum = mana ? summon.Snapshot.MpMax : summon.HpMax;
            amount = Math.Max(0, decimal.Floor(maximum * (decimal)CombatEffectHelper.Value(args, "a") +
                (decimal)CombatEffectHelper.Value(args, "c"))) * ticks;
        }
        if (mana)
        {
            long delta = (long)Math.Min(type == 1 ? summon.Snapshot.Mp :
                Math.Max(0, summon.Snapshot.MpMax - summon.Snapshot.Mp), amount);
            summon.Snapshot.Mp += type == 1 ? -delta : delta;
            return;
        }
        if (type == 2 && effect.Id == 87090000)
        {
            // 青木术按目标当前已损生命恢复；资格只从准确施法者读取。
            ClientSession? sourceOwner = peers.FirstOrDefault(peer =>
                peer.ActorId == effect.SourceActorId && peer.AccountId == effect.SourceAccountId);
            if (sourceOwner is not null)
                // 参与者账号门已锁定，只读权威引用计算恢复量，不再克隆整角色。
                amount = CombatEffectHelper.RecoveryAmount(roles.Peek(sourceOwner), config, effect.Id,
                    summon.Hp, summon.HpMax, amount / ticks) * ticks;
        }
        if (type == 1)
        {
            // 毒伤取施加时的攻击者面板；不能把受害宝宝自己的真伤当作毒的额外伤害。
            ClientSession owner = peers.FirstOrDefault(peer =>
                peer.ActorId == effect.SourceActorId && peer.AccountId == effect.SourceAccountId) ?? summon.Owner;
            // 已锁参与者账号门，来源只读权威引用后构造轻量面板快照。
            RoleInfo source = CombatEffectSource(effect, owner.ActorId == effect.SourceActorId
                ? roles.Peek(owner) : CurrentSummonSnapshot(summon));
            await SettleCombatEffectDamageOwnedAsync(owner, source,
                new SkillTarget(summon.Handle, summon.X, summon.Y, Summon: summon),
                effect, amount, peers, Environment.TickCount64, depth + 1, hitCount);
            return;
        }
        decimal actual = Math.Min(Math.Max(0, summon.HpMax - summon.Hp), amount);
        if (actual <= 0)
            return;
        summon.Hp += actual;
        await BroadcastCombatAsync(summon.Snapshot, 0, 32, BloodResult(summon.Handle,
            effect.SourceHandle, type == 1 ? actual : -actual, effect.Skill, type == 1 ? 1 : 131072, effect.Id));
    }

    /// <summary>每次从独立继承基数重建临时面板，避免Buff刷新反复累加或恢复主人永久属性。</summary>
    /// <param name="summon">需要重建的实体。</param>
    private void RebuildSkillSummonAttributes(SkillSummonInfo summon)
    {
        Dictionary<int, double> attributes = new(summon.BaseAttributes);
        BuffHelper.ApplyAttributes(summon.Snapshot, config, attributes);
        // 创建时的2已含主人常驻34；这里只把宝宝自身临时34的差量计入生命，不重复加继承基数。
        attributes[2] = attributes.GetValueOrDefault(2) + attributes.GetValueOrDefault(34) -
            summon.BaseAttributes.GetValueOrDefault(34);
        // 调用方已锁主人账号门，只读权威引用读取学习记录，避免重建面板时克隆整角色。
        RoleInfo owner = roles.Peek(summon.Owner);
        foreach (CombatEffectInfo effect in summon.Combat.Effects.Values)
        {
            if (effect.ExpiresAt <= Environment.TickCount64 || effect.SourceActorId != summon.OwnerActorId ||
                effect.Id is not (89110000 or 89130001))
                continue;
            JsonElement definition = config.Entry("EffectsConfig", effect.Id);
            int type = effect.Id == 89110000 ? 172 : 74;
            double configured = CombatEffectHelper.AttributeDelta(effect, definition,
                summon.BaseAttributes, summon.Snapshot.Job);
            // 使用准确学习记录校正UI差异，只替换本效果的分量，保留其他来源。
            attributes[type] = attributes.GetValueOrDefault(type) - configured +
                SkillUiRuleHelper.SummonAttributeValue(owner, config, effect.Id, type, configured);
        }
        NormalizeSkillSummonAttributes(attributes);
        // 207等最终百分比已由主人常驻结算和本实体Buff入口处理，不再次放大继承后的基数。
        // 召唤拥有自己的继承基数与Buff差量，不能把主人的属性来源层沿Clone保留下来。
        summon.Snapshot.AttributeLayers = new()
        {
            WithoutBuff = new(summon.BaseAttributes),
            Buff = attributes.Keys.Union(summon.BaseAttributes.Keys).Select(type =>
                new KeyValuePair<int, double>(type,
                    attributes.GetValueOrDefault(type) - summon.BaseAttributes.GetValueOrDefault(type)))
                .Where(pair => pair.Value != 0).ToDictionary(pair => pair.Key, pair => pair.Value)
        };
        summon.Snapshot.Game.Attributes = attributes;
        summon.HpMax = Math.Max(1, (decimal)attributes.GetValueOrDefault(2, 1));
        summon.Hp = Math.Clamp(summon.Hp, 0, summon.HpMax);
        summon.Snapshot.HpMax = (long)summon.HpMax;
        summon.Snapshot.Hp = (long)summon.Hp;
        summon.Snapshot.MpMax = (long)attributes.GetValueOrDefault(3);
        summon.Snapshot.Mp = Math.Clamp(summon.Snapshot.Mp, 0, summon.Snapshot.MpMax);
    }

    /// <summary>按最新type22替换本实体的可变技能，效果结束后恢复创建时技能池。</summary>
    /// <param name="summon">当前实例。</param><returns>技能池变化时的2/20通知任务。</returns>
    private async Task RefreshSkillSummonSkillsAsync(SkillSummonInfo summon)
    {
        HashSet<int> skills = summon.BaseSkills.ToHashSet();
        CombatEffectInfo? replacement = summon.Combat.Effects.Values
            .Where(value => value.ExpiresAt > Environment.TickCount64 && value.ReplacementSkill > 0)
            .OrderByDescending(value => value.StartedAt).FirstOrDefault();
        if (replacement is not null)
        {
            foreach (int id in skills.ToArray())
            {
                JsonElement entry = config.Entry("SkillsConfig", id);
                int description = CombatEffectHelper.Number(entry, "desc");
                if (config.TryEntry("SkillsDescConfig", description, out JsonElement desc) &&
                    CombatEffectHelper.Number(desc, "changeBuffSkill") == 1)
                    skills.Remove(id);
            }
            if (!SkillContainsSummon(replacement.ReplacementSkill, [], 0) &&
                CanExecuteSkillClosure(replacement.ReplacementSkill, []))
                skills.Add(replacement.ReplacementSkill);
        }
        int[] current = skills.Order().ToArray();
        if (summon.Skills.Order().SequenceEqual(current))
            return;
        summon.Skills = current;
        await BroadcastCombatAsync(summon.Snapshot, 2, 20, SkillSummonSkills(summon));
    }

    /// <summary>沿0/24真实double句柄及short数量布局同步召唤完整面板。</summary>
    /// <param name="summon">当前实例。</param><returns>属性正文。</returns>
    private static byte[] SkillSummonAttributeState(SkillSummonInfo summon)
    {
        Dictionary<int, double> attributes = SkillSummonClientAttributes(summon);
        attributes[0] = (double)summon.Hp;
        attributes[1] = summon.Snapshot.Mp;
        attributes[2] = (double)summon.HpMax;
        using GameByteWriter writer = new();
        writer.Double(summon.Handle);
        writer.Short(checked((short)attributes.Count));
        foreach ((int type, double value) in attributes.OrderBy(pair => pair.Key))
        {
            writer.Int(type);
            writer.Double(value);
        }
        return writer.ToArray();
    }

    /// <summary>将原始73/75和本实体74/76换成前后端共用的有效节奏，不回写继承基数。</summary>
    /// <param name="summon">当前独立召唤面板。</param>
    /// <returns>客户端73攻速和75每格毫秒；缺值采用本地1000攻速、300毫秒每格。</returns>
    private static (double AttackSpeed, double MoveMilliseconds) SkillSummonSpeeds(SkillSummonInfo summon)
    {
        Dictionary<int, double> attributes = summon.Snapshot.Game.Attributes;
        double attack = attributes.GetValueOrDefault(73);
        double movement = attributes.GetValueOrDefault(75);
        // 保留原始倍率字段供效果重建；只在输出及AI消费时换算，避免重复应用74/76。
        attack = (attack > 0 ? attack : 1000) *
            Math.Max(.01, 1 + attributes.GetValueOrDefault(74) / 10000);
        movement = (movement > 0 ? movement : 300) /
            Math.Max(.01, 1 + attributes.GetValueOrDefault(76) / 10000);
        return (Math.Clamp(Math.Truncate(attack), 1, BagHelper.MaximumExactInteger),
            Math.Clamp(Math.Ceiling(movement), 1, BagHelper.MaximumExactInteger));
    }

    /// <summary>复制待发布面板并替换有效73/75；客户端不必重算未识别的74/76。</summary>
    /// <param name="summon">本次要同步的真实召唤。</param>
    /// <returns>不修改内部原始面板的独立协议属性。</returns>
    private static Dictionary<int, double> SkillSummonClientAttributes(SkillSummonInfo summon)
    {
        var speeds = SkillSummonSpeeds(summon);
        Dictionary<int, double> attributes = new(summon.Snapshot.Game.Attributes)
        {
            [73] = speeds.AttackSpeed, [75] = speeds.MoveMilliseconds
        };
        return attributes;
    }

    /// <summary>只走向目标的一格合法相邻点；不穿墙或用主人坐标瞬移召唤。</summary>
    /// <param name="summon">当前实体。</param><param name="targetX">目标横坐标。</param>
    /// <param name="targetY">目标纵坐标。</param><param name="peers">已锁定的同场景角色。</param>
    /// <param name="followOwner">跟随主人时每tick补两格，并与主人同格时让位。</param>
    /// <returns>移动同步完成的任务；堵路时原地停留。</returns>
    private async Task MoveSkillSummonOwnedAsync(SkillSummonInfo summon, int targetX, int targetY,
        ClientSession[] peers, bool followOwner = false)
    {
        SceneInfo map = config.GetMap(summon.InstanceId, summon.SceneId);
        long now = Environment.TickCount64;
        if (!CombatEffectHelper.CanMove(summon.Snapshot, config) || now < summon.NextMoveAt)
            return;
        summon.ClientMovement = null;
        Volatile.Write(ref summon.LastClientStopAt, 0);
        bool moved = false;
        // 同一持门回调内其他实体不移动，占格信息只取一次，避免每补一步重建整场集合。
        HashSet<(int, int)> occupied = peers.Select(peer => roles.GetPosition(peer))
            .Where(position => position.Alive).Select(position => (position.X, position.Y)).ToHashSet();
        if (monsters.TryGetValue((summon.InstanceId, summon.SceneId, summon.SceneOwnerActorId), out List<MonsterInfo>? list))
            occupied.UnionWith(list.Where(value => value.Hp > 0 && !value.Reserved)
                .Select(value => (value.Spawn.X, value.Spawn.Y)));
        occupied.UnionWith(GetSkillSummons(summon.Snapshot).Where(value => value.Handle != summon.Handle)
            .Select(value => (value.X, value.Y)));
        // 跟随主人时沿既有规则补两格；实际补步间隔使用公布的75和本实体加速属性。
        int steps = followOwner ? 2 : 1;
        for (int step = 0; step < steps; step++)
        {
            int oldX = summon.X, oldY = summon.Y;
            // 主人走到宝宝所在格时不再缩小距离，改为让到最近相邻空格，避免同坐标叠加。
            bool overlapping = followOwner && Distance(oldX, oldY, targetX, targetY) == 0;
            (int X, int Y)[] next = (from dx in Enumerable.Range(-1, 3)
                                     from dy in Enumerable.Range(-1, 3)
                                     where dx != 0 || dy != 0
                                     let x = oldX + dx
                                     let y = oldY + dy
                                     where !occupied.Contains((x, y)) && map.IsWalkable(x, y) &&
                                         MapHelper.CanMove(map, oldX, oldY, x, y) &&
                                         (overlapping ||
                                             Distance(x, y, targetX, targetY) < Distance(oldX, oldY, targetX, targetY))
                                     orderby Distance(x, y, targetX, targetY), x, y
                                     select (X: x, Y: y)).Take(1).ToArray();
            if (next.Length == 0)
                break;
            summon.X = next[0].X;
            summon.Y = next[0].Y;
            moved = true;
            byte[] state = PacketHelper.Write(output =>
            {
                PacketHelper.Double(output, 1, summon.Handle);
                PacketHelper.Nested(output, 2, PacketHelper.Position(summon.X, summon.Y));
                PacketHelper.Int(output, 3, 1);
                PacketHelper.Nested(output, 4, PacketHelper.Position(oldX, oldY));
            });
            await BroadcastCombatAsync(summon.InstanceId, summon.SceneId, 0, 11, state,
                ownerActorId: summon.SceneOwnerActorId);
            // 已贴到主人身边1格就不再补步，避免贴身后来回推挤。
            if (followOwner && Distance(summon.X, summon.Y, targetX, targetY) <= 1)
                break;
        }
        if (!moved)
            return;
        // 保留不到一个tick的余量，10%加速才能在100ms时钟上按平均间隔体现；不追赶长时间积压。
        long moveBase = summon.NextMoveAt > 0 && now - summon.NextMoveAt < 100 ? summon.NextMoveAt : now;
        summon.NextMoveAt = checked(moveBase + (long)SkillSummonSpeeds(summon).MoveMilliseconds);
    }

    /// <summary>宝宝卡在地形边缘或主人快速拉开距离时，直接放到主人附近空格并广播强制位移。</summary>
    /// <param name="summon">需要拉回的随行宝宝。</param><param name="ownerRole">当前主人快照。</param>
    /// <param name="peers">已经锁定的同场景角色，仅用于落点占用核对。</param>
    /// <returns>强制位移广播完成的任务；主人周围没有空格时保持原地等待下一tick。</returns>
    private async Task TeleportSkillSummonToOwnerOwnedAsync(SkillSummonInfo summon, RoleInfo ownerRole,
        ClientSession[] peers)
    {
        // 拉回时在主人周围5格内找空格，比召唤技能的3格更宽，避免边缘地形找不到落点。
        (int X, int Y)? position = FindSkillSummonPosition(ownerRole, ownerRole.X, ownerRole.Y, peers, 5);
        // 主人周围被角色、怪物或其他召唤占满时不能叠到同一格，留到下一个tick再尝试。
        if (position is null)
            return;
        // 服务端直接改真实坐标，客户端收到0/13会停止本地移动并同步到新位置。
        summon.ClientMovement = null;
        Volatile.Write(ref summon.LastClientStopAt, 0);
        summon.X = summon.Snapshot.X = position.Value.X;
        summon.Y = summon.Snapshot.Y = position.Value.Y;
        await BroadcastCombatAsync(summon.InstanceId, summon.SceneId, 0, 13,
            ForcedSkillPosition(summon.Handle, 2, summon.X, summon.Y),
            ownerActorId: summon.SceneOwnerActorId);
    }

    /// <summary>按句柄取得活动实体；调用方必须在相关账号及战斗场景门内再次验证敌对关系。</summary>
    /// <param name="handle">真实召唤句柄。</param><param name="summon">找到的实体。</param>
    /// <returns>仍登记且存活时为真。</returns>
    private bool TryGetSkillSummon(long handle, out SkillSummonInfo? summon) =>
        skillSummons.TryGetValue(handle, out summon) && !summon.Removed && !summon.SceneDetached && summon.Hp > 0 &&
        (summon.ExpiresAt == 0 || summon.ExpiresAt > Environment.TickCount64);

    /// <summary>仅列举指定副本、场景及个人归属下的召唤，不扫描其他场景。</summary>
    /// <param name="source">决定场景的可信角色。</param><returns>当前存活实体快照列表。</returns>
    private SkillSummonInfo[] GetSkillSummons(RoleInfo source) =>
        sceneSkillSummons.TryGetValue((source.InstanceId, source.MapId, SceneOwnerActorId(source)),
            out ConcurrentDictionary<long, SkillSummonInfo>? scene)
            ? scene.Values.Where(value => !value.Removed && !value.SceneDetached && value.Hp > 0 &&
                (value.ExpiresAt == 0 || value.ExpiresAt > Environment.TickCount64)).ToArray() : [];

    /// <summary>对已验证合法目标的临时实体扣血；不创造持久击杀收益。</summary>
    /// <param name="sourceSession">已经持有账号门的来源。</param><param name="source">来源快照。</param>
    /// <param name="summon">已锁场景的目标。</param><param name="skill">真实技能号。</param>
    /// <param name="damage">减防后的伤害。</param><param name="critical">是否暴击。</param>
    /// <param name="now">当前单调毫秒。</param><param name="sourceHandle">附属攻击实体句柄；零使用主角色。</param>
    /// <param name="peers">已持账号门的场景参与者；缺省调用不派生被动动作。</param>
    /// <param name="depth">根事件派生深度，用于限制受击被动连锁。</param>
    /// <param name="reflected">是否已是反伤；防止反伤循环。</param>
    /// <param name="effectId">效果来源编号，普通攻击为零。</param>
    /// <returns>飘字、生命和死亡移除通知完成的任务。</returns>
    private async Task ApplySkillSummonDamageAsync(ClientSession sourceSession, RoleInfo source,
        SkillSummonInfo summon, int skill, decimal damage, bool critical, long now, long sourceHandle = 0,
        ClientSession[]? peers = null, int depth = 0, bool reflected = false, int effectId = 0)
    {
        if (!IsCombatOwner(sourceSession) || summon.Removed || summon.SceneDetached || summon.Hp <= 0 ||
            summon.InstanceId != source.InstanceId || summon.SceneId != source.MapId ||
            summon.SceneOwnerActorId != SceneOwnerActorId(source) ||
            summon.ExpiresAt != 0 && summon.ExpiresAt <= now)
            return;
        // 宝宝目标不继承主人衣柜防守特技，来源也只在真实玩家句柄时读取独立特技。
        // 主人自身来源时直接读取已锁账号门的权威引用，其他来源才走跨账号只读查询。
        RoleInfo? ownerRole = sourceHandle == 0 || sourceHandle == EntityHandle(source)
            ? (source.ActorId == summon.OwnerActorId ? roles.Peek(summon.Owner) : roles.Find(source.ActorId))
            : null;
        var appearance = AppearanceCombatHelper.Multipliers(ownerRole, null, config);
        decimal astrolabeMultiplier = AstrolabeHelper.DamageMultiplier(
            ownerRole, null, config, summon.Hp, summon.HpMax,
            CombatEffectHelper.HasStatus(summon.Combat, config, 1, 4, 9, 39, 52, 53, 63, 69));
        // 使用攻击实体快照而非主人面板，避免召唤或毒借用主人的额外真伤。
        damage = PermanentCombatHelper.Apply(damage, 0, source.Game.Attributes,
            summon.Snapshot.Game.Attributes, reflected, appearance.TrueDamage,
            appearance.Damage * astrolabeMultiplier).Damage;
        // 神憎恶减伤属于实体自身，预测与真实扣血必须使用同一份折减后的伤害。
        if (summon.TemplateId == 99907000 &&
            SkillUiRuleHelper.Has(roles.Peek(summon.Owner), config, 11, 3, 1, god: true))
            damage = decimal.Floor(Math.Max(0, damage) * .8m);
        // 防御预判使用深拷贝，保命成功时不能提前消费本体的盾或次数免伤。
        decimal predicted = CombatEffectHelper.Defend(summon.Snapshot.Clone().Combat, config,
            Math.Max(0, damage));
        if (predicted >= summon.Hp && peers is not null && depth < 8)
        {
            // 致死伤害前先运行召唤自己的保命被动，恢复成功才豁免本次伤害。
            RoleInfo snapshot = CurrentSummonSnapshot(summon);
            SkillContext context = new(config, snapshot, skill, summon.Handle,
                sourceHandle == 0 ? EntityHandle(source) : sourceHandle,
                source.X, source.Y, now, summon.LearnedSkills);
            SkillCastRuntime runtime = new()
            { Context = context, Chain = new SkillExecution(skill), RetainUntil = now };
            await TriggerSummonSkillPassivesAsync(summon.Owner, runtime, context,
                new SkillEvent(SkillEventKind.BeforeDeath, skill, context.TargetHandle), peers, depth);
            if (runtime.Scripts.Any(value => !value.Script.IsFinished))
                summon.Casts.Add(runtime);
            if (runtime.PreventedDeath)
                return;
        }
        decimal reflection = reflected ? 0 : CombatEffectHelper.ReflectionRate(summon.Combat);
        RoleInfo before = CurrentSummonSnapshot(summon);
        decimal shieldBefore = summon.Combat.Effects.Values.Sum(value => value.Shield);
        decimal actual = Math.Min(summon.Hp, CombatEffectHelper.Defend(summon.Snapshot.Combat, config,
            Math.Max(0, damage)));
        decimal absorbed = Math.Max(0, shieldBefore - summon.Combat.Effects.Values.Sum(value => value.Shield));
        summon.Hp -= actual;
        if (actual > 0)
        {
            await BroadcastCombatAsync(source, 0, 32,
                BloodResult(summon.Handle, sourceHandle == 0 ? EntityHandle(source) : sourceHandle,
                    actual, skill, critical ? 2 : 1, effectId));
            await BroadcastCombatAsync(source, 0, 24, HealthResult(summon.Handle, summon.Hp));
        }
        if (summon.Hp <= 0)
            await RemoveSkillSummonOwnedAsync(summon, true, naturalEnd: true);
        else if (!reflected && actual > 0 && peers is not null && depth < 8)
        {
            // 受击事件只派给被击中实例；被动冷却和延迟脚本不进入主人状态。
            SkillContext context = new(config, CurrentSummonSnapshot(summon), skill, summon.Handle,
                sourceHandle == 0 ? EntityHandle(source) : sourceHandle,
                source.X, source.Y, now, summon.LearnedSkills);
            SkillCastRuntime runtime = new()
            { Context = context, Chain = new SkillExecution(skill), RetainUntil = now };
            await TriggerSummonSkillPassivesAsync(summon.Owner, runtime, context,
                new SkillEvent(SkillEventKind.Damaged, skill, context.TargetHandle), peers, depth);
            if (runtime.Scripts.Any(value => !value.Script.IsFinished))
                summon.Casts.Add(runtime);
        }
        if (reflection > 0 && actual + absorbed > 0 && peers is not null && depth < 7)
        {
            // 反伤只按实际生命损失及盾消耗结算一次，来源用召唤句柄而非主人。
            decimal amount = decimal.Floor((actual + absorbed) * reflection);
            long attackerHandle = sourceHandle == 0 ? EntityHandle(source) : sourceHandle;
            SkillTarget? attacker = FindSkillTarget(before, attackerHandle, peers);
            SkillContext reverse = new(config, before, skill, summon.Handle, attackerHandle,
                source.X, source.Y, now, summon.LearnedSkills);
            SkillCastRuntime runtime = new() { Context = reverse, Chain = new SkillExecution(skill) };
            if (attacker?.Session is ClientSession targetSession)
                await SettleRoleSkillDamageAsync(summon.Owner, targetSession, runtime, reverse, skill,
                    amount, false, peers, depth + 1, true);
            else if (attacker?.Summon is SkillSummonInfo targetSummon)
                await ApplySkillSummonDamageAsync(summon.Owner, before, targetSummon, skill, amount,
                    false, now, summon.Handle, peers, depth + 1, true);
            else if (attacker?.Monster is MonsterInfo monster)
                await SettleMonsterDamageAsync(summon.Owner, before, monster, amount, 0,
                    false, skill, now, false, summon.Handle, peers, depth + 1, true);
        }
    }

    /// <summary>统计当前准确连接的存活职业召唤，用于血祭等技能在扣费前验证，不计国战帮手。</summary>
    /// <param name="owner">主人准确连接。</param><returns>存活实体数。</returns>
    private int CountOwnedSkillSummons(ClientSession owner) =>
        ownerSkillSummons.TryGetValue(owner.Id, out ConcurrentDictionary<long, SkillSummonInfo>? owned)
            ? owned.Values.Count(value => value.CountryWarSeason == 0 && !value.Removed && value.Hp > 0 &&
                (value.ExpiresAt == 0 || value.ExpiresAt > Environment.TickCount64)) : 0;

    /// <summary>判断道士主人是否已有同技能组存活随行宝宝，供技能入口忽略客户端自动重放。</summary>
    /// <param name="owner">主人准确连接。</param><param name="skill">本次请求的完整技能号。</param>
    /// <returns>同技能组存在存活随行召唤时为真。</returns>
    private bool HasLiveFollowingSkillSummon(ClientSession owner, int skill) =>
        ownerSkillSummons.TryGetValue(owner.Id, out ConcurrentDictionary<long, SkillSummonInfo>? owned) &&
        owned.Values.Any(value => value.FollowsOwner && !value.Removed && value.Hp > 0 &&
            (value.ExpiresAt == 0 || value.ExpiresAt > Environment.TickCount64) &&
            value.RootSkillId / 1000 == skill / 1000);

    /// <summary>在已持主人账号和战斗场景门时献祭最早创建的职业召唤，不消费国战帮手。</summary>
    /// <param name="owner">主人准确连接。</param><param name="source">当前角色快照。</param>
    /// <returns>确实移除一个存活实体时为真；没有实体时不产生收益。</returns>
    private async Task<bool> SacrificeSkillSummonAsync(ClientSession owner, RoleInfo source)
    {
        SkillSummonInfo? summon = GetSkillSummons(source).Where(value =>
                value.CountryWarSeason == 0 && ReferenceEquals(value.Owner, owner))
            .OrderBy(value => value.Handle).FirstOrDefault();
        if (summon is null)
            return false;
        await RemoveSkillSummonOwnedAsync(summon, true);
        return true;
    }

    /// <summary>在调用方已持主人账号门时撤销全部召唤，不在锁内等待可能等待该账号门的时钟。</summary>
    /// <param name="owner">准确连接，旧连接不会清除新连接召唤。</param>
    /// <param name="notify">是否通知旧场景；断线也应通知仍在场景的其他玩家。</param>
    /// <param name="sceneOwned">调用方是否已持当前场景战斗门，死亡清理不能重入同一门。</param>
    /// <param name="preserveFollowers">换图或主人死亡时仅停止道士宝宝的在途施法，保留实体生命和冷却。</param>
    /// <returns>索引清理及必要通知完成的任务。</returns>
    private async Task StopSkillSummonsAsync(ClientSession owner, bool notify = true, bool sceneOwned = false,
        bool preserveFollowers = false)
    {
        // 断线及场景撤销均发生在账号门内；确认前冻结的预留由存档确认入口单独释放。
        if (!roles.Uncertain(owner.AccountId).Any(role => role.ActorId == owner.ActorId))
            ReleaseCountryWarSummonReservations(owner.AccountId, owner.Id);
        if (!ownerSkillSummons.TryGetValue(owner.Id, out ConcurrentDictionary<long, SkillSummonInfo>? owned))
            return;
        foreach (SkillSummonInfo summon in owned.Values.ToArray())
        {
            if (preserveFollowers && summon.FollowsOwner)
            {
                // 调用方持主人账号门；与本实体时钟串行，保留仍有效的独立冷却。
                foreach (SkillCastRuntime runtime in summon.Casts)
                    StopSkillRuntime(runtime, Environment.TickCount64);
                summon.Casts.Clear();
                // 主人死亡或切图后不能继续推进此前已批准的客户端路径。
                summon.ClientMovement = null;
                Volatile.Write(ref summon.LastClientStopAt, 0);
                continue;
            }
            if (sceneOwned && summon.InstanceId == owner.SceneKey.InstanceId &&
                summon.SceneId == owner.SceneKey.MapId)
            {
                await RemoveSkillSummonOwnedAsync(summon, notify);
                continue;
            }
            SemaphoreSlim scene = CombatGate(summon.InstanceId, summon.SceneId, summon.SceneOwnerActorId);
            await scene.WaitAsync();
            try { await RemoveSkillSummonOwnedAsync(summon, notify); }
            finally { scene.Release(); }
        }
        if (owned.IsEmpty)
            ownerSkillSummons.TryRemove(owner.Id, out _);
    }

    /// <summary>撤销一个实体并取消其余动作；调用方已持相关账号与战斗场景门。</summary>
    /// <param name="summon">待移除的实例。</param><param name="notify">是否发送真实0/10移除。</param>
    /// <param name="naturalEnd">仅实际死亡或寿命自然到期可触发死亡契约，生命周期清理及替换为假。</param>
    /// <returns>移除通知完成的任务。</returns>
    private async Task RemoveSkillSummonOwnedAsync(SkillSummonInfo summon, bool notify, bool naturalEnd = false)
    {
        // 先原子占位再执行死亡契约，避免重放请求与寿命回调同时撤销同一召唤。
        if (summon.Removed || Interlocked.Exchange(ref summon.Removing, 1) != 0)
            return;
        try
        {
            if (naturalEnd)
                await OnAscensionRoadSummonEndedAsync(summon, notify);
            summon.Removed = true;
            summon.ClientMovement = null;
            Volatile.Write(ref summon.LastClientStopAt, 0);
            foreach (SkillCastRuntime runtime in summon.Casts)
            {
                runtime.Stopped = true;
                foreach ((ISkillScript script, SkillContext context) in runtime.Scripts)
                    script.Stop(context);
            }
            summon.Casts.Clear();
            skillSummons.TryRemove(summon.Handle, out _);
            if (ownerSkillSummons.TryGetValue(summon.Owner.Id, out ConcurrentDictionary<long, SkillSummonInfo>? owned))
                owned.TryRemove(summon.Handle, out _);
            if (sceneSkillSummons.TryGetValue((summon.InstanceId, summon.SceneId, summon.SceneOwnerActorId),
                    out ConcurrentDictionary<long, SkillSummonInfo>? scene))
                scene.TryRemove(summon.Handle, out _);
            if (!notify)
                return;
            // 跨图待恢复的宝宝登记在旧场景，移除通知必须发到主人当前场景，否则客户端残留旧实体。
            (int InstanceId, int MapId, long OwnerActorId) notifyScene = summon.SceneDetached
                ? summon.Owner.SceneKey
                : (summon.InstanceId, summon.SceneId, summon.SceneOwnerActorId);
            using GameByteWriter writer = new();
            writer.Double(summon.Handle);
            await BroadcastCombatAsync(notifyScene.InstanceId, notifyScene.MapId, 0, 10, writer.ToArray(),
                ownerActorId: notifyScene.OwnerActorId);
        }
        finally
        {
            // 死亡契约或通知抛错时释放占位；已完成最终标记的实例不再重试。
            if (!summon.Removed)
                Interlocked.Exchange(ref summon.Removing, 0);
        }
    }

    /// <summary>停服在全部账号及场景门外取消并等待所有已登记召唤时钟。</summary>
    /// <returns>所有在途回调退出后完成的任务。</returns>
    private async Task StopSummonTimersAsync()
    {
        skillSummonTimersStop.Cancel();
        Task[] tasks;
        lock (admission)
            tasks = ownerSkillSummonTimers.Values.Select(value => value.Completion).ToArray();
        await Task.WhenAll(tasks);
    }

    /// <summary>连接取消后在账号门外等待其召唤回调；实体留给随后持门的离场清理撤销。</summary>
    /// <param name="session">InputStop已经取消的准确连接。</param>
    /// <returns>该连接已登记的召唤任务全部退出后完成的任务。</returns>
    private async Task CancelAndWaitSessionSummonTimersAsync(ClientSession session)
    {
        Task task;
        lock (admission)
        {
            // 调用前session.Cancel已取消InputStop；只截取准确连接任务，绝不在门内等待回调。
            task = ownerSkillSummonTimers.TryGetValue(session.Id,
                out SkillSummonTimerInfo? scheduler) ? scheduler.Completion : Task.CompletedTask;
        }
        await task;
    }

    /// <summary>入场后补发该场景的活动召唤和真实技能池；由入场战斗场景门保护。</summary>
    /// <param name="session">新进入者。</param><param name="role">可信入场快照。</param>
    /// <returns>实体与技能池通知完成的任务。</returns>
    private async Task SendSkillSummonsAsync(ClientSession session, RoleInfo role)
    {
        foreach (SkillSummonInfo summon in GetSkillSummons(role))
        {
            await SendAsync(session, 0, 4, SkillSummonState(summon));
            await SendAsync(session, 2, 20, SkillSummonSkills(summon));
            foreach (CombatEffectInfo effect in summon.Snapshot.Combat.Effects.Values
                         .Where(value => value.ExpiresAt > Environment.TickCount64))
                await SendAsync(session, 2, 2, AddCombatEffect(summon.Handle, effect.Id, effect.SourceHandle));
        }
    }

    /// <summary>按固定客户端206578的double句柄、int数量及技能int数组编码技能池。</summary>
    /// <param name="summon">具有独立技能池的实体。</param><returns>2/20正文。</returns>
    private static byte[] SkillSummonSkills(SkillSummonInfo summon)
    {
        using GameByteWriter writer = new();
        writer.Double(summon.Handle);
        writer.Int(summon.Skills.Length);
        foreach (int skill in summon.Skills)
            writer.Int(skill);
        return writer.ToArray();
    }

    /// <summary>按entityProto创建分身或普通召唤；生命大于零且明确主人归属。</summary>
    /// <param name="summon">真实服务端实例。</param><returns>0/4实体正文。</returns>
    private byte[] SkillSummonState(SkillSummonInfo summon) => PacketHelper.Write(output =>
        PacketHelper.Nested(output, 1, PacketHelper.Write(entity =>
        {
            RoleInfo role = summon.Snapshot;
            PacketHelper.Int(entity, 1, summon.IsClone ? 4 : 3);
            PacketHelper.Double(entity, 2, summon.Handle);
            PacketHelper.Double(entity, 3, summon.TemplateId);
            // 客户端FindMyEntity按主人场景句柄查找宝宝，必须与0/4实体句柄一致。
            PacketHelper.Double(entity, 4, EntityHandle(role));
            PacketHelper.Int(entity, 5, summon.X);
            PacketHelper.Int(entity, 6, summon.Y);
            PacketHelper.Int(entity, 7, role.Direction);
            foreach ((int type, double value) in SkillSummonClientAttributes(summon).OrderBy(pair => pair.Key))
                if (type is not (0 or 1 or 2 or 3))
                    PacketHelper.Nested(entity, 8, Attribute(type, value));
            PacketHelper.Nested(entity, 8, Attribute(0, (double)summon.Hp));
            PacketHelper.Nested(entity, 8, Attribute(1, role.Mp));
            PacketHelper.Nested(entity, 8, Attribute(2, (double)summon.HpMax));
            PacketHelper.Nested(entity, 8, Attribute(3, role.MpMax));
            PacketHelper.Int(entity, 10, 0);
            PacketHelper.Text(entity, 11, role.Name);
            if (summon.IsClone)
                foreach ((int type, double value) in Appearance(role))
                    PacketHelper.Nested(entity, 13, Attribute(type, value));
            PacketHelper.Double(entity, 14, role.ActorId);
            PacketHelper.Text(entity, 15, summon.IsClone ? role.Name :
                config.Entry("MonstersConfig", summon.TemplateId).GetProperty("name").GetString() ?? "");
            PacketHelper.Int(entity, 16, role.ServerId);
        })));
}
