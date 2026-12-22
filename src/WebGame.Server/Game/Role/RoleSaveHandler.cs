namespace WebGame.Server;

/// <summary>统一周期写回角色、公共状态与离线池缓存；玩法交互只更新内存，不触发数据库写入。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>锁定确认账号的不明提交并重载；准确在线角色断开后由客户端重新初始化。</summary>
    /// <param name="accountId">调用方已持有串行门的账号主键。</param>
    private void ConfirmAccountSaves(int accountId)
    {
        foreach (RoleInfo uncertain in roles.Uncertain(accountId))
        {
            RoleInfo confirmed = repository.ConfirmSave(uncertain);
            RoleAttrHelper.Recalculate(confirmed, config);
            // 先按权威角色行确认公共预留；公共缓存只更新内存，由周期时钟统一写回。
            ResolveFirstAchievementRole(confirmed);
            ResolveMarkSixRole(confirmed);
            ResolveFlippingFunRole(confirmed);
            ResolveMainlandRole(confirmed);
            roles.Confirm(confirmed);
            // 国战的角色投影仍按既有索引恢复；首位公共实体已在解除冻结前确认。
            InvalidateCountryWarCache(confirmed.ActorId);
            // 未发布的帮手不会在存档确认后补生成；释放名额供重登后的合法请求使用。
            ReleaseCountryWarSummonReservations(accountId);
            // 客户端背包可能停留在提交前状态，不能只解冻后继续操作。
            if (accounts.TryGetValue(accountId, out ClientSession? online) && online.ActorId == confirmed.ActorId)
            {
                online.Movement = null;
                online.Cancel();
            }
            UIMessage.SendUIMsg($"角色 {confirmed.ActorId} 已重新读取角色及JSON存档。");
        }
    }

    /// <summary>应用周期批量写回结果，只确认成功版本并处理对应公共凭据。</summary>
    /// <param name="pending">本轮提交的角色快照及缓存版本。</param>
    /// <param name="results">数据库逐角色写回结果。</param>
    /// <param name="failures">接收逐角色错误；失败保留待保存状态等待下轮重试。</param>
    private void ApplyRoleSaveResults(List<(RoleInfo Role, long Version)> pending,
        IReadOnlyList<(RoleInfo Role, Exception? Error)> results, List<Exception> failures)
    {
        for (int index = 0; index < results.Count; index++)
        {
            (RoleInfo role, Exception? error) = results[index];
            // 数据库写回成功时确认缓存版本，失败只记录并保留下轮重试。
            if (error is null)
            {
                try
                {
                    roles.MarkSaved(role, pending[index].Version);
                    // 首杀首获凭据随角色行确认后更新公共缓存，具体落库交给周期时钟。
                    if (role.Game.FirstAchievements.LastPublicOperation.Length > 0)
                    {
                        try { ResolveFirstAchievementRole(role); }
                        catch (Exception ex)
                        {
                            // 公共赢家确认失败只记录，不回退已发布角色数据。
                            UIMessage.SendLogger($"角色 {role.ActorId} 首杀首获公共状态确认失败：{ex.GetType().Name}，{ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 数据库已写回但缓存版本确认失败时保留冻结状态，下轮周期存档继续确认。
                    UIMessage.SendLogger($"角色 {role.ActorId} 写回确认失败：{ex.GetType().Name}，{ex.Message}");
                    failures.Add(new InvalidOperationException($"角色 {role.ActorId} 写回确认失败：{ex.Message}", ex));
                }
            }
            else
            {
                // 保存失败只保留待保存状态等待下轮重试，不回退已发布数据。
                UIMessage.SendLogger($"角色 {role.ActorId} 保存失败：{error.GetType().Name}，{error.Message}");
                failures.Add(new InvalidOperationException($"角色 {role.ActorId} 保存失败：{error.Message}", error));
            }
        }
    }

    /// <summary>周期保存单个账号：账号门内只做快照与确认，数据库写入在账号门外执行。</summary>
    /// <param name="accountId">目标账号主键。</param>
    /// <param name="cancellationToken">周期存档取消令牌。</param>
    /// <param name="failures">接收本账号错误，不中断其他账号保存。</param>
    /// <returns>本账号本轮快照写回完成的任务。</returns>
    private async Task SaveAccountPeriodicAsync(int accountId, CancellationToken cancellationToken,
        List<Exception> failures)
    {
        SemaphoreSlim gate = AccountGate(accountId);
        List<(RoleInfo Role, long Version)> pending;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                ConfirmAccountSaves(accountId);
                // 离线登记只允许在周期存档中联合写库，在线账号通常没有待登记项。
                RetryOfflineRegistration(accountId);
                // 在线且未冻结角色在快照前结算已到期移动时间。
                if (accounts.TryGetValue(accountId, out ClientSession? session) && session.Ready &&
                    !session.Superseded && !session.InputStop.IsCancellationRequested &&
                    !roles.IsFrozen(session))
                    AdvanceMovement(session);
                pending = roles.Pending(accountId);
            }
            catch (Exception ex)
            {
                failures.Add(new InvalidOperationException($"账号 {accountId} 存档准备失败。", ex));
                return;
            }
        }
        finally { gate.Release(); }

        // 没有待保存角色时直接结束，不占用数据库连接。
        if (pending.Count == 0)
            return;

        IReadOnlyList<(RoleInfo Role, Exception? Error)> results;
        try
        {
            // 数据库批量写入放在账号门外，周期存档不再长时间阻塞在线玩法交互。
            results = await Task.Run(() => repository.SaveRoles(pending.Select(entry => entry.Role).ToArray()),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            failures.Add(new InvalidOperationException($"账号 {accountId} 角色批量保存失败。", ex));
            return;
        }

        // 重新进入账号门登记写回结果，期间到达的新提交由版本号保护不会被误标已保存。
        await gate.WaitAsync().ConfigureAwait(false);
        try { ApplyRoleSaveResults(pending, results, failures); }
        finally { gate.Release(); }
    }

    /// <summary>由周期时钟将公共缓存写回数据库，单项失败只记录并保留待写快照。</summary>
    /// <param name="failures">接收公共写回错误。</param>
    private void FlushPublicStates(List<Exception> failures)
    {
        FlushPublicState("首杀首获", () => { firstAchievementPublic?.Flush(); }, failures);
        FlushPublicState("翻翻乐", () => { flippingFunPublic?.Flush(); }, failures);
        FlushPublicState("宝彩", () => { markSixPublic?.Flush(); }, failures);
        FlushPublicState("国战", () => { countryWarPublic?.Flush(); }, failures);
        try { MainlandHelper.PublicState(config).Flush(); }
        catch (Exception ex)
        {
            UIMessage.SendLogger($"大陆公共状态写回失败：{ex.GetType().Name}，{ex.Message}");
            failures.Add(new InvalidOperationException("大陆公共状态写回失败。", ex));
        }
    }

    /// <summary>执行单项公共缓存写回并汇总错误，避免一项失败阻断其他公共状态。</summary>
    /// <param name="name">日志中的公共状态名称。</param>
    /// <param name="flush">待执行的写回委托；尚未初始化时为空。</param>
    /// <param name="failures">接收写回错误。</param>
    private static void FlushPublicState(string name, Action? flush, List<Exception> failures)
    {
        // 公共状态尚未初始化时无需写回。
        if (flush is null)
            return;
        try { flush(); }
        catch (Exception ex)
        {
            UIMessage.SendLogger($"{name}公共状态写回失败：{ex.GetType().Name}，{ex.Message}");
            failures.Add(new InvalidOperationException($"{name}公共状态写回失败。", ex));
        }
    }

    /// <summary>统一周期写回缓存账号、公共状态与离线池；与手动和停服保存防重入。</summary>
    /// <param name="cancellationToken">取消后不开始下一账号；已开始的数据库操作必须完成并登记结果。</param>
    /// <returns>全部写回完成的任务；失败汇总抛出，保留未保存状态供下次重试。</returns>
    public async Task SaveAllAsync(CancellationToken cancellationToken = default)
    {
        await saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<Exception> failures = [];
            // 按固定账号顺序逐个快照写回，数据库写入在账号门外执行，不冻结全服在线操作。
            foreach (int accountId in roles.AccountIds().Order())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { await SaveAccountPeriodicAsync(accountId, cancellationToken, failures).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failures.Add(new InvalidOperationException($"账号 {accountId} 周期写回失败。", ex));
                }
            }
            // 角色写回后再刷新公共缓存，使本轮角色确认产生的公共变更可同轮落库。
            FlushPublicStates(failures);
            FlushOfflineHangupChanges(failures);
            if (failures.Count > 0)
                throw new AggregateException("部分角色或公共缓存未能保存，待保存缓存已保留。", failures);
        }
        finally { saveGate.Release(); }
    }
}
