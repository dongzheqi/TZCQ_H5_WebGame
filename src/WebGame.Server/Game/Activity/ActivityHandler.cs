using System.Buffers.Binary;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>绑定活动25号系统的已恢复自定义二进制协议及角色周期状态。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>注册通用活动信息、目标领奖、灵符兑换及七日登录的独立协议入口。</summary>
    private void RegisterActivityHandlers()
    {
        RegisterBinary(25, 7, HandleActivityInfoAsync);
        RegisterBinary(25, 39, CheckFlyingSwordInvestmentAsync);
        RegisterBinary(25, 2, HandleActivityTargetRewardAsync);
        RegisterBinary(25, 121, HandleOpenServerExchangeAsync);
        RegisterBinary(25, 131, HandleFortuneSignRefreshAsync);
        RegisterBinary(25, 132, HandleFortuneSignSelectAsync);
        RegisterBinary(25, 123, HandleActivityDayRewardAsync);
        RegisterBinary(25, 124, HandleActivityFinalRewardAsync);
    }

    /// <summary>接收C25/7并发送该活动配置对应的完整状态。</summary>
    /// <param name="session">当前连接。</param><param name="body">四字节活动编号。</param>
    /// <returns>活动状态发送完成。</returns>
    private async Task HandleActivityInfoAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 4)
            throw new InvalidDataException("活动信息请求参数长度无效。");
        int id = BinaryPrimitives.ReadInt32LittleEndian(body);
        RoleInfo role = roles.Get(session);
        if (!ActivityHelper.IsOpen(role, config, id))
            throw new GameplayException("该活动尚未开放。");
        await SendActivityAsync(session, role, id);
    }

    /// <summary>分别处理各活动真实领奖布局，悬赏零号总奖不套用type7参数。</summary>
    /// <param name="session">当前连接。</param><param name="body">C25/2按活动类型编码的正文。</param>
    /// <returns>奖励保存并同步完成。</returns>
    private async Task HandleActivityTargetRewardAsync(ClientSession session, byte[] body)
    {
        if (body.Length < 6)
            throw new InvalidDataException("活动目标领奖参数长度无效。");
        int id = BinaryPrimitives.ReadInt32LittleEndian(body);
        // type5、73与889各自验证真实布局，不能套用type7的十二字节领奖参数。
        if (RedPacketActivityHelper.IsSupported(id))
        {
            await HandleRedPacketActivityRewardAsync(session, body);
            return;
        }
        if (id == 888)
        {
            if (body.Length != 6)
                throw new InvalidDataException("财神日签抽奖正文长度无效。");
            if (!ActivityHelper.IsOpen(roles.Get(session), config, 888))
                throw new GameplayException("财神日签尚未开放。");
            short drawType = BinaryPrimitives.ReadInt16LittleEndian(body.AsSpan(4));
            RoleInfo drawn = await CommitGameplayAsync(session,
                candidate => FortuneSignHelper.Draw(candidate, config, drawType));
            FortuneSignStateInfo state = drawn.Game.FortuneSign;
            int[] resultIndexes = drawType == 0 ? state.LiteralResultIndexes.ToArray() :
                state.PracticalResultIndexes.ToArray();
            int resultRound = drawType == 0 ? state.LiteralResultRound : state.PracticalResultRound;
            if (resultRound != state.Round || resultIndexes.Length == 0)
                throw new InvalidDataException("财神日签已保存开奖缺少通知恢复数据。");
            using GameByteWriter drawResult = new();
            drawResult.Int(888);
            drawResult.Int(resultIndexes.Length);
            foreach (int resultIndex in resultIndexes)
                drawResult.Int(resultIndex);
            await SendAsync(session, 25, 133, drawResult.ToArray());
            await SendActivityAsync(session, drawn, 888);
            return;
        }
        // 付费档只接受准确购买检查和抵扣提交，普通活动领奖不能绕过付款。
        if (id == 18)
            throw new GameplayException("请通过礼包购买按钮完成黄金抵扣。");
        if (DailyGiftPurchaseHelper.IsSupported(id))
        {
            if (body.Length != 6)
                throw new InvalidDataException("每日必买领奖正文长度无效。");
            short giftIndex = BinaryPrimitives.ReadInt16LittleEndian(body.AsSpan(4));
            RoleInfo gift = await CommitGameplayAsync(session, candidate =>
                DailyGiftPurchaseHelper.Claim(candidate, config, id, giftIndex));
            // type65继承空update，回执只带成功位和活动号，完整每日状态随后同步。
            using GameByteWriter giftResult = new();
            giftResult.Byte(1);
            giftResult.Int(id);
            await SendAsync(session, 25, 2, giftResult.ToArray());
            await SendActivityAsync(session, gift, id);
            return;
        }
        if (id == 578)
        {
            if (body.Length != 8)
                throw new InvalidDataException("飞剑投资领奖正文长度无效。");
            RoleInfo investment = await CommitGameplayAsync(session, candidate =>
                FlyingSwordCommerceHelper.ClaimInvestment(candidate, config,
                    BinaryPrimitives.ReadInt16LittleEndian(body.AsSpan(4)),
                    BinaryPrimitives.ReadInt16LittleEndian(body.AsSpan(6))));
            // type8继承空update；成功回执只带bool和活动号，完整状态通过25/7同步。
            using GameByteWriter response = new();
            response.Byte(1);
            response.Int(578);
            await SendAsync(session, 25, 2, response.ToArray());
            await SendActivityAsync(session, investment, 578);
            return;
        }
        if (id is 74 or 75 or 76 or 77)
        {
            await ClaimFirstAchievementAsync(session, body);
            return;
        }
        short index = BinaryPrimitives.ReadInt16LittleEndian(body.AsSpan(4));
        if (id == 67)
        {
            if (body.Length != 6)
                throw new InvalidDataException("首领悬赏领奖正文长度无效。");
            await CommitGameplayAsync(session, candidate =>
                OpenServerBenefitsHelper.ClaimBounty(candidate, config, index));
            using GameByteWriter bountyResult = new();
            bountyResult.Byte(1);
            bountyResult.Int(id);
            bountyResult.Short(index);
            await SendAsync(session, 25, 2, bountyResult.ToArray());
            return;
        }
        // 54只有int活动+short格子，43额外short数量，不能按type7补不存在的参数。
        if (id is 42 or 43)
        {
            if (body.Length != 6) throw new InvalidDataException("金猪抽取正文长度无效。");
            await DrawGoldenPigAsync(session, id, index);
            return;
        }
        if (id == 50)
        {
            if (body.Length != 8) throw new InvalidDataException("龙宫兑换正文长度无效。");
            await ExchangeDragonTreasureAsync(session, index, BinaryPrimitives.ReadInt16LittleEndian(body.AsSpan(6)));
            return;
        }
        if (index <= 0 || id == 66 && body.Length != 6 ||
            id != 66 && (body.Length != 12 ||
                BinaryPrimitives.ReadInt16LittleEndian(body.AsSpan(6)) != 0 ||
                BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(8)) != 1))
            throw new GameplayException("该活动奖励分支或领取次数无效。");
        if (id is 47 or 1312)
        {
            await ClaimDragonTreasureTargetAsync(session, id, index);
            return;
        }
        await CommitGameplayAsync(session, role =>
        {
            if (id == 66)
                ActivityHelper.ClaimOnline(role, config, index);
            else
                ActivityHelper.ClaimTarget(role, config, id, index);
        });
        // ActivityBCC.doAwardChange先读成功boolean、活动ID，再由数据对象读short index。
        using GameByteWriter result = new();
        result.Byte(1);
        result.Int(id);
        result.Short(index);
        await SendAsync(session, 25, 2, result.ToArray());
    }

    /// <summary>处理C25/131轮次刷新请求，只有当前十五项全部领取后才推进。</summary>
    /// <param name="session">当前连接。</param><param name="body">四字节活动编号。</param>
    /// <returns>轮次确认和最新活动状态发送完成。</returns>
    private async Task HandleFortuneSignRefreshAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 4 || BinaryPrimitives.ReadInt32LittleEndian(body) != 888)
            throw new InvalidDataException("财神日签刷新参数无效。");
        RoleInfo role = roles.Get(session);
        if (!ActivityHelper.IsOpen(role, config, 888))
            throw new GameplayException("财神日签尚未开放。");
        role = await CommitGameplayAsync(session, candidate => FortuneSignHelper.RefreshRound(candidate, config));
        using GameByteWriter result = new();
        result.Int(role.Game.FortuneSign.Round);
        await SendAsync(session, 25, 131, result.ToArray());
        await SendActivityAsync(session, role, 888);
    }

    /// <summary>处理C25/132大奖选择，采用当前轮配置的实际大奖候选数量校验。</summary>
    /// <param name="session">当前连接。</param><param name="body">活动编号与一基大奖选择。</param>
    /// <returns>选择回执和完整财神日签状态发送完成。</returns>
    private async Task HandleFortuneSignSelectAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 8 || BinaryPrimitives.ReadInt32LittleEndian(body) != 888)
            throw new InvalidDataException("财神日签大奖选择参数无效。");
        int selected = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
        RoleInfo role = roles.Get(session);
        if (!ActivityHelper.IsOpen(role, config, 888))
            throw new GameplayException("财神日签尚未开放。");
        role = await CommitGameplayAsync(session, candidate =>
            FortuneSignHelper.SelectBigAward(candidate, config, selected));
        using GameByteWriter result = new();
        result.Int(888);
        result.Int(role.Game.FortuneSign.SelectedBigAward);
        await SendAsync(session, 25, 132, result.ToArray());
        await SendActivityAsync(session, role, 888);
    }

    /// <summary>处理type60三个int兑换参数，成功后由既有背包和货币变化刷新客户端。</summary>
    /// <param name="session">当前连接。</param><param name="body">活动号、套装号及单件编号；零号单件表示整套。</param>
    /// <returns>装备消费和奖励原子保存完成；客户端没有S25/121回调。</returns>
    private async Task HandleOpenServerExchangeAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 12)
            throw new InvalidDataException("灵符兑换正文长度无效。");
        int id = BinaryPrimitives.ReadInt32LittleEndian(body);
        int index = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
        int itemId = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(8));
        await CommitGameplayAsync(session, candidate =>
            OpenServerBenefitsHelper.Exchange(candidate, config, id, index, itemId));
    }

    /// <summary>处理七日登录C25/123的活动编号和开放天档。</summary>
    /// <param name="session">当前连接。</param><param name="body">两个int组成的八字节正文。</param>
    /// <returns>奖励、随机数字及记录原子保存。</returns>
    private async Task HandleActivityDayRewardAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 8)
            throw new InvalidDataException("七日登录领奖参数长度无效。");
        int id = BinaryPrimitives.ReadInt32LittleEndian(body);
        int day = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
        if (id != 73)
            throw new GameplayException("七日登录活动编号无效。");
        await CommitGameplayAsync(session, candidate =>
            ActivityHelper.ClaimSevenDay(candidate, config, day));
    }

    /// <summary>处理C25/124第八天最终灵符大奖。</summary>
    /// <param name="session">当前连接。</param><param name="body">四字节活动号。</param>
    /// <returns>大奖事实和货币保存完成。</returns>
    private async Task HandleActivityFinalRewardAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 4 || BinaryPrimitives.ReadInt32LittleEndian(body) != 73)
            throw new InvalidDataException("七日登录最终领奖参数无效。");
        RoleInfo role = await CommitGameplayAsync(session, candidate =>
            ActivityHelper.ClaimSevenDayFinal(candidate, config));
        await SendActivityAsync(session, role, 73);
    }

    /// <summary>发送活动列表，仅包含首批已实现且满足系统开启条件的功能。</summary>
    /// <param name="session">当前连接。</param><param name="role">权威角色状态。</param>
    /// <returns>S25/1与每条S25/7完整初始化。</returns>
    private async Task SendActivitiesAsync(ClientSession session, RoleInfo role)
    {
        int[] ids = ActivityHelper.SupportedIds.Where(id => ActivityHelper.IsOpen(role, config, id)).ToArray();
        using GameByteWriter list = new();
        list.Int(ids.Length);
        foreach (int id in ids) list.Int(id);
        await SendAsync(session, 25, 1, list.ToArray());
        foreach (int id in ids)
            await SendActivityAsync(session, role, id);
        await SendPendingRedPacketPowerDrawAsync(session, role);
    }

    /// <summary>活动状态恢复后重放已保存的同一抽奖结果，不重新随机或发放奖励。</summary>
    /// <param name="session">准确在线会话。</param><param name="role">已保存的角色状态。</param>
    /// <returns>必要的原生战力抽奖结果包发送完成。</returns>
    private Task SendPendingRedPacketPowerDrawAsync(ClientSession session, RoleInfo role)
    {
        RedPacketActivityStateInfo state = role.Game.RedPacketActivities;
        return state.PendingDrawIndex > 0 && RedPacketActivityHelper.IsOpen(role, config, 1907)
            ? SendAsync(session, 25, 142, Integers(1907, state.DrawTurn, state.PendingDrawIndex))
            : Task.CompletedTask;
    }

    /// <summary>在角色提交前后有活动变化时通知面板，在线秒钟不通过此路径逐秒发包。</summary>
    /// <param name="session">当前会话。</param><param name="before">旧角色状态。</param>
    /// <param name="after">新角色状态。</param><returns>必要的活动差分。</returns>
    private async Task SendActivityChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        ActivityStateInfo a = before.Game.Activities, b = after.Game.Activities;
        int[] beforeIds = ActivityHelper.SupportedIds.Where(id => ActivityHelper.IsOpen(before, config, id)).ToArray();
        int[] afterIds = ActivityHelper.SupportedIds.Where(id => ActivityHelper.IsOpen(after, config, id)).ToArray();
        if (afterIds.Contains(67))
            foreach (JsonElement rule in OpenServerBenefitsHelper.BountyRules(config))
            {
                int index = rule.GetProperty("index").GetInt32();
                string key = ActivityHelper.Key(67, index);
                int count = b.Progress.GetValueOrDefault(key);
                // 仅在角色保存确认后提示新增击杀，不在重登初始化时伪造进度消息。
                if (count > a.Progress.GetValueOrDefault(key))
                    await SendAsync(session, 25, 127, Integers(67, index, count));
            }
        if (!beforeIds.SequenceEqual(afterIds))
        {
            await SendActivitiesAsync(session, after);
            return;
        }
        // 复用已计算的开放活动集合，避免逐个活动再次查配置。
        HashSet<int> afterOpen = afterIds.ToHashSet();
        foreach (int id in ActivityHelper.SupportedIds.Where(id => !StrongerActivityHelper.Ids.Contains(id) &&
            !FirstAchievementHelper.Ids.Contains(id) &&
            !RedPacketActivityHelper.IsSupported(id) &&
            (afterOpen.Contains(id) || id == 73 && b.SevenDayOpened && !b.SevenDayFinalClaimed)))
        {
            bool changed;
            if (id == 73)
                changed = a.SevenDayOpened != b.SevenDayOpened ||
                    a.SevenDayUnlocked != b.SevenDayUnlocked ||
                    a.SevenDayFinalClaimed != b.SevenDayFinalClaimed ||
                    !a.SevenDayOnline.SequenceEqual(b.SevenDayOnline) ||
                    !a.SevenDayDigits.SequenceEqual(b.SevenDayDigits);
            else if (id == 888)
            {
                FortuneSignStateInfo beforeSign = before.Game.FortuneSign;
                FortuneSignStateInfo afterSign = after.Game.FortuneSign;
                changed = RechargeHelper.DayGoldShoppingAmount(before) != RechargeHelper.DayGoldShoppingAmount(after) ||
                    beforeSign.Round != afterSign.Round ||
                    beforeSign.SelectedBigAward != afterSign.SelectedBigAward ||
                    beforeSign.TodayLiteralUsed != afterSign.TodayLiteralUsed ||
                    beforeSign.TodayPracticalUsed != afterSign.TodayPracticalUsed ||
                    !beforeSign.AwardIndexes.SequenceEqual(afterSign.AwardIndexes);
            }
            else
            {
                string prefix = id + ":";
                changed = id == 66 && a.OnlineSeconds != b.OnlineSeconds ||
                    !a.Progress.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                        .OrderBy(pair => pair.Key).SequenceEqual(
                            b.Progress.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                                .OrderBy(pair => pair.Key)) ||
                    !a.Claimed.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order()
                        .SequenceEqual(b.Claimed.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order());
            }
            // 击杀只刷新对应目标，不把无变化的七日面板也重复推送并重触发动画。
            if (changed)
                await SendActivityAsync(session, after, id);
        }
    }

    /// <summary>编码单条S25/7，字段顺序及不同type正文依客户端解码器固定。</summary>
    /// <param name="session">目标连接。</param><param name="role">活动状态。</param>
    /// <param name="id">首批活动编号。</param><returns>单条活动状态。</returns>
    private async Task SendActivityAsync(ClientSession session, RoleInfo role, int id)
    {
        (int start, int end) = ActivityHelper.Times(role, config, id);
        using GameByteWriter data = new();
        short activityType;
        if (RedPacketActivityHelper.IsSupported(id))
            activityType = RedPacketActivityHelper.WriteState(role, config, id, data);
        else if (id == 18)
        {
            activityType = 2;
            MaterialGiftPurchaseHelper.WriteState(role, config, data);
        }
        else if (id == 578)
        {
            activityType = 8;
            FlyingSwordCommerceHelper.WriteInvestment(role, config, data);
        }
        else if (DailyGiftPurchaseHelper.IsSupported(id))
        {
            activityType = 65;
            DailyGiftPurchaseHelper.WriteState(role, config, id, data);
        }
        else if (id == 888)
        {
            activityType = 888;
            FortuneSignHelper.WriteState(role, config, data);
        }
        else if (FirstAchievementHelper.Ids.Contains(id))
        {
            activityType = 33;
            FirstAchievementHelper.WriteState(role, id, data);
        }
        else if (StrongerActivityHelper.Ids.Contains(id))
            activityType = StrongerActivityHelper.WriteState(role, config, id, data);
        else if (id == 67)
        {
            activityType = 59;
            OpenServerBenefitsHelper.WriteBounty(role, config, data);
        }
        else if (id is >= 68 and <= 72)
        {
            // type60客户端继承空init，状态直接从主背包读取，正文确认为零长度。
            activityType = 60;
        }
        else if (id is 62 or 63 or 64 or 65 or 1221)
        {
            activityType = 7;
            JsonElement entries = config.Entry("ActivityType7Config", id);
            var ordered = entries.EnumerateObject().Select(pair => pair.Value)
                .OrderBy(item => item.GetProperty("index").GetInt32()).ToArray();
            data.Int(0);
            data.Int(ordered.Length);
            foreach (JsonElement item in ordered)
            {
                int index = item.GetProperty("index").GetInt32();
                int target = item.GetProperty("target").GetInt32();
                int progress = Math.Min(target, role.Game.Activities.Progress.GetValueOrDefault(
                    ActivityHelper.Key(id, index)));
                bool claimed = role.Game.Activities.Claimed.Contains(ActivityHelper.Key(id, index));
                data.Int(index);
                data.Int(progress);
                data.Int(claimed ? 1 : 0);
                data.Int(-1); // 实录2643/2644：本批没有循环领取上限，totNum使用-1。
                data.Int(progress >= target ? 1 : 0);
            }
            data.Int(0);
            data.Int(0);
        }
        else if (id == 66)
        {
            activityType = 58;
            JsonElement entries = config.Table("ActivityType58Config").GetProperty("66");
            var ordered = entries.EnumerateObject().Select(pair => pair.Value)
                .OrderBy(item => item.GetProperty("index").GetInt32()).ToArray();
            data.Int(role.Game.Activities.OnlineSeconds);
            data.Int(ordered.Length);
            foreach (JsonElement item in ordered)
            {
                int index = item.GetProperty("index").GetInt32();
                data.Int(index);
                data.Int(role.Game.Activities.Claimed.Contains(ActivityHelper.Key(66, index)) ? 1 : 0);
            }
        }
        else if (id == 73)
        {
            activityType = 62;
            ActivityStateInfo state = role.Game.Activities;
            data.Int(state.SevenDayFinalClaimed ? 1 : 0);
            data.Int(state.SevenDayUnlocked ? 1 : 0); // isAllReceive使客户端跳过天档及在线时长限制。
            data.Int(7);
            for (int index = 0; index < 7; index++)
            {
                data.Int(index + 1);
                data.Int(state.SevenDayOnline[index]);
                data.Int(state.SevenDayDigits[index]);
            }
        }
        else
            throw new InvalidDataException("活动缺少明确的状态编码分支。");
        byte[] payload = data.ToArray();
        using GameByteWriter packet = new();
        packet.Int(id);
        packet.Int(start);
        // 已参与角色在原七日时间窗结束后保留兑奖入口，避免第八天大奖从客户端消失。
        if (id == 73 && role.Game.Activities.SevenDayOpened && !role.Game.Activities.SevenDayFinalClaimed &&
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= end)
            end = Math.Max(end, checked(start + 999 * 86400));
        packet.Int(end);
        packet.Int(1);
        packet.Short(activityType);
        packet.Int(payload.Length);
        byte[] header = packet.ToArray();
        byte[] body = new byte[header.Length + payload.Length];
        header.CopyTo(body, 0);
        payload.CopyTo(body, header.Length);
        await SendAsync(session, 25, 7, body);
    }

    /// <summary>玩家秒时钟在账号门内调用，仅改缓存待周期保存，跨过领奖阈值才通知。</summary>
    /// <param name="session">准确角色所有者。</param><returns>缓存推进及必要阈值通知。</returns>
    private async Task AdvanceActivityOnlineAsync(ClientSession session)
    {
        HashSet<int> changed = [];
        // 在线秒只是运行时字段，原地推进并自增版本，避免每秒两次整角色克隆。
        RoleInfo after = roles.MutateRuntime(session, role =>
        {
            ActivityStateInfo state = role.Game.Activities;
            int oldOnline = state.OnlineSeconds;
            int[] oldDays = [.. state.SevenDayOnline];
            bool opened = state.SevenDayOpened;
            bool unlocked = state.SevenDayUnlocked;
            ActivityHelper.AdvanceOnline(role, config);
            if (ActivityHelper.IsOpen(role, config, 66) &&
                config.Table("ActivityType58Config").GetProperty("66").EnumerateObject().Any(entry =>
                {
                    int threshold = entry.Value.GetProperty("onlineTime").GetInt32();
                    return oldOnline < threshold && state.OnlineSeconds >= threshold;
                }))
                changed.Add(66);
            int required = config.Table("ActivityType62_2Config").GetProperty("73")
                .GetProperty("onlineTime").GetInt32();
            if (opened != state.SevenDayOpened || unlocked != state.SevenDayUnlocked ||
                Enumerable.Range(0, 7).Any(index =>
                oldDays[index] < required && state.SevenDayOnline[index] >= required))
                changed.Add(73);
        });
        // 不在角色状态锁内发送网络，也不为在线计数每秒提交数据库。
        foreach (int id in changed)
            await SendActivityAsync(session, after, id);
    }
}
