using System.Buffers.Binary;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>按固定客户端攻击模式消息维护本地全体及和平模式。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>注册真实C0/43单整数攻击模式入口，颜色与罪恶值由已保存事实同步。</summary>
    private void RegisterPkHandlers() => RegisterBinary(0, 43, ChangePkModeAsync);

    /// <summary>按AtkModelCC.postChangePkColor/Value恢复真实姓名颜色与罪恶值。</summary>
    /// <param name="session">准确角色连接。</param><param name="role">已提交角色。</param>
    /// <returns>自身罪恶及全场实体颜色发送完成的任务。</returns>
    private async Task SendPkFactsAsync(ClientSession session, RoleInfo role)
    {
        // 固定客户端45只读取罪恶值和时间；资料无衰减参数，本服不虚构自然扣减倒计时。
        await SendAsync(session, 0, 45, Integers(PkFactHelper.Value(role), 0));
        using GameByteWriter writer = new();
        writer.Double(EntityHandle(role));
        writer.Int(PkFactHelper.Color(role));
        await SendAsync(session, 0, 44, writer.ToArray());
        if (session.Ready) await BroadcastSceneAsync(session, 0, 44, writer.ToArray());
    }

    /// <summary>验证当前地图强制模式及可用关系，仅持久化全体或和平。</summary>
    /// <param name="session">已持账号门的角色。</param><param name="body">单个Int32模式。</param>
    /// <returns>模式持久化及S0/43确认完成的任务。</returns>
    private async Task ChangePkModeAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 4)
            throw new InvalidDataException("攻击模式请求长度无效。");
        int mode = BinaryPrimitives.ReadInt32LittleEndian(body);
        // 请求入口已持账号门，只读当前模式与状态，不再克隆整角色。
        RoleInfo role = roles.Peek(session);
        if (StrongerCombatHelper.Active(role, "peace"))
        {
            await SendPkModeAsync(session, role);
            throw new GameplayException("上古圣体的强制和平效果尚未结束。");
        }
        int forced = ForcedPkMode(role);
        if (forced != 0)
        {
            await SendPkModeAsync(session, role);
            if (mode != forced)
                throw new GameplayException("当前副本固定攻击模式，不能手动切换。");
            return;
        }
        if (mode is not (1 or 2))
            throw new GameplayException("当前开放全体和和平模式，关系战斗模式尚未开放。");
        if (role.Game.PkMode != mode)
            role = await CommitGameplayAsync(session, candidate => candidate.Game.PkMode = mode);
        await SendPkModeAsync(session, role);
    }

    /// <summary>同步地图生效模式，默认角色偏好为和平；强制模式不覆盖角色存档。</summary>
    /// <param name="session">接收方。</param><param name="role">当前角色快照。</param>
    /// <returns>S0/43发送任务。</returns>
    private Task SendPkModeAsync(ClientSession session, RoleInfo role) =>
        SendAsync(session, 0, 43, Integers(EffectivePkMode(role)));

    /// <summary>取得副本明确指定的强制模式，没有配置时返回零。</summary>
    /// <param name="role">当前地图的角色。</param><returns>InstanceConfig.attackMode。</returns>
    private int ForcedPkMode(RoleInfo role) => CombatEffectHelper.Number(
        config.GetMap(role.InstanceId, role.MapId).InstanceDefinition, "attackMode");

    /// <summary>计算当前地图实际攻击模式，不把尚未接通的关系模式退化为全体。</summary>
    /// <param name="role">当前角色。</param><returns>副本强制值或角色偏好。</returns>
    private int EffectivePkMode(RoleInfo role)
    {
        if (StrongerCombatHelper.Active(role, "peace")) return 2;
        int forced = ForcedPkMode(role);
        return forced != 0 ? forced : role.Game.PkMode;
    }

    /// <summary>验证同图两名存活角色及安全格；PK没有财产损失或未经确认的红名惩罚。</summary>
    /// <param name="source">施法者。</param><param name="target">受击者。</param>
    /// <returns>当前地图和阵营关系允许攻击时为真。</returns>
    private bool CanAttackPlayer(RoleInfo source, RoleInfo target)
    {
        if (source.ActorId == target.ActorId || source.AccountId == target.AccountId ||
            source.InstanceId != target.InstanceId || source.MapId != target.MapId ||
            SceneOwnerActorId(source) != SceneOwnerActorId(target) ||
            source.Hp <= 0 || target.Hp <= 0 || IsCombatSafe(source) || IsCombatSafe(target))
            return false;
        // 同阵营保护覆盖全体模式；国战敌对关系只在本剧本地图内生效。
        if (CountryWarHelper.Cities(config, CountryWarHelper.Current(source, config).Story)
            .Contains(source.InstanceId))
        {
            CountryWarStateInfo left = CountryWarHelper.Current(source, config);
            CountryWarStateInfo right = CountryWarHelper.Current(target, config);
            return !StrongerCombatHelper.Active(source, "peace") &&
                left.Season == right.Season && left.Story > 0 && left.Story == right.Story &&
                left.Camp > 0 && right.Camp > 0 && left.Camp != right.Camp &&
                CountryWarHelper.Phase(source, config).Phase == 3 && CountryWarHelper.CaptureTime(config);
        }
        return EffectivePkMode(source) == 1;
    }

    /// <summary>按客户端安全区逐格点集验证可信坐标，不以地图名称推断整图安全。</summary>
    /// <param name="role">已经推进移动的角色。</param><returns>当前格属于安全点集时为真。</returns>
    private bool IsCombatSafe(RoleInfo role)
    {
        JsonElement area = config.GetMap(role.InstanceId, role.MapId).Area;
        return area.TryGetProperty("safeArea", out JsonElement safe) &&
            safe.EnumerateArray().Any(point => CombatEffectHelper.Number(point, "posX", -1) == role.X &&
                CombatEffectHelper.Number(point, "posY", -1) == role.Y);
    }

    /// <summary>确认连接仍是同一账号准确所有者，跨账号攻击在所有账号门内再次执行此检查。</summary>
    /// <param name="session">候选会话。</param><returns>允许继续角色战斗时为真。</returns>
    private bool IsCombatOwner(ClientSession session) =>
        !stopping && !session.InputStop.IsCancellationRequested && !session.Superseded && session.Ready &&
        session.ActorId > 0 && accounts.TryGetValue(session.AccountId, out ClientSession? owner) &&
        ReferenceEquals(owner, session) && !roles.IsFrozen(session);

    /// <summary>持账号门清除旧场景临时效果；仅仍Ready且允许通知时推送移除，避免旧状态跨图。</summary>
    /// <param name="session">准确所有者。</param>
    /// <param name="notify">断线和旧会话清理时为假；已离场也只清状态，不写关闭或离场连接。</param>
    /// <returns>效果移除及面板同步完成的任务；不修改永久技能学习事实。</returns>
    private async Task ClearRoleCombatEffectsAsync(ClientSession session, bool notify = true)
    {
        // 清理前只读旧权威引用作为移除广播基线，更新后旧对象保持未修改。
        RoleInfo before = roles.Peek(session);
        if (before.Combat.Effects.Count == 0 && before.Combat.UiProtections.Count == 0 &&
            before.Combat.ShieldSlows.Count == 0 &&
            before.Combat.MapId == 0 && before.Combat.Stronger.Ends.Count == 0 &&
            before.Combat.Stronger.Marks.Count == 0 && before.Combat.Stronger.CreationForm == 0)
            return;
        RoleInfo after = roles.Update(session, candidate =>
        {
            candidate.Combat.Effects.Clear();
            // 技能说明保护同属旧场景临时状态，不能跨切图、断线或会话交接保留。
            candidate.Combat.UiProtections.Clear();
            candidate.Combat.ShieldSlows.Clear();
            candidate.Combat.Stronger = new();
            candidate.Combat.Resources.Remove(866);
            candidate.Combat.InstanceId = 0;
            candidate.Combat.MapId = 0;
            RoleAttrHelper.Recalculate(candidate, config);
        });
        if (!notify || !session.Ready)
            return;
        foreach (CombatEffectInfo effect in before.Combat.Effects.Values)
            await BroadcastCombatAsync(before, 2, 3, RemoveCombatEffect(EntityHandle(before), effect.Id));
        if (CelestialDharmakayaCombatHelper.FormEffect(before, config, Environment.TickCount64) is not null)
            await SendCelestialFormStateAsync(session);
        await SendAsync(session, 0, 8, AttributeState(after));
        await BroadcastCombatAsync(after, 0, 24, EntityAttributeState(after));
    }

    /// <summary>编码UserSkill.postDoRemoveBuff所读取的实体和效果编号。</summary>
    /// <param name="handle">目标实体。</param><param name="effect">EffectsConfig编号。</param>
    /// <returns>S2/3自定义正文。</returns>
    private static byte[] RemoveCombatEffect(long handle, int effect)
    {
        using GameByteWriter writer = new();
        writer.Double(handle); writer.Int(effect);
        return writer.ToArray();
    }
}
