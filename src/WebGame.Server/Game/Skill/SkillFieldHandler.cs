using System.Collections.Concurrent;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>由主人的实例时钟推进领域和固定地物；不扫描全服，也不把地物交给跟随召唤AI。</summary>
public sealed partial class NetworkEngine
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<long, SkillFieldInfo>> ownerSkillFields = [];
    private readonly ConcurrentDictionary<(int Instance, int Scene, long Owner),
        ConcurrentDictionary<long, SkillFieldInfo>> sceneSkillFields = [];
    private readonly ConcurrentDictionary<long, SkillFieldInfo> skillFieldSources = [];
    private long nextSkillFieldHandle = 3_000_000_000_000;
    [ThreadStatic] private static HashSet<int>? checkingSkillFields;

    /// <summary>字段只由所属账号及场景门写入；并发索引用于其他玩家入场时查找。</summary>
    private sealed class SkillFieldInfo
    {
        public required long Handle;
        public required ClientSession Owner;
        public required SkillContext Context;
        public required int EffectId;
        public required int Type;
        public required long TargetHandle;
        public required int X;
        public required int Y;
        public required int TemplateId;
        public required int[] Skills;
        public required long ExpiresAt;
        public required long SceneOwner;
        public readonly Dictionary<int, long> NextCasts = [];
        public readonly List<SkillCastRuntime> Casts = [];
        public bool Removed;
    }

    /// <summary>验证领域子技能或地物真实模板及AI；循环依赖不能仅因根效果可展示而放行。</summary>
    /// <param name="effectId">EffectsConfig真实编号。</param>
    /// <returns>能够执行整个领域或地物生命周期时为真。</returns>
    private bool CanExecuteSkillField(int effectId)
    {
        HashSet<int> path = checkingSkillFields ??= [];
        if (path.Count >= 8 || !path.Add(effectId))
            return false;
        try
        {
            if (!config.TryEntry("EffectsConfig", effectId, out JsonElement effect) ||
                !effect.TryGetProperty("args", out JsonElement args) || args.ValueKind != JsonValueKind.Object ||
                CombatEffectHelper.Number(effect, "duration") < 0 ||
                CombatEffectHelper.Number(effect, "interval") < 0)
                return false;
            int type = CombatEffectHelper.Number(effect, "type");
            if (type == 7)
                return CombatEffectHelper.Number(effect, "duration") > 0;
            if (type == 19)
                return CombatEffectHelper.Number(effect, "duration") > 0 &&
                    CombatEffectHelper.Number(effect, "interval") > 0 &&
                    CanExecuteSkillClosure(CombatEffectHelper.Number(args, "a"), []);
            int fieldTemplateId = CombatEffectHelper.Number(args, "a");
            if (type != 13 || !double.IsFinite(CombatEffectHelper.Value(args, "f", 1)) ||
                CombatEffectHelper.Value(args, "f", 1) < 0 ||
                CombatEffectHelper.Number(effect, "duration") <= 0 && CombatEffectHelper.Value(args, "b") <= 0 ||
                !config.TryEntry("MonstersConfig", fieldTemplateId, out JsonElement template) ||
                CombatEffectHelper.Number(template, "type") != 6 ||
                !template.TryGetProperty("attrs", out JsonElement attributes) ||
                attributes.ValueKind != JsonValueKind.Array)
                return false;
            int[] skills = SkillFieldTemplateSkills(template);
            return skills.Length > 0 && skills.All(id => CanExecuteSkillClosure(id, []));
        }
        finally
        {
            // 能力检查是同步递归；同线程路径在退出时释放，其他并发请求有各自的路径。
            path.Remove(effectId);
        }
    }

    /// <summary>只读取真实地物AI技能，不用同名怪物或猜测技能补齐缺失配置。</summary>
    /// <param name="template">MonstersConfig地物项。</param>
    /// <returns>完整技能号；AI缺失时为空。</returns>
    private int[] SkillFieldTemplateSkills(JsonElement template)
    {
        int aiId = CombatEffectHelper.Number(template, "ai");
        if (!config.TryEntry("AiCfgClient", aiId, out JsonElement ai) ||
            !ai.TryGetProperty("skills", out JsonElement skills) || skills.ValueKind != JsonValueKind.Array)
            return [];
        int level = CombatEffectHelper.Number(template, "skillLevel");
        return skills.EnumerateArray().Select(value => checked(value.GetInt32() + level)).Distinct().ToArray();
    }

    /// <summary>在已持全部场景参与账号门和战斗门时创建字段，不在内部重新获取账号门。</summary>
    /// <param name="owner">准确施法会话。</param><param name="context">固定来源面板。</param>
    /// <param name="targetHandle">真实附着目标。</param><param name="x">目标横坐标。</param>
    /// <param name="y">目标纵坐标。</param><param name="effectId">真实效果号。</param>
    /// <param name="peers">本次已锁定参与者。</param><param name="depth">递归深度。</param>
    /// <returns>字段登记及实体、效果同步完成的任务。</returns>
    private async Task ApplySkillFieldAsync(ClientSession owner, SkillContext context, long targetHandle,
        int x, int y, int effectId, ClientSession[] peers, int depth)
    {
        if (depth >= 8 || !CanExecuteSkillField(effectId) || !IsCombatOwner(owner))
            return;
        JsonElement effect = config.Entry("EffectsConfig", effectId);
        JsonElement args = effect.GetProperty("args");
        int type = CombatEffectHelper.Number(effect, "type");
        SkillTarget? target = FindSkillTarget(context.Source, targetHandle, peers);
        if (type is 7 or 19)
        {
            if (target is null)
                return;
            // 客户端先验证areaSkill属性，再接受setAreaSkill限定的Buff。
            if (type == 7)
                await BroadcastCombatAsync(context.Source, 0, 42,
                    SkillFieldAreaProperty(targetHandle, context.SkillId));
            if (target.Session is ClientSession peer)
                await AddRoleCombatEffectAsync(peer, context.Source, context.SkillId, effectId,
                    context.Now, context.SourceHandle, peers, depth, context);
            else if (target.Monster is MonsterInfo monster)
                await AddMonsterCombatEffectAsync(context.Source, monster, context.SkillId, effectId,
                    context.Now, context.SourceHandle, peers, depth, context);
            else
                await ApplySkillSummonEffectAsync(owner, context, target, effectId, peers, depth + 1,
                    fieldAttached: true);
            // 免疫或概率拒绝后不登记一个没有真实Buff事实的领域。
            if (!TargetSkillEffects(target).Any(value => value.Id == effectId &&
                    value.SourceHandle == context.SourceHandle && value.ExpiresAt > context.Now))
            {
                if (type == 7)
                    await BroadcastCombatAsync(context.Source, 0, 42, SkillFieldAreaProperty(targetHandle,
                        ActiveSkillFieldArea(context.Source, targetHandle)));
                return;
            }
        }
        else
        {
            // selfEff的目标是自己，但地物必须使用原施法目标格，不能生在主人脚下。
            (x, y) = (context.TargetX, context.TargetY);
            if (!config.IsWalkable(context.Source.InstanceId, context.Source.MapId, x, y))
                return;
        }
        ConcurrentDictionary<long, SkillFieldInfo> owned = ownerSkillFields.GetOrAdd(owner.Id, _ => new());
        int group = CombatEffectHelper.Number(effect, "group", effectId);
        foreach (SkillFieldInfo previous in owned.Values.Where(value =>
                     value.TargetHandle == targetHandle && value.Type == type &&
                     CombatEffectHelper.Number(config.Entry("EffectsConfig", value.EffectId), "group", value.EffectId) == group).ToArray())
            await RemoveSkillFieldOwnedAsync(previous, true, preserveArea: type == 7);
        int templateId = type == 13 ? CombatEffectHelper.Number(args, "a") : 0;
        int[] skills = type == 13
            ? SkillFieldTemplateSkills(config.Entry("MonstersConfig", templateId))
            : type == 19 ? [CombatEffectHelper.Number(args, "a")] : [];
        long handle = Interlocked.Increment(ref nextSkillFieldHandle);
        RoleInfo snapshot = context.Source.Clone();
        if (type == 13)
        {
            // 本地规则：地物伤害继承本次主人面板乘f；模板的1点攻击仅用于客户端实体展示。
            double rate = CombatEffectHelper.Value(args, "f", 1);
            foreach (int attribute in snapshot.Game.Attributes.Keys.ToArray())
                snapshot.Game.Attributes[attribute] = Math.Truncate(snapshot.Game.Attributes[attribute] * rate);
            snapshot.Combat = new();
            snapshot.Game.Attributes[68] = 0;
            // 镜像领域与普通切割一并禁止继承法象的临时刀刀切割。
            snapshot.Game.Attributes[662] = 0;
            snapshot.X = x;
            snapshot.Y = y;
        }
        int duration = CombatEffectHelper.Number(effect, "duration");
        if (duration == 0)
            duration = checked((int)(CombatEffectHelper.Value(args, "b") * 1000));
        // 地物先恢复配置的秒数基值，再应用准确职业说明，不能把说明增加的时长覆盖回原值。
        duration = SkillUiRuleHelper.EffectDuration(context.Source, config, effectId, duration);
        SkillFieldInfo field = new()
        {
            Handle = handle, Owner = owner, EffectId = effectId, Type = type,
            Context = context with { Source = snapshot, SourceHandle = type == 13 ? handle : context.SourceHandle,
                FixedAreaCenter = true },
            TargetHandle = targetHandle, X = x, Y = y, TemplateId = templateId, Skills = skills,
            ExpiresAt = checked(context.Now + duration),
            SceneOwner = SceneOwnerActorId(context.Source)
        };
        foreach (int skill in skills)
            field.NextCasts[skill] = checked(context.Now + SkillFieldInterval(field, skill));
        owned[handle] = field;
        sceneSkillFields.GetOrAdd((snapshot.InstanceId, snapshot.MapId, field.SceneOwner),
            _ => new())[handle] = field;
        if (type == 13)
        {
            skillFieldSources[handle] = field;
            await BroadcastCombatAsync(snapshot, 0, 4, SkillFieldEntityState(field));
            await BroadcastCombatAsync(snapshot, 2, 20, SkillFieldSkillsState(field));
        }
    }

    /// <summary>读取每项真实技能CD；领域使用效果interval，未注明的地物AI间隔本地取一秒。</summary>
    /// <param name="field">当前字段。</param><param name="skill">完整技能号。</param>
    /// <returns>至少100ms的周期。</returns>
    private int SkillFieldInterval(SkillFieldInfo field, int skill)
    {
        if (field.Type == 19)
            return Math.Max(100, CombatEffectHelper.Number(config.Entry("EffectsConfig", field.EffectId), "interval"));
        JsonElement entry = config.Entry("SkillsConfig", skill);
        return Math.Max(100, CombatEffectHelper.Number(SkillDescription(entry), "cd", 1000));
    }

    /// <summary>仅遍历本会话拥有的字段；调用方已持场景账号升序门和战斗门。</summary>
    /// <param name="owner">准确主人会话。</param><param name="role">当前主人。</param>
    /// <param name="peers">当前已锁参与者。</param><param name="now">单调毫秒。</param>
    /// <returns>到期清理和本周期子技能执行完成的任务。</returns>
    private async Task AdvanceRoleSkillFieldsOwnedAsync(ClientSession owner, RoleInfo role,
        ClientSession[] peers, long now)
    {
        if (!ownerSkillFields.TryGetValue(owner.Id, out var owned))
            return;
        foreach (SkillFieldInfo field in owned.Values.ToArray())
        {
            SkillTarget? attached = field.Type == 13 ? null :
                FindSkillTarget(role, field.TargetHandle, peers);
            bool attachedValid = field.Type == 13 || attached is not null &&
                TargetSkillEffects(attached).Any(value => value.Id == field.EffectId &&
                    value.SourceHandle == field.Context.SourceHandle && value.ExpiresAt > now);
            if (field.Removed || role.Hp <= 0 || field.ExpiresAt <= now || !attachedValid ||
                role.MapId != field.Context.Source.MapId || role.InstanceId != field.Context.Source.InstanceId ||
                SceneOwnerActorId(role) != field.SceneOwner)
            {
                await RemoveSkillFieldOwnedAsync(field, true);
                continue;
            }
            if (attached is not null)
                (field.X, field.Y) = (attached.X, attached.Y);
            field.Casts.RemoveAll(value => value.Stopped || !owner.SkillExecutions.Contains(value));
            foreach (int skill in field.Skills)
            {
                if (field.NextCasts[skill] > now)
                    continue;
                // 每次回调每技能至多一次，不把卡顿积压变成瞬间多倍伤害。
                field.NextCasts[skill] = checked(now + SkillFieldInterval(field, skill));
                SkillContext tick = field.Context with
                {
                    SkillId = skill, TargetHandle = 0, TargetX = field.X, TargetY = field.Y, Now = now
                };
                JsonElement entry = config.Entry("SkillsConfig", skill);
                SkillTarget? primary = SelectSkillTargets(tick, entry, null, peers).FirstOrDefault();
                int cast = CombatEffectHelper.Number(entry, "castType", 2);
                if (primary is null && cast is not (3 or 6 or 9))
                    continue;
                tick = tick with { TargetHandle = primary?.Handle ?? 0 };
                ISkillScript? script = SkillRegistry.Create(skill, config);
                if (script is null)
                    continue;
                SkillCastRuntime runtime = new()
                { Context = tick, Chain = new SkillExecution(skill), RetainUntil = now };
                runtime.Chain.TryEnter(skill, 0);
                runtime.Scripts.Add((script, tick));
                // 每周期独立事件去重；延时段仍归属本字段，字段终止时一并取消。
                field.Casts.Add(runtime);
                owner.SkillExecutions.Add(runtime);
                await ExecuteSkillActionsAsync(owner, runtime, tick, script.Start(tick), peers, 0);
                if (field.Removed || roles.Peek(owner).Hp <= 0)
                    break;
            }
        }
    }

    /// <summary>供上下文刷新读取固定地物来源，不将其位置覆盖成移动中的主人坐标。</summary>
    /// <param name="handle">来源实体句柄。</param><param name="source">有效地物的独立施法快照。</param>
    /// <returns>句柄属于存活地物时为真。</returns>
    private bool TryGetSkillFieldSource(long handle, out RoleInfo? source)
    {
        source = null;
        if (!skillFieldSources.TryGetValue(handle, out SkillFieldInfo? field) || field.Removed ||
            field.ExpiresAt <= Environment.TickCount64)
            return false;
        source = field.Context.Source.Clone();
        source.X = field.X;
        source.Y = field.Y;
        return true;
    }

    /// <summary>在准确主人离场或死亡链清理所属字段；调用方持主人账号门及原场景门。</summary>
    /// <param name="owner">待清理的准确会话。</param><param name="notify">是否广播移除。</param>
    /// <param name="sceneOwned">调用方是否已持原场景门，死亡清理须传真以避免重入。</param>
    /// <returns>全部字段和延时段取消完成的任务。</returns>
    private async Task StopRoleSkillFieldsOwnedAsync(ClientSession owner, bool notify = true, bool sceneOwned = false)
    {
        if (!ownerSkillFields.TryGetValue(owner.Id, out var owned))
            return;
        foreach (SkillFieldInfo field in owned.Values.ToArray())
        {
            SemaphoreSlim? gate = sceneOwned ? null :
                CombatGate(field.Context.Source.InstanceId, field.Context.Source.MapId, field.SceneOwner);
            if (gate is not null)
                await gate.WaitAsync();
            try { await RemoveSkillFieldOwnedAsync(field, notify); }
            finally { gate?.Release(); }
        }
        ownerSkillFields.TryRemove(owner.Id, out _);
    }

    /// <summary>撤销单个字段及其延时动作；普通Buff的移除和驱散事实由目标实例维护。</summary>
    /// <param name="field">准确字段。</param><param name="notify">是否发送实体或标记撤销。</param>
    /// <param name="preserveArea">同组重施保留刚同步的领域选择，避免客户端拒绝后续Buff。</param>
    /// <returns>清理通知完成的任务；重复调用无副作用。</returns>
    private async Task RemoveSkillFieldOwnedAsync(SkillFieldInfo field, bool notify, bool preserveArea = false)
    {
        if (field.Removed)
            return;
        field.Removed = true;
        foreach (SkillCastRuntime runtime in field.Casts)
        {
            StopSkillRuntime(runtime, Environment.TickCount64);
            field.Owner.SkillExecutions.Remove(runtime);
        }
        field.Casts.Clear();
        if (ownerSkillFields.TryGetValue(field.Owner.Id, out var owned))
            owned.TryRemove(field.Handle, out _);
        var key = (field.Context.Source.InstanceId, field.Context.Source.MapId, field.SceneOwner);
        if (sceneSkillFields.TryGetValue(key, out var scene))
            scene.TryRemove(field.Handle, out _);
        skillFieldSources.TryRemove(field.Handle, out _);
        if (!notify)
            return;
        if (field.Type == 13)
        {
            using GameByteWriter writer = new();
            writer.Double(field.Handle);
            await BroadcastCombatAsync(key.Item1, key.Item2, 0, 10, writer.ToArray(),
                ownerActorId: field.SceneOwner);
        }
        if (field.Type == 7 && !preserveArea)
            await BroadcastCombatAsync(field.Context.Source, 0, 42,
                SkillFieldAreaProperty(field.TargetHandle,
                    ActiveSkillFieldArea(field.Context.Source, field.TargetHandle)));
    }

    /// <summary>同场景多个领域标记并存时选最新有效项，单个标记结束不能清掉其他选择。</summary>
    /// <param name="role">场景归属快照。</param><param name="target">目标句柄。</param>
    /// <returns>当前领域技能；没有标记时为零。</returns>
    private int ActiveSkillFieldArea(RoleInfo role, long target) =>
        sceneSkillFields.TryGetValue((role.InstanceId, role.MapId,
                SceneOwnerActorId(role)), out var scene)
            ? scene.Values.Where(value => value.Type == 7 && value.TargetHandle == target &&
                    !value.Removed && value.ExpiresAt > Environment.TickCount64)
                .OrderByDescending(value => value.Context.Now).ThenByDescending(value => value.Handle)
                .Select(value => value.Context.SkillId).FirstOrDefault() : 0;

    /// <summary>新角色入场时只补发本场景仍有效的地物和领域标记。</summary>
    /// <param name="session">准确入场连接。</param><param name="role">可信场景快照。</param>
    /// <returns>实体、技能池及效果补发完成的任务。</returns>
    private async Task SendSkillFieldsAsync(ClientSession session, RoleInfo role)
    {
        if (!sceneSkillFields.TryGetValue((role.InstanceId, role.MapId,
                SceneOwnerActorId(role)), out var scene))
            return;
        // 旧领域先补发，最新领域最后设置areaSkill，保持与正常施放时相同的选择。
        foreach (SkillFieldInfo field in scene.Values.Where(value =>
                     !value.Removed && value.ExpiresAt > Environment.TickCount64)
                     .OrderBy(value => value.Context.Now).ThenBy(value => value.Handle).ToArray())
        {
            if (field.Type == 13)
            {
                await SendAsync(session, 0, 4, SkillFieldEntityState(field));
                await SendAsync(session, 2, 20, SkillFieldSkillsState(field));
            }
            else
            {
                if (field.Type == 7)
                    await SendAsync(session, 0, 42, SkillFieldAreaProperty(
                        field.TargetHandle, field.Context.SkillId));
                await SendAsync(session, 2, 2, AddCombatEffect(field.TargetHandle,
                    field.EffectId, field.Context.SourceHandle));
            }
        }
    }

    /// <summary>客户端EnProp.areaSkill=191，只临时标记领域，不永久授予技能。</summary>
    /// <param name="target">目标实体。</param><param name="skill">领域技能，零表示撤销。</param>
    /// <returns>原生S0/42属性正文。</returns>
    private static byte[] SkillFieldAreaProperty(long target, int skill) => PacketHelper.Write(output =>
    {
        PacketHelper.Double(output, 1, target);
        PacketHelper.Nested(output, 2, Attribute(191, skill));
    });

    /// <summary>为真实地物同步AI技能，布局与召唤相同。</summary>
    /// <param name="field">地物实例。</param><returns>原生S2/20正文。</returns>
    private static byte[] SkillFieldSkillsState(SkillFieldInfo field)
    {
        using GameByteWriter writer = new();
        writer.Double(field.Handle);
        writer.Int(field.Skills.Length);
        foreach (int skill in field.Skills)
            writer.Int(skill);
        return writer.ToArray();
    }

    /// <summary>地物使用entity.type3及真实type6怪物模板，生命为正以满足客户端创建条件。</summary>
    /// <param name="field">真实地物。</param><returns>原生S0/4实体正文。</returns>
    private byte[] SkillFieldEntityState(SkillFieldInfo field) => PacketHelper.Write(output =>
        PacketHelper.Nested(output, 1, PacketHelper.Write(entity =>
        {
            RoleInfo role = field.Context.Source;
            JsonElement template = config.Entry("MonstersConfig", field.TemplateId);
            PacketHelper.Int(entity, 1, 3);
            PacketHelper.Double(entity, 2, field.Handle);
            PacketHelper.Double(entity, 3, field.TemplateId);
            PacketHelper.Double(entity, 4, MasterHandle(role));
            PacketHelper.Int(entity, 5, field.X);
            PacketHelper.Int(entity, 6, field.Y);
            PacketHelper.Int(entity, 7, role.Direction);
            foreach (JsonElement attribute in template.GetProperty("attrs").EnumerateArray())
            {
                int type = attribute.GetProperty("type").GetInt32();
                if (type is not (0 or 1 or 2 or 3))
                    PacketHelper.Nested(entity, 8, Attribute(type, attribute.GetProperty("value").GetDouble()));
            }
            PacketHelper.Nested(entity, 8, Attribute(0, 1));
            PacketHelper.Nested(entity, 8, Attribute(1, 0));
            PacketHelper.Nested(entity, 8, Attribute(2, 1));
            PacketHelper.Nested(entity, 8, Attribute(3, 0));
            PacketHelper.Int(entity, 10, 0);
            PacketHelper.Text(entity, 11, role.Name);
            PacketHelper.Double(entity, 14, role.ActorId);
            PacketHelper.Text(entity, 15, template.GetProperty("name").GetString() ?? "");
            PacketHelper.Int(entity, 16, role.ServerId);
        })));
}
