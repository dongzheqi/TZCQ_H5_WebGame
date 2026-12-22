namespace WebGame.Server;

/// <summary>整合离线池与角色缓存、真人优先接管及离线角色内存提交；写库统一交由周期时钟。</summary>
public sealed partial class NetworkEngine
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, OfflineHangupInfo>
        pendingOfflineRegistrations = [];

    /// <summary>真人成功选角后只撤销内存离线资格，数据库删除由周期时钟统一写回。</summary>
    /// <param name="accountId">调用方已持账号门的真人账号。</param>
    /// <returns>内存池记录撤销完成的任务。</returns>
    private Task RemoveOfflineHangupForLoginAsync(int accountId)
    {
        // 取消尚未写回的离线登记，避免周期存档把已登录账号重新登记为离线。
        pendingOfflineRegistrations.TryRemove(accountId, out _);
        dirtyOfflineHangups.TryRemove(accountId, out _);
        if (offlineHangupPool.TryRemove(accountId, out OfflineHangupInfo? removed))
        {
            // 保留历史代数，后续再次断线使用更大代数，迟到的旧代删除不会影响新记录。
            offlineHangupGenerations.AddOrUpdate(accountId, removed.Generation,
                (_, previous) => Math.Max(previous, removed.Generation));
            pendingOfflineHangupDeletes.AddOrUpdate(accountId, removed.Generation,
                (_, previous) => Math.Max(previous, removed.Generation));
        }
        return Task.CompletedTask;
    }

    /// <summary>周期存档在账号门下重试退出联合事务，保存失败仍保留池候选而不丢失准入。</summary>
    /// <param name="accountId">已经确认冻结提交的目标账号。</param>
    private void RetryOfflineRegistration(int accountId)
    {
        // 没有待登记离线池时无需联合保存角色与池记录。
        if (!pendingOfflineRegistrations.TryGetValue(accountId, out OfflineHangupInfo? info))
            return;
        var pending = roles.Pending(accountId).SingleOrDefault(value => value.Role.ActorId == info.ActorId);
        RoleInfo snapshot = pending.Role ?? roles.Find(info.ActorId) ??
            throw new InvalidDataException("待登记离线池缺少角色快照。");
        try
        {
            repository.SaveRoleAndOfflineHangup(snapshot, info, settings.ServerId, delete: false);
            // 只有存在待保存角色快照时才确认对应缓存版本。
            if (pending.Role is not null)
                roles.MarkSaved(snapshot, pending.Version);
            // 联合事务已写库，仅更新内存池；脏标记由周期写回按最新代数统一清理。
            PublishOfflineHangup(info, markDirty: false);
            pendingOfflineRegistrations.TryRemove(accountId, out _);
        }
        catch (SaveUncertainException ex)
        {
            roles.Freeze(ex.Snapshot);
            throw;
        }
    }

    /// <summary>国战投递和赛季清理在账号门下提交一份角色候选，离线角色只发布内存待写缓存。</summary>
    /// <param name="accountId">已持账号门的目标账号。</param><param name="actorId">准确目标角色。</param>
    /// <param name="change">只变更候选的邮件或清理事实，不等待国战门。</param>
    /// <returns>发布后的角色快照，由周期时钟统一写回数据库。</returns>
    private async Task<RoleInfo> CommitCountryWarRoleAsync(int accountId, long actorId, Action<RoleInfo> change)
    {
        // 在线目标走统一内存提交，离线目标走缓存待写发布。
        if (accounts.TryGetValue(accountId, out ClientSession? online) && online.ActorId == actorId)
            return await CommitGameplayAsync(online, change);
        ConfirmAccountSaves(accountId);
        // 优先使用内存缓存，只有离线角色尚未进入缓存时才读取数据库。
        RoleInfo? role = roles.Find(actorId);
        // 缓存未命中或归属不符时回退数据库查询。
        if (role is null || role.AccountId != accountId)
            role = roles.Merge(accountId, repository.GetRoles(accountId, settings.ServerId))
                .SingleOrDefault(value => value.ActorId == actorId) ??
                throw new InvalidDataException("国战投递目标角色不存在。");
        RoleInfo candidate = role.Clone();
        // 离线邮件或清理也要先结算已到期赛季，避免候选上旧季道具重新发布。
        await PrepareCountryWarChangeAsync(candidate);
        change(candidate);
        ExpireEndedCountryWarItems(candidate);
        GameplayEventHelper.Refresh(candidate, config);
        RoleAttrHelper.Recalculate(candidate, config);
        // 角色正文只发布到内存待写缓存，数据库写入由周期时钟统一执行。
        return roles.PublishOfflineDirty(candidate);
    }
}
