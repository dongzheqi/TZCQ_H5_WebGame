namespace WebGame.Server;

/// <summary>在独立角色快照内计算玩法，先发布缓存并同步客户端，数据库写回统一交由周期时钟。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>在独立快照中计算变更和升级回满，先发布缓存与通知；调用方必须持有账号门。</summary>
    /// <param name="session">准确角色所有者；切图期间允许暂未Ready。</param>
    /// <param name="change">只修改候选内存，不进行数据库或网络操作。</param>
    /// <param name="operationKey">可选幂等键；与候选一起随待保存缓存持久化。</param>
    /// <param name="notify">战斗死亡结算可延迟通知至飘字之后，提交及发布行为保持一致。</param>
    /// <returns>已发布的角色快照；重复操作返回当前状态，数据库写入仅由周期存档完成。</returns>
    private async Task<RoleInfo> CommitGameplayAsync(ClientSession session, Action<RoleInfo> change,
        string? operationKey = null, bool notify = true)
    {
        if (stopping || session.Superseded || session.ActorId == 0 ||
            !accounts.TryGetValue(session.AccountId, out ClientSession? owner) || owner != session)
            throw new GameplayException("当前连接不能操作角色。");
        if (roles.IsFrozen(session))
            throw new GameplayException("数据库提交待确认，角色写入暂时关闭；请使用保存角色重试确认。");
        // 变更前只读权威引用作为基线，发布新候选后旧对象不会再被修改。
        RoleInfo before = roles.Peek(session);
        // 公共首位预留须先按权威角色确认，不能被后续候选覆盖提交凭据。
        await PrepareFirstAchievementChangeAsync(before);
        // 新局或其它经济操作前先确认既有中奖，避免覆盖角色上的公共提交凭据。
        await PrepareFlippingFunChangeAsync(before);
        if (operationKey is not null && before.Game.Claims.Contains(operationKey))
            return before;
        RoleInfo candidate = before.Clone();
        candidate.Game.ExperienceGain = 0;
        // 先按当前单服期开奖表准备角色期次，之后的注单和加注券共享同一边界。
        await PrepareMarkSixChangeAsync(candidate);
        // 先冻结边界及清理旧季实例，业务入口不能在延迟投递间隙消费过期材料。
        await PrepareCountryWarChangeAsync(candidate);
        // 先按变更前的奇遇及分钟游标结算修炼，重置、换装和新奇遇不能追溯改写离线收益。
        FlyingSwordAdventureHelper.AdvanceOffline(candidate, config);
        change(candidate);
        // 战斗等委托可能替换整份Game；保存前再次移除已冻结旧季实例。
        ExpireEndedCountryWarItems(candidate);
        GameplayEventHelper.Refresh(candidate, config);
        // 本次升级产生的等级奇遇奖励一并兑现；已推进的修炼游标不会重复计算。
        FlyingSwordAdventureHelper.AdvanceOffline(candidate, config);
        // 特权自动开红包只在即将写角色行的独立候选中结算，不能由普通状态刷新触发。
        RedPacketHelper.ProcessAutoOpen(candidate, config);
        FlyingSwordHelper.ProcessPending(candidate, config);
        bool leveledUp = (long)candidate.Level + candidate.Game.ExtraLevel >
            (long)before.Level + before.Game.ExtraLevel;
        RoleAttrHelper.Recalculate(candidate, config);
        // 首次攻击门槛使用本次最终面板，不能落后一笔操作才显示可领取。
        FlyingSwordAdventureHelper.Refresh(candidate, config);
        // 升级后使用最终属性上限回满血蓝。
        if (leveledUp)
        {
            // 升级后使用最终属性上限回血回蓝，与本次等级变更在同一角色行保存。
            candidate.Hp = candidate.HpMax;
            candidate.Mp = candidate.MpMax;
            candidate.Game.Attributes[0] = candidate.Hp;
            candidate.Game.Attributes[1] = candidate.Mp;
        }
        // 天劫UI禁止任何回血；包括升级回满、装备和遗留技能恢复，都不能绕过试炼规则。
        if (MainlandTrialIsActive(session) && candidate.Hp > before.Hp)
        {
            candidate.Hp = Math.Min(before.Hp, candidate.HpMax);
            candidate.Game.Attributes[0] = candidate.Hp;
        }
        // 首位预留只更新内存公共缓存，角色资格与经济随后发布；公共门不跨网络通知。
        FirstAchievementReservation firstReservation = await FirstAchievementReserveAsync(candidate);
        CountryWarReservation warReservation;
        try { warReservation = await CountryWarReserveAsync(candidate); }
        catch
        {
            await FirstAchievementReleaseAsync(firstReservation);
            throw;
        }
        MarkSixReservation markSixReservation;
        try { markSixReservation = await MarkSixReserveAsync(before, candidate); }
        catch
        {
            CountryWarRelease(warReservation);
            await FirstAchievementReleaseAsync(firstReservation);
            throw;
        }
        FlippingFunReservation flippingFunReservation;
        try { flippingFunReservation = await FlippingFunReserveAsync(before, candidate); }
        catch
        {
            CountryWarRelease(warReservation);
            try { await FirstAchievementReleaseAsync(firstReservation); }
            finally { await MarkSixReleaseAsync(markSixReservation); }
            throw;
        }
        // 幂等领取键随候选一起进入缓存，后续由周期存档落库，防止重复请求再次发奖。
        if (operationKey is not null)
            candidate.Game.Claims.Add(operationKey);
        try
        {
            // 先发布到角色缓存并保留待保存标记，后续通知和响应不再等待数据库往返。
            roles.PublishOwned(session, candidate);
        }
        catch
        {
            // 发布前失败需要撤销全部公共预留，保持与旧事务失败路径一致。
            CountryWarRelease(warReservation);
            try { await FirstAchievementReleaseAsync(firstReservation); }
            finally
            {
                try { await FlippingFunReleaseAsync(flippingFunReservation); }
                finally { await MarkSixReleaseAsync(markSixReservation); }
            }
            throw;
        }
        // 公共预留按已发布候选确认；单项发布失败只记录，不回退已发布数据。
        try { await FirstAchievementPublishAsync(firstReservation, candidate); }
        catch (Exception ex) { UIMessage.SendLogger($"角色 {candidate.ActorId} 首杀公共事实发布失败：{ex.GetType().Name}，{ex.Message}"); }
        CountryWarPublish(warReservation, candidate);
        try { await MarkSixPublishAsync(markSixReservation, candidate); }
        catch (Exception ex) { UIMessage.SendLogger($"角色 {candidate.ActorId} 六合彩公共事实发布失败：{ex.GetType().Name}，{ex.Message}"); }
        try { await FlippingFunPublishAsync(flippingFunReservation, candidate); }
        catch (Exception ex) { UIMessage.SendLogger($"角色 {candidate.ActorId} 翻翻乐公共事实发布失败：{ex.GetType().Name}，{ex.Message}"); }
        // 切图时由EnterScene发送新实体，避免对已删除实体推属性。
        if (notify)
            await NotifyCommittedGameplayAsync(session, before, candidate);
        // 通知已入队后直接返回已发布权威引用，数据库写回完全交由周期时钟处理。
        return candidate;
    }

    /// <summary>击杀、泡点经验、拾取奖励等纯内存进度：只发布候选并标记待保存，不执行公共预留、全量刷新和数据库写入。</summary>
    /// <param name="session">准确角色所有者。</param>
    /// <param name="change">只修改候选内存，不得访问数据库或网络。</param>
    /// <returns>变更前引用与发布后的候选，供调用方做差分通知。</returns>
    private async Task<(RoleInfo Before, RoleInfo After)> ApplyMemoryProgressAsync(ClientSession session,
        Action<RoleInfo> change)
    {
        // 与完整提交共用所有权校验，切换账号或已停止时不能继续推进击杀奖励。
        if (stopping || session.Superseded || session.ActorId == 0 ||
            !accounts.TryGetValue(session.AccountId, out ClientSession? owner) || owner != session)
            throw new GameplayException("当前连接不能操作角色。");
        // 冻结期间写入会覆盖待确认的数据库结果，直接拒绝本次击杀推进。
        if (roles.IsFrozen(session))
            throw new GameplayException("数据库提交待确认，角色写入暂时关闭；请使用保存角色重试确认。");
        // 变更前引用只读作为差分基线；候选独占克隆一次，异常时不会污染权威角色。
        RoleInfo before = roles.Peek(session);
        RoleInfo candidate = before.Clone();
        candidate.Game.ExperienceGain = 0;
        change(candidate);
        // 红包自动开启与飞剑自动领取是特权行为，击杀路径也必须即时结算。
        RedPacketHelper.ProcessAutoOpen(candidate, config);
        FlyingSwordHelper.ProcessPending(candidate, config);
        // 击杀奖励可能跨级；升级必须立即刷新系统和面板，不能等到周期存档。
        if ((long)candidate.Level + candidate.Game.ExtraLevel > (long)before.Level + before.Game.ExtraLevel)
        {
            GameplayEventHelper.Refresh(candidate, config);
            RoleAttrHelper.Recalculate(candidate, config);
            candidate.Hp = candidate.HpMax;
            candidate.Mp = candidate.MpMax;
            candidate.Game.Attributes[0] = candidate.Hp;
            candidate.Game.Attributes[1] = candidate.Mp;
        }
        // 天劫期间禁止任何回血，升级回满也不能绕过试炼规则。
        if (MainlandTrialIsActive(session) && candidate.Hp > before.Hp)
        {
            candidate.Hp = Math.Min(before.Hp, candidate.HpMax);
            candidate.Game.Attributes[0] = candidate.Hp;
        }
        // 首杀首获需要跨玩家公共凭据；只有命中时才走轻量首获提交，不重跑其他经济系统。
        if (NeedsFirstAchievementReservation(before, candidate))
            return (before, await CommitFirstAchievementProgressAsync(session, before, candidate));
        // 普通击杀只发布内存候选，由周期存档批量写回。
        return (before, roles.PublishOwned(session, candidate));
    }

    /// <summary>发布已独立克隆并完成计算的受击候选，不重复克隆整份角色。</summary>
    /// <param name="session">准确角色所有者，调用方已持账号门。</param>
    /// <param name="candidate">独占且已完成修改的候选。</param>
    /// <returns>发布后的角色引用。</returns>
    private RoleInfo PublishPreparedMemoryProgress(ClientSession session, RoleInfo candidate)
    {
        // 与完整提交共用所有权校验，切换账号或已停止时不能发布受击结果。
        if (stopping || session.Superseded || session.ActorId == 0 ||
            !accounts.TryGetValue(session.AccountId, out ClientSession? owner) || owner != session)
            throw new GameplayException("当前连接不能操作角色。");
        // 冻结期间写入会覆盖待确认的数据库结果，直接拒绝本次受击推进。
        if (roles.IsFrozen(session))
            throw new GameplayException("数据库提交待确认，角色写入暂时关闭；请使用保存角色重试确认。");
        candidate.Game.ExperienceGain = 0;
        return roles.PublishOwned(session, candidate);
    }

    /// <summary>只修改血蓝等高频运行时值的轻量内存推进，不执行自动开红包或飞剑待办扫描。</summary>
    /// <param name="session">准确角色所有者，调用方已持账号门。</param>
    /// <param name="change">只修改血蓝等轻量字段。</param>
    /// <returns>发布后的角色引用。</returns>
    private RoleInfo ApplyVitalMemoryProgress(ClientSession session, Action<RoleInfo> change)
    {
        // 与完整提交共用所有权校验，避免切换账号后继续写入。
        if (stopping || session.Superseded || session.ActorId == 0 ||
            !accounts.TryGetValue(session.AccountId, out ClientSession? owner) || owner != session)
            throw new GameplayException("当前连接不能操作角色。");
        // 冻结期间写入会覆盖待确认的数据库结果，直接拒绝本次轻量推进。
        if (roles.IsFrozen(session))
            throw new GameplayException("数据库提交待确认，角色写入暂时关闭；请使用保存角色重试确认。");
        // 高频轻量字段直接原地推进，避免整角色深拷贝，变更由周期存档统一写回。
        return roles.MutateRuntime(session, role =>
        {
            role.Game.ExperienceGain = 0;
            change(role);
        });
    }

    /// <summary>纯击杀/拾取进度命中首杀首获时的轻量提交：只处理首获公共预留并发布候选。</summary>
    /// <param name="session">准确角色所有者，调用方已持账号门。</param>
    /// <param name="before">变更前权威角色快照。</param>
    /// <param name="candidate">已完成击杀/拾取变更和升级刷新的独立候选。</param>
    /// <returns>发布后的角色快照，数据库写回仍由周期存档统一完成。</returns>
    private async Task<RoleInfo> CommitFirstAchievementProgressAsync(ClientSession session, RoleInfo before,
        RoleInfo candidate)
    {
        // 与完整提交共用所有权校验，避免发布前连接已被顶替或停止。
        if (stopping || session.Superseded || session.ActorId == 0 ||
            !accounts.TryGetValue(session.AccountId, out ClientSession? owner) || owner != session)
            throw new GameplayException("当前连接不能操作角色。");
        // 冻结期间不能覆盖待确认的数据库结果。
        if (roles.IsFrozen(session))
            throw new GameplayException("数据库提交待确认，角色写入暂时关闭；请使用保存角色重试确认。");
        // 先确认同角色旧预留，避免新首获凭据覆盖尚未恢复的操作键。
        await PrepareFirstAchievementChangeAsync(before);
        FirstAchievementReservation reservation = await FirstAchievementReserveAsync(candidate);
        try
        {
            // 先发布角色候选并保留待保存标记，后续周期存档会写入同一条角色行。
            roles.PublishOwned(session, candidate);
        }
        catch
        {
            // 发布失败时撤销首获预留，避免公共赢家指向未发布角色。
            await FirstAchievementReleaseAsync(reservation);
            throw;
        }
        // 公共预留按已发布候选确认；发布失败只记录，不回退已发布数据。
        try { await FirstAchievementPublishAsync(reservation, candidate); }
        catch (Exception ex)
        {
            UIMessage.SendLogger($"角色 {candidate.ActorId} 首杀公共事实发布失败：{ex.GetType().Name}，{ex.Message}");
        }
        return candidate;
    }

    /// <summary>判断击杀候选是否产生需要公共预留的首杀首获变化（活动号75或77）。</summary>
    /// <param name="before">变更前权威角色。</param>
    /// <param name="after">已完成击杀变更的候选。</param>
    /// <returns>需要走公共预留流程时为真。</returns>
    private static bool NeedsFirstAchievementReservation(RoleInfo before, RoleInfo after)
    {
        FirstAchievementStateInfo previous = before.Game.FirstAchievements;
        FirstAchievementStateInfo next = after.Game.FirstAchievements;
        // 没有新增达成或领取时不需要进入公共门。
        return next.Achieved.Except(previous.Achieved)
            .Concat(next.Claimed.Except(previous.Claimed).Where(next.Winners.Contains))
            .Any(key => FirstAchievementHelper.TryKey(key, out int id, out _) && id is 75 or 77);
    }

    /// <summary>通知已发布候选的差分；发包失败只结束会话，不让调用方将已提交操作误判为回滚。</summary>
    /// <param name="session">准确角色会话；尚未入游时由入场全量恢复。</param>
    /// <param name="before">提交前的独立快照。</param>
    /// <param name="after">已保存并发布的独立快照。</param>
    /// <returns>差分通知或通知失败后的会话取消完成的任务。</returns>
    private async Task NotifyCommittedGameplayAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        if (!session.Ready)
            return;
        try { await NotifyGameplayAsync(session, before, after); }
        catch (Exception ex)
        {
            // 死亡结算延后通知也沿同一失败处理，不能因成长通知故障重新生成死亡奖励。
            UIMessage.SendLogger($"角色 {after.ActorId} 已提交，通知失败需重登：{ex.GetType().Name}。");
            session.Cancel();
        }
    }

    /// <summary>将击杀/拾取差分排入会话通知队列后立即返回，避免重差分占用账号门阻塞战斗回包。</summary>
    /// <param name="session">准确角色会话。</param>
    /// <param name="before">提交前独立快照。</param>
    /// <param name="after">已发布独立快照。</param>
    private void EnqueueCommittedGameplayNotification(ClientSession session, RoleInfo before, RoleInfo after)
    {
        // 尚未入游由入场全量恢复，不需要排队差分。
        if (!session.Ready)
            return;
        // 后台差分可能晚于后续原地修改，复制所有会原地变化的进度模块，避免与权威共享集合并发读写。
        RoleInfo snapshot = PickupBaseline(after);
        _ = session.EnqueueNotification(async () =>
        {
            try { await SendGameplayDiffAsync(session, before, snapshot); }
            catch (Exception ex)
            {
                // 后台差分失败不能回退已发布数据，断开连接让客户端重新同步。
                UIMessage.SendLogger($"角色 {after.ActorId} 后台差分失败需重登：{ex.GetType().Name}，{ex.Message}。");
                session.Cancel();
            }
        });
    }

    /// <summary>拾取命中首杀首获时把公共预留排入后台队列，避免公共门和落盘阻塞攻击回包。</summary>
    /// <param name="session">角色会话。</param>
    /// <param name="baseline">拾取前首获基线。</param>
    /// <param name="after">已原地发布的权威角色。</param>
    private void EnqueuePickupFirstAchievements(ClientSession session, RoleInfo baseline, RoleInfo after)
    {
        // 尚未入游由入场全量恢复，不需要后台预留。
        if (!session.Ready)
            return;
        // 只固定首获状态，后台公共预留不与后续原地修改共享可变集合。
        RoleInfo previous = baseline.ShallowClone();
        previous.Game = baseline.Game.ShallowClone();
        previous.Game.FirstAchievements = baseline.Game.FirstAchievements.Clone();
        RoleInfo candidate = after.ShallowClone();
        candidate.Game = after.Game.ShallowClone();
        candidate.Game.FirstAchievements = after.Game.FirstAchievements.Clone();
        _ = session.EnqueueNotification(async () =>
        {
            try
            {
                await PrepareFirstAchievementChangeAsync(previous);
                FirstAchievementReservation reservation = await FirstAchievementReserveAsync(previous, candidate);
                // 预留成功后把公共赢家合并回权威角色；失败只记录日志，不回退已发布奖励。
                if (reservation.Key.Length > 0)
                {
                    roles.MutateRuntime(session, role =>
                    {
                        foreach (string winner in candidate.Game.FirstAchievements.Winners)
                            role.Game.FirstAchievements.Winners.Add(winner);
                    });
                    await FirstAchievementPublishAsync(reservation, candidate);
                }
            }
            catch (Exception ex)
            {
                // 后台公共预留失败不能回退已发布拾取奖励，只记录供排查。
                UIMessage.SendLogger($"角色 {after.ActorId} 拾取首获公共预留失败：{ex.GetType().Name}，{ex.Message}");
            }
        });
    }

    /// <summary>仅下发生命和魔法属性变化，供高频消耗或恢复路径使用，避免全模块差分扫描。</summary>
    /// <param name="session">准确角色会话。</param>
    /// <param name="role">已发布的权威角色。</param>
    /// <returns>属性包发送完成。</returns>
    private async Task NotifyVitalAttributesAsync(ClientSession session, RoleInfo role)
    {
        await SendAsync(session, 0, 8, AttributeState(role));
        byte[] entity = EntityAttributeState(role);
        await SendAsync(session, 0, 24, entity);
        await BroadcastSceneAsync(session, 0, 24, entity);
    }

    /// <summary>非致死受击和技能消耗只同步血蓝及被移除效果，避免高频触发全模块差分。</summary>
    /// <param name="session">准确角色会话。</param>
    /// <param name="before">变更前角色引用。</param>
    /// <param name="after">已发布的角色。</param>
    /// <param name="removedEffects">原地修改时记录的已移除效果编号；为空时按前后快照比较。</param>
    /// <returns>轻量通知完成。</returns>
    private async Task NotifyCombatVitalAsync(ClientSession session, RoleInfo before, RoleInfo after,
        IReadOnlyCollection<int>? removedEffects = null)
    {
        // 未就绪会话只更新缓存，由入场快照统一同步。
        if (!session.Ready)
            return;
        try
        {
            await NotifyVitalAttributesAsync(session, after);
            // 原地推进时前后为同一权威对象，只发送调用方记录的移除效果。
            if (ReferenceEquals(before, after))
            {
                // 调用方已比较出被移除的效果，逐条补发避免客户端残留。
                if (removedEffects is not null)
                    foreach (int effectId in removedEffects)
                        await BroadcastCombatAsync(after, 2, 3, RemoveCombatEffect(EntityHandle(after), effectId));
            }
            else
            {
                // 受击可能移除护盾或控制效果，补发效果移除避免客户端残留。
                foreach (CombatEffectInfo effect in before.Combat.Effects.Values.Where(effect =>
                             !after.Combat.Effects.Values.Any(current => current.Id == effect.Id)))
                    await BroadcastCombatAsync(after, 2, 3, RemoveCombatEffect(EntityHandle(after), effect.Id));
            }
        }
        catch (Exception ex)
        {
            // 通知失败不能回退已发布数据，断开连接让客户端重新同步。
            UIMessage.SendLogger($"角色 {after.ActorId} 高频状态通知失败需重登：{ex.GetType().Name}。");
            session.Cancel();
        }
    }

    /// <summary>按会话顺序等待玩法差分通知，保证与后台击杀/拾取通知严格有序。</summary>
    /// <param name="session">当前在线角色。</param><param name="before">提交前快照。</param>
    /// <param name="after">已提交快照。</param><returns>全部通知完成。</returns>
    private Task NotifyGameplayAsync(ClientSession session, RoleInfo before, RoleInfo after) =>
        session.EnqueueNotification(() => SendGameplayDiffAsync(session, before, after));

    /// <summary>在已提交状态上按背包、装备、表现、属性、经验和任务顺序发送差分。</summary>
    /// <param name="session">当前在线角色。</param><param name="before">提交前快照。</param>
    /// <param name="after">已提交快照。</param><returns>全部差分发送完成。</returns>
    private async Task SendGameplayDiffAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        await SendStorageChangesAsync(session, before, after);
        await SendItemChangesAsync(session, before, after);
        if (PkFactHelper.Value(before) != PkFactHelper.Value(after) ||
            PkFactHelper.Color(before) != PkFactHelper.Color(after))
            await SendPkFactsAsync(session, after);
        await SendEquipmentChangesAsync(session, before, after);
        // 装备和任务门槛可撤销入口；原生全量状态同时清除客户端已经失效的系统。
        if (before.Game.OpenSystems.Except(after.Game.OpenSystems).Any())
            await SendAsync(session, 0, 68, Integers(new[] { after.Game.OpenSystems.Count }
                .Concat(after.Game.OpenSystems.Order()).ToArray()));
        // 同次激活可能开启新外观位置，先更新客户端入口资格再发送装扮状态。
        foreach (int system in after.Game.OpenSystems.Except(before.Game.OpenSystems).Order())
        {
            // 0/40会确认点击，996仍须穿齐八件后由真实C0/66保存解锁。
            if (system != 996)
                await SendAsync(session, 0, 40, Integers(system));
            await SendAsync(session, 0, 83, Integers(system));
        }
        await SendDressChangesAsync(session, before, after);
        await SendTitleChangesAsync(session, before, after);
        await SendPrivilegeChangesAsync(session, before, after);
        await SendRecycleChangesAsync(session, before, after);
        await SendSmeltChangesAsync(session, before, after);
        await SendShopChangesAsync(session, before, after);
        await SendAutoPlayChangesAsync(session, before, after);
        await SendFirstAchievementChangesAsync(session, before, after);
        await SendCountryWarChangesAsync(session, before, after);
        await SendCountryWarPassChangesAsync(session, before, after);
        await SendMailChangesAsync(session, before, after);
        // 平台本地门槛采用真实显示等级，跨过1000时即时刷新可领取资格。
        if (ExpHelper.DisplayLevel(before) < 1000 && ExpHelper.DisplayLevel(after) >= 1000)
            await SendPlatformRewardsAsync(session, after);
        // 客户端先切换job/subJob，再按复合职业解析技能全量，不能沿用旧分支图标和说明。
        await SendChangeJobChangesAsync(session, before, after);
        await SendSkillChangesAsync(session, before, after);
        await SendRebirthChangesAsync(session, before, after);
        await SendAscensionChangesAsync(session, before, after);
        await SendStrongerWelfareChangesAsync(session, before, after);
        await SendTaoistDemonChangesAsync(session, before, after);
        await SendStrongerGrowthChangesAsync(session, before, after);
        await SendEquipEnhanceChangesAsync(session, before, after);
        await SendStrongerTreasureChangesAsync(session, before, after);
        await SendRechargeChangesAsync(session, before, after);
        await SendItemUseCountChangesAsync(session, before, after);
        await SendActivityChangesAsync(session, before, after);
        await SendRedPacketActivityChangesAsync(session, before, after);
        await SendRedPacketChangesAsync(session, before, after);
        await SendFlyingSwordChangesAsync(session, before, after);
        await SendMarkSixChangesAsync(session, before, after);
        await SendStrongerActivityChangesAsync(session, before, after);
        await SendCollectionChangesAsync(session, before, after);
        await SendSponsorChangesAsync(session, before, after);
        await SendCompoundChangesAsync(session, before, after);
        await SendAstrolabeChangesAsync(session, before, after);
        await SendSwordWallChangesAsync(session, before, after);
        await SendOfficeChangesAsync(session, before, after);
        await SendBladeChangesAsync(session, before, after);
        await SendMainlandChangesAsync(session, before, after);
        if (before.Game.DragonDungeons.Day != after.Game.DragonDungeons.Day ||
            before.Game.DragonDungeons.DharmaUsed != after.Game.DragonDungeons.DharmaUsed ||
            before.Game.DragonDungeons.SoulUsed != after.Game.DragonDungeons.SoulUsed ||
            !before.Game.DragonDungeons.SoulCleared.SetEquals(after.Game.DragonDungeons.SoulCleared) ||
            !before.Game.DragonDungeons.SoulSweepUnlocked.SetEquals(after.Game.DragonDungeons.SoulSweepUnlocked))
            await SendDragonDungeonStateAsync(session, after);
        // 卸装重算可能撤销装备产生的自身Buff；复用原生移除消息，不自造客户端状态编号。
        foreach (CombatEffectInfo effect in before.Combat.Effects.Values.Where(effect =>
                     !after.Combat.Effects.Values.Any(current => current.Id == effect.Id)))
            await BroadcastCombatAsync(after, 2, 3, RemoveCombatEffect(EntityHandle(after), effect.Id));
        bool equipmentChanged = !before.Game.Items.Where(item => item.EquipSlot >= 0)
            .Select(item => (item.Uid, item.ItemId, item.EquipSlot, item.WhiteStar, item.GoldStar)).OrderBy(item => item.EquipSlot)
            .SequenceEqual(after.Game.Items.Where(item => item.EquipSlot >= 0)
                .Select(item => (item.Uid, item.ItemId, item.EquipSlot, item.WhiteStar, item.GoldStar)).OrderBy(item => item.EquipSlot));
        bool attributesChanged = !before.Game.Attributes.OrderBy(item => item.Key)
            .SequenceEqual(after.Game.Attributes.OrderBy(item => item.Key));
        if (equipmentChanged || !Appearance(before).SequenceEqual(Appearance(after)) ||
            ExpHelper.DisplayLevel(before) != ExpHelper.DisplayLevel(after) ||
            before.Game.RebirthLevel != after.Game.RebirthLevel ||
            before.Game.ExtraRebirthLevel != after.Game.ExtraRebirthLevel ||
            before.Game.SubJob != after.Game.SubJob)
        {
            // 官方升级后先单独下发等级14与真实等级171，避免全量属性解析中断导致handleLevel未执行。
            if (ExpHelper.DisplayLevel(before) != ExpHelper.DisplayLevel(after))
            {
                int level = ExpHelper.DisplayLevel(after);
                await SendAsync(session, 0, 42, PropertyUpdateState(after, 14, level));
                await SendAsync(session, 0, 42, PropertyUpdateState(after, 171, level));
            }
            byte[] properties = PropertyState(after);
            await SendAsync(session, 0, 42, properties);
            await BroadcastSceneAsync(session, 0, 42, properties);
        }
        if (attributesChanged)
        {
            await SendAsync(session, 0, 8, AttributeState(after));
            byte[] entity = EntityAttributeState(after);
            await SendAsync(session, 0, 24, entity);
            await BroadcastSceneAsync(session, 0, 24, entity);
        }
        if (!before.Game.Currencies.OrderBy(item => item.Type).Select(item => (item.Type, item.Amount))
                .SequenceEqual(after.Game.Currencies.OrderBy(item => item.Type).Select(item => (item.Type, item.Amount))))
            await SendAsync(session, 0, 41, CurrencyState(after));
        await SendExperienceChangesAsync(session, before, after);
        // 0/7已让客户端_level递增并派发postLevelChange；再发0/1让postInit兜底刷新主界面与转生按钮内的等级文本。
        if (ExpHelper.DisplayLevel(before) != ExpHelper.DisplayLevel(after))
        {
            await SendAsync(session, 0, 1, ActorState(after));
            // 转生面板只监听LevelTypeAttr事件；重发127/1让已打开的转生界面按最新状态重绘。
            await SendRebirthStateAsync(session, after);
        }
        if (!before.Game.Tasks.OrderBy(item => item.Key).Select(item => (item.Key, item.Value.Progress, item.Value.State))
                .SequenceEqual(after.Game.Tasks.OrderBy(item => item.Key)
                    .Select(item => (item.Key, item.Value.Progress, item.Value.State))) ||
            !before.Game.Claims.SetEquals(after.Game.Claims))
            await SendTasksAsync(session, after);
    }

    /// <summary>编码SubRoles的属性全量更新及尾随double power；属性编号严格使用short。</summary>
    /// <param name="role">已重算的角色。</param><returns>0/8正文。</returns>
    private static byte[] AttributeState(RoleInfo role)
    {
        using GameByteWriter writer = new();
        writer.Int(0);
        (int Type, double Value)[] attributes = Attributes(role);
        writer.Short(checked((short)attributes.Length));
        foreach ((int type, double value) in attributes)
        {
            writer.Short(checked((short)type));
            writer.Double(value);
        }
        // SubRoles.doAtt在属性项后读取power；穿脱、升级及道具效果与面板一起更新。
        writer.Double(RoleAttrHelper.GetPower(role));
        return writer.ToArray();
    }

    /// <summary>编码客户端doAttChange所读的场景实体属性。</summary>
    /// <param name="role">提交后的角色。</param><returns>0/24正文。</returns>
    private static byte[] EntityAttributeState(RoleInfo role)
    {
        using GameByteWriter writer = new();
        writer.Double(EntityHandle(role));
        (int Type, double Value)[] attributes = Attributes(role);
        writer.Short(checked((short)attributes.Length));
        foreach ((int type, double value) in attributes)
        {
            writer.Int(type);
            writer.Double(value);
        }
        return writer.ToArray();
    }

    /// <summary>编码模块updateAvatar使用的s2cPropertyList，表现来源与入场实体一致。</summary>
    /// <param name="role">提交后的角色。</param><returns>0/42 Protobuf。</returns>
    private byte[] PropertyState(RoleInfo role) => PacketHelper.Write(output =>
    {
        PacketHelper.Double(output, 1, EntityHandle(role));
        foreach ((int type, double value) in Appearance(role))
            PacketHelper.Nested(output, 2, Attribute(type, value));
    });

    /// <summary>编码单个表现属性更新，供升级时按官方拆分下发等级和真实等级。</summary>
    /// <param name="role">提交后的角色。</param><param name="type">表现属性编号。</param>
    /// <param name="value">要下发的属性值。</param>
    /// <returns>只含一个属性的0/42 Protobuf。</returns>
    private byte[] PropertyUpdateState(RoleInfo role, int type, double value) => PacketHelper.Write(output =>
    {
        PacketHelper.Double(output, 1, EntityHandle(role));
        PacketHelper.Nested(output, 2, Attribute(type, value));
    });

    /// <summary>生成装备基础外形，再以仍有效的衣柜幻化和称号覆盖同号表现字段。</summary>
    /// <param name="role">已恢复的角色。</param><returns>表现属性数组。</returns>
    private (int Type, double Value)[] Appearance(RoleInfo role)
    {
        int coat = 1010002, weapon = 0, helmet = 0;
        // ItemDescConfig：desc1的pos[0]为武器，desc3的pos[2]为衣服，slot1是头盔。
        foreach (ItemInfo item in role.Game.Items.Where(item => item.EquipSlot is 0 or 1 or 2))
        {
            if (!config.TryEntry("EquipConfig", item.ItemId, out var entry) ||
                !entry.TryGetProperty("appearanceId", out var appearance))
                continue;
            if (item.EquipSlot == 0) weapon = appearance.GetInt32();
            else if (item.EquipSlot == 2) coat = appearance.GetInt32();
            else helmet = appearance.GetInt32();
        }
        // EnProp180表示剑修境界，值来自成长155；不能与同号的剑魂成长180混淆。
        // 171(realLevel)必须走表现属性，客户端properyLimit读取的enProp只由0/4表现字段写入。
        Dictionary<int, double> result = new (int Type, double Value)[] {
            (5, role.Direction), (12, role.Sex), (14, ExpHelper.DisplayLevel(role)),
            (171, ExpHelper.DisplayLevel(role)),
            (13, 0), (17, coat), (18, weapon), (19, helmet), (20, 0), (29, role.Job), (31, PkFactHelper.Color(role)),
            (134, 0), (140, 0), (149, 0), (151, 0), (153, 0), (159, 0), (192, 0), (194, 0),
            (180, LevelGrowthHelper.Level(role, 155, 1)),
            (183, LevelGrowthHelper.Level(role, 208, 1)), (184, LevelGrowthHelper.Level(role, 208, 2)),
            (185, LevelGrowthHelper.Level(role, 208, 3)), (186, LevelGrowthHelper.Level(role, 208, 4)),
            (187, LevelGrowthHelper.Level(role, 208, 5)),
            (214, AscensionHelper.TotalLevel(role)), (215, AscensionHelper.BaseLevel(role)),
            (209, role.Game.Counters.GetValueOrDefault("mainland:choice")),
            (210, role.Combat.Stronger.CreationForm),
            (211, role.Combat.Stronger.CreationEnd > 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() +
                Math.Max(0, role.Combat.Stronger.CreationEnd - Environment.TickCount64) / 1000 : 0),
            (212, LevelGrowthHelper.Level(role, 257, 1)), (213, LevelGrowthHelper.Level(role, 257, 2)),
            (33, checked(role.Game.RebirthLevel + role.Game.ExtraRebirthLevel)),
            (46, GameplayConditionHelper.Appearance(role, 46, config)),
            (165, GameplayConditionHelper.Appearance(role, 165)), (169, role.Game.SubJob)
        }.ToDictionary(pair => pair.Type, pair => pair.Value);
        // 只取当前幻化，不将衣柜里每件激活外形同时下发给同一个实体。
        foreach ((int type, double value) in DressHelper.GetAppearance(role, config))
            result[type] = value;
        foreach ((int type, double value) in TitleHelper.GetAppearance(role, config))
            result[type] = value;
        // 准确形态和稳定截止时间参与差分，开始、到期与死亡使用同一外观布局。
        foreach ((int type, double value) in CelestialDharmakayaCombatHelper.Appearance(role, config))
            result[type] = value;
        return result.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value)).ToArray();
    }
}
