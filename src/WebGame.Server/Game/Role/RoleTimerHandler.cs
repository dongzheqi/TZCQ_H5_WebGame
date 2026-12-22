namespace WebGame.Server;

/// <summary>管理在线玩家实例的100ms时钟，按回调次数调度移动、泡点和恢复。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>入场完成后创建当前玩家独立的100ms时钟；切图不重建，断线后由连接退出链等待释放。</summary>
    /// <param name="session">已完成入场且由调用方持有账号门的准确会话。</param>
    private void StartRoleTimer(ClientSession session)
    {
        if (stopping || session.InputStop.IsCancellationRequested || session.Superseded)
            return;
        if (session.RoleTimer is not null)
            throw new InvalidOperationException("当前玩家的时钟已经启动。");
        session.RoleTimerTicks = 0;
        // 时钟和任务由在线实例持有；每个玩家独立等待，不串行等待其他玩家的数据库操作。
        PeriodicTimer timer = new(TimeSpan.FromMilliseconds(100));
        session.RoleTimer = timer;
        session.RoleTimerTask = RunRoleTimerAsync(session, timer);
    }

    /// <summary>串行执行玩家100ms回调；忙时只等待本次回调，异常让周期业务退避50次回调。</summary>
    /// <param name="session">拥有时钟的在线玩家会话，取消连接同时取消时钟等待。</param>
    /// <param name="timer">仅由本循环消费并最终释放的玩家100ms时钟。</param>
    /// <returns>连接取消或归属交接后，在途回调结束且时钟释放时完成的任务。</returns>
    private async Task RunRoleTimerAsync(ClientSession session, PeriodicTimer timer)
    {
        using (timer)
        {
            int retryTicks = 0;
            try
            {
                while (await timer.WaitForNextTickAsync(session.InputStop.Token))
                {
                    if (stopping || session.InputStop.IsCancellationRequested)
                        break;
                    // 持续伤害可能涉及两个账号；在单账号门外按战斗统一锁序推进。
                    if (retryTicks == 0)
                    {
                        try
                        {
                            await AdvanceSkillExecutionsAsync(session);
                            await AdvanceRoleCombatEffectsAsync(session);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException ||
                            !session.InputStop.IsCancellationRequested)
                        {
                            // 单次效果结算失败沿用实例退避，不终止移动、泡点和后续恢复的永久时钟。
                            retryTicks = 50;
                            UIMessage.SendLogger($"角色 {session.ActorId} 战斗效果暂缓50次回调：{ex.GetType().Name}，{ex.Message}");
                        }
                    }
                    SemaphoreSlim gate = AccountGate(session.AccountId);
                    // 机器人攻击可能同时取得双方账号门，必须在本时钟单账号门之外决策。
                    if (session.IsOfflineRobot && retryTicks == 0)
                    {
                        try { await TickOfflineHangupAsync(session, Environment.TickCount64); }
                        catch (OperationCanceledException) when (session.InputStop.IsCancellationRequested) { break; }
                        catch (Exception ex)
                        {
                            retryTicks = 50;
                            UIMessage.SendLogger($"离线角色 {session.ActorId} 行为暂缓50次回调：{ex.GetType().Name}");
                        }
                    }
                    long startedAt = Environment.TickCount64;
                    // 每个玩家始终只有一个回调等待账号门，不堆积并发玩法任务。
                    await gate.WaitAsync(session.InputStop.Token);
                    try
                    {
                        if (stopping || session.InputStop.IsCancellationRequested || session.Superseded ||
                            !accounts.TryGetValue(session.AccountId, out ClientSession? owner) ||
                            !ReferenceEquals(owner, session))
                            break;
                        if (!session.Ready)
                            continue;
                        bool frozen = roles.IsFrozen(session);
                        // 存档未知时暂停玩法，由统一存档循环负责锁定确认。
                        if (!frozen)
                            AdvanceMovement(session);
                        if (retryTicks > 0)
                        {
                            retryTicks--;
                            continue;
                        }
                        session.RoleTimerTicks++;
                        if (!frozen)
                            await AdvanceRoleTimerAsync(session);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException ||
                        !session.InputStop.IsCancellationRequested)
                    {
                        retryTicks = 50;
                        UIMessage.SendLogger($"角色 {session.ActorId} 周期业务暂缓50次回调：{ex.GetType().Name}，{ex.Message}");
                    }
                    finally { gate.Release(); }
                    if (Environment.TickCount64 - startedAt >= 100)
                    {
                        // 长回调期间只会合并一个待处理tick，在账号门外丢弃它，不立即补发泡点。
                        await timer.WaitForNextTickAsync(session.InputStop.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (session.InputStop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // 等待或调度本身失败也必须观察，关闭连接后由统一退出链回收玩家与时钟。
                UIMessage.SendLogger($"角色 {session.ActorId} 时钟结束：{ex.GetType().Name}，{ex.Message}");
                session.Cancel();
            }
            finally
            {
                // 不在自身任务内等待自身；退出任务先让本回调返回，再由统一出口等待和保存。
                if (session.IsOfflineRobot)
                    _ = EndOfflineRobotAfterTimerAsync(session);
            }
        }
    }

    /// <summary>观察机器人时钟终止后的清理，故障保留待保存状态并写诊断。</summary>
    /// <param name="session">已经取消的机器人会话。</param>
    /// <returns>准确会话完成统一退出的任务。</returns>
    private async Task EndOfflineRobotAfterTimerAsync(ClientSession session)
    {
        await Task.Yield();
        try { await EndSessionAsync(session, registerOffline: false); }
        catch (Exception ex)
        {
            UIMessage.SendLogger($"离线机器人 {session.ActorId} 退出失败：{ex.GetType().Name}");
        }
    }

    /// <summary>按玩家自己的100ms回调次数取模，每10次泡点、每600次恢复血蓝。</summary>
    /// <param name="session">已入场、未冻结且由自身时钟持有账号门的准确会话。</param>
    /// <returns>本次到期的角色周期功能完成的任务。</returns>
    private async Task AdvanceRoleTimerAsync(ClientSession session)
    {
        // 通用Buff只借用所属角色时钟到期；能力查询还会即时检查期限，繁忙时也不会继续授权。
        await RefreshRoleBuffsAsync(session);
        await TickStrongerCombatAsync(session, Environment.TickCount64);
        await AdvanceDragonDungeonAsync(session);
        await AdvanceStrongerTreasureAsync(session);
        await AdvanceAscensionRoadAsync(session);
        await AdvanceMainlandTrialAsync(session);
        // 采样只读当前生命，不复制整份角色。
        SampleThanosHealth(session, roles.Peek(session), Environment.TickCount64);
        if (stopping || session.InputStop.IsCancellationRequested || !session.Ready)
            return;
        if (session.RoleTimerTicks % 10 == 0)
            await PickFullScreenBuffDropsAsync(session);
        if (stopping || session.InputStop.IsCancellationRequested || !session.Ready)
            return;
        // 只计算实际取得账号门的有效回调；繁忙或长事务期间不补发积压次数。
        if (session.RoleTimerTicks % 600 == 0)
        {
            await RecoverRoleVitalsAsync(session);
            // 背包不足的历史排行奖励每分钟重试，避免在每次物品差分内重入结算门。
            await SettleDragonTreasureRanksAsync(session);
        }
        // 回血通知失败可能已经关闭连接，不能继续提交该玩家本秒的泡点。
        if (session.RoleTimerTicks % 10 == 0 && !stopping && !session.InputStop.IsCancellationRequested)
        {
            // 复用玩家秒回调补分新阶段阵营，不建立国战全服轮询时钟。
            await RefreshCountryWarRoleAsync(session);
            // 自动偏好保留在JSON；特权到期仅关闭客户端有效模式，不产生服务端自动消费。
            // 偏好比较只读当前角色，避免每秒复制整份角色。
            RoleInfo automationRole = roles.Peek(session);
            if (session.AutoRecycleSent != EffectiveAutoRecycle(automationRole))
            {
                int enabled = EffectiveAutoRecycle(automationRole);
                await SendAsync(session, 3, 10, Integers(enabled));
                session.AutoRecycleSent = enabled;
            }
            if (session.AutoSmeltSent != EffectiveAutoSmelt(automationRole))
                await SendDragonClientSettingStateAsync(session, automationRole);
            await AdvanceFlyingSwordTimerAsync(session);
            await RefreshActivityCalendarAsync(session);
            if (session.ItemUseCountDaySent != ItemUseCountHelper.CurrentDay())
            {
                // 客户端会先按本地次数拦截请求，跨日需主动刷新；不增加全服玩法时钟。
                RoleInfo role = roles.Peek(session);
                await SendRechargeStateAsync(session, role);
                await SendSwordWallCardsAsync(session, role);
                await SendBladeDailyStateAsync(session, role);
                await SendItemUseCountsAsync(session, role);
            }
            await AdvanceExperienceAsync(session);
            // 离线战斗沿普通经验规则推进，但不制造真人在线时长及登录活动收益。
            if (!session.IsOfflineRobot)
            {
                await AdvanceActivityOnlineAsync(session);
                await AdvanceRedPacketActivityOnlineAsync(session);
            }
        }
    }

    /// <summary>在所属玩家100ms回调中清理Buff和限时装扮，统一同步属性及外观。</summary>
    /// <param name="session">已持账号门且未冻结的准确连接。</param>
    /// <returns>必要的缓存刷新及面板同步完成的任务。</returns>
    private async Task RefreshRoleBuffsAsync(ClientSession session)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // 先用只读引用判断是否有到期记录，没有到期就不复制整份角色，避免每100ms一次深拷贝。
        RoleInfo snapshot = roles.Peek(session);
        if (snapshot.Game.Buffs.Count == 0 &&
            !snapshot.Game.Dress.Activated.Values.Any(value => value.ExpiresAt > 0 && value.ExpiresAt <= now) &&
            !snapshot.Game.Titles.Activated.Values.Any(value => value.ExpiresAt > 0 && value.ExpiresAt <= now))
            return;
        // 只有确实存在到期候选时才取独立快照作为差分基线。
        RoleInfo before = roles.Get(session);
        RoleInfo candidate = before.Clone();
        bool expired = DressHelper.Prune(candidate);
        expired |= TitleHelper.Prune(candidate);
        expired |= BuffHelper.Prune(candidate);
        if (!expired)
            return;
        // 到期属于时钟事实，不因一次存档故障延长；更新缓存留给统一周期存档。
        RoleInfo after = roles.Update(session, role =>
        {
            BuffHelper.Prune(role);
            DressHelper.Prune(role);
            TitleHelper.Prune(role);
            RoleAttrHelper.Recalculate(role, config);
        });
        await NotifyGameplayAsync(session, before, after);
    }

    /// <summary>由当前玩家秒事件刷新个人开服日、活动及飞升日快照，不依靠重登或新增全服玩法时钟。</summary>
    /// <param name="session">持账号门且未冻结的准确在线会话。</param>
    /// <returns>跨日系统和活动状态同步完成的任务；日历不变时不修改缓存或发送。</returns>
    private async Task RefreshActivityCalendarAsync(ClientSession session)
    {
        // 个人开服日只读判断，未跨日时直接返回，不复制整份角色。
        int day = roles.Peek(session).PersonalOpenDay;
        if (session.ServerOpenDaySent == day)
            return;
        RoleInfo before = roles.Get(session);
        RoleInfo after = roles.Update(session, role =>
        {
            // 先固定昨日最高进度，避免今天首通被误当成昨日扫荡资格。
            AscensionRoadHelper.RefreshDay(role);
            GameplayEventHelper.Refresh(role, config);
        });
        // 客户端先收到日历再刷新入口，避免新天档仍按昨日资格判定。
        await SendAsync(session, 0, 23, ServerOpenState(after, day));
        await SendActivitiesAsync(session, after);
        await SendRedPacketActivityLoginDaysAsync(session, after);
        await SendRedPacketStateAsync(session, after);
        // 商城限购和黄金报价使用同一业务日，跨日主动清除客户端昨日计数。
        await SendShopStateAsync(session, after);
        // 周期领取次数由UTC+8业务日推导，跨日发送零次数以清除客户端上一周期记录。
        await SendPlatformRewardsAsync(session, after);
        // 天命每日额度按UTC+8日读取；1008仅控制百连资格，不控制面板日状态刷新。
        await SendStrongerWelfareStateAsync(session, after);
        await SendAscensionStateAsync(session, after);
        if (after.Game.OpenSystems.Contains(710))
            await SendTaoistDemonStateAsync(session, after);
        if (before.Game.OpenSystems.Except(after.Game.OpenSystems).Any())
            await SendAsync(session, 0, 68, Integers(new[] { after.Game.OpenSystems.Count }
                .Concat(after.Game.OpenSystems.Order()).ToArray()));
        foreach (int system in after.Game.OpenSystems.Except(before.Game.OpenSystems).Order())
        {
            // 996只开放资格，不能用确认点击包替代八件套手动解锁。
            if (system != 996)
                await SendAsync(session, 0, 40, Integers(system));
            await SendAsync(session, 0, 83, Integers(system));
        }
        session.ServerOpenDaySent = day;
    }

    /// <summary>每600次有效100ms回调恢复最大血量及魔法的百分之三十，不补离线收益或复活死者。</summary>
    /// <param name="session">持有账号门的在线角色会话。</param>
    /// <returns>内存恢复和属性同步完成的任务；无可恢复数值时不产生变更。</returns>
    private async Task RecoverRoleVitalsAsync(ClientSession session)
    {
        // 调用前已经推进计数，内存发布失败也不会在下一回调重复恢复。
        RoleInfo role = roles.Peek(session);
        if (role.Hp <= 0 || MainlandTrialIsActive(session))
            return;
        // 按最大生命和最大魔法恢复三成，低血量时也保持稳定回复量；协议整数上限乘30仍小于long上限。
        long hp = Math.Min(role.HpMax, role.Hp + role.HpMax * 30 / 100);
        long mp = Math.Min(role.MpMax, role.Mp + role.MpMax * 30 / 100);
        if (hp == role.Hp && mp == role.Mp)
            return;
        // 恢复只原地推进内存并立即同步属性，由周期存档写回，避免整角色克隆。
        RoleInfo after = roles.MutateRuntime(session, candidate =>
        {
            candidate.Game.ExperienceGain = 0;
            candidate.Hp = hp;
            candidate.Mp = mp;
            candidate.Game.Attributes[0] = candidate.Hp;
            candidate.Game.Attributes[1] = candidate.Mp;
        });
        await NotifyVitalAttributesAsync(session, after);
    }
}
