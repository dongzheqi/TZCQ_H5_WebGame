using System.Collections.Concurrent;

namespace WebGame.Server;

/// <summary>保存角色缓存及准确会话归属；数据库调用始终在此类状态锁之外。</summary>
internal sealed class RoleCache
{
    /// <summary>角色目录只增加不删除，已定位条目的锁与身份在本进程中保持稳定。</summary>
    private readonly ConcurrentDictionary<long, Entry> _roles = new();

    /// <summary>一份角色的可变状态、所有者和保存版本。</summary>
    private sealed class Entry
    {
        /// <summary>仅保护本角色状态；锁内禁止读取其他缓存条目或执行外部调用。</summary>
        public readonly object Sync = new();
        public required RoleInfo Role;
        public Guid? Owner;
        public long Version;
        public long SavedVersion;
        public RoleInfo? Uncertain;
    }

    /// <summary>将数据库列表与待保存缓存合并，断线保存失败不能导致后续登录回退存档。</summary>
    /// <param name="accountId">账号编号。</param><param name="databaseRoles">成功查询的角色快照。</param>
    /// <returns>按槽排序、保留本进程待保存状态的列表。</returns>
    public List<RoleInfo> Merge(int accountId, List<RoleInfo> databaseRoles)
    {
        Dictionary<long, RoleInfo> roles = databaseRoles.ToDictionary(role => role.ActorId, role => role.Clone());
        // 目录枚举不持全局门，每次只锁一名角色，整角色深复制不会阻塞其他账号。
        foreach (Entry entry in _roles.Values)
        {
            lock (entry.Sync)
            {
                if (entry.Role.AccountId != accountId) continue;
                // 在线或待保存数据优先；已保存离线状态仍用成功查询结果刷新。
                if (entry.Uncertain is not null || entry.Owner is not null || entry.Version != entry.SavedVersion)
                    roles[entry.Role.ActorId] = entry.Role.Clone();
                else if (roles.TryGetValue(entry.Role.ActorId, out RoleInfo? persisted))
                    RestorePersistedRole(entry, persisted);
            }
        }
        return roles.Values.OrderBy(role => role.Slot).ToList();
    }

    /// <summary>将已确认属于该账号的角色交给当前会话，返回独立状态快照。</summary>
    /// <param name="persistedRole">已验证归属的角色。</param><param name="session">新所有者。</param>
    /// <returns>完成归属绑定后的角色快照。</returns>
    public RoleInfo Attach(RoleInfo persistedRole, ClientSession session)
    {
        Entry entry = _roles.GetOrAdd(persistedRole.ActorId,
            _ => new Entry { Role = persistedRole.Clone() });
        lock (entry.Sync)
        {
            // 离线缓存可能包含尚未持久化的移动，不能用较旧数据库对象覆盖。
            if (entry.Role.AccountId != session.AccountId || entry.Owner is Guid owner && owner != session.Id)
                throw new InvalidOperationException("角色当前会话归属无效。");
            if (entry.Uncertain is not null)
                throw new GameplayException("角色提交结果尚未确认，暂不能进入游戏。");
            if (entry.Owner is null && entry.Version == entry.SavedVersion)
                RestorePersistedRole(entry, persistedRole);
            entry.Owner = session.Id;
            // 机器人接回角色不制造真人登录时间和登录次数。
            if (!session.IsOfflineRobot)
                entry.Role.LastLoginAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            entry.Version++;
            return entry.Role.Clone();
        }
    }

    /// <summary>只允许准确所有者变更角色，变更后标记待保存。</summary>
    /// <param name="session">准确所有者。</param>
    /// <param name="update">只修改本角色候选的内存委托；不得在委托内访问其他角色缓存或外部服务。</param>
    /// <returns>修改后的独立快照。</returns>
    public RoleInfo Update(ClientSession session, Action<RoleInfo> update)
    {
        Entry entry = Locate(session);
        lock (entry.Sync)
        {
            RequireOwner(entry, session);
            if (entry.Uncertain is not null)
                throw new GameplayException("存档提交待确认，角色写入已暂停。");
            // 验证中途抛错时不留下半次状态变更。
            RoleInfo candidate = entry.Role.Clone();
            update(candidate);
            entry.Role = candidate;
            entry.Version++;
            return entry.Role.Clone();
        }
    }

    /// <summary>发布已完整计算的角色候选并保留待保存标记，供周期批量存档写入。</summary>
    /// <param name="session">准确角色所有者。</param>
    /// <param name="candidate">已完成校验和派生状态重算的独立候选。</param>
    /// <returns>发布后的角色快照；不会将其标记为已持久化。</returns>
    public RoleInfo PublishDirty(ClientSession session, RoleInfo candidate)
    {
        Entry entry = Locate(session);
        lock (entry.Sync)
        {
            RequireOwner(entry, session);
            if (entry.Uncertain is not null || candidate.ActorId != session.ActorId ||
                candidate.AccountId != session.AccountId)
                throw new GameplayException("角色提交待确认或候选归属无效，角色写入已暂停。");
            // 周期保存仍依靠Version/SavedVersion区分新增候选，不把内存发布冒充数据库确认。
            entry.Role = candidate.Clone();
            entry.Version++;
            return entry.Role.Clone();
        }
    }

    /// <summary>在锁内返回权威角色引用，仅供持账号门的当前连接只读使用，不得修改或跨请求保存引用。</summary>
    /// <param name="session">准确角色所有者。</param>
    /// <returns>当前权威角色对象；调用方只能读取，不能写入。</returns>
    public RoleInfo Peek(ClientSession session)
    {
        Entry entry = Locate(session);
        lock (entry.Sync)
        {
            RequireOwner(entry, session);
            return entry.Role;
        }
    }

    /// <summary>发布本流程独占的候选并保留待保存标记，不再克隆；发布后调用方不得再修改该对象。</summary>
    /// <param name="session">准确角色所有者。</param>
    /// <param name="candidate">本流程独占、未在其他线程引用的完整候选。</param>
    /// <returns>发布后的权威角色引用。</returns>
    public RoleInfo PublishOwned(ClientSession session, RoleInfo candidate)
    {
        Entry entry = Locate(session);
        lock (entry.Sync)
        {
            RequireOwner(entry, session);
            // 冻结状态和归属必须在发布前复验，避免覆盖待确认的数据库结果。
            if (entry.Uncertain is not null || candidate.ActorId != session.ActorId ||
                candidate.AccountId != session.AccountId)
                throw new GameplayException("角色提交待确认或候选归属无效，角色写入已暂停。");
            // 直接接管独占候选；周期存档通过Version识别新增内容，不在这里冒充已持久化。
            entry.Role = candidate;
            entry.Version++;
            return entry.Role;
        }
    }

    /// <summary>在锁内原地修改方向、坐标等简单运行时字段并递增版本，不克隆角色。</summary>
    /// <param name="session">准确角色所有者。</param>
    /// <param name="change">只改可覆盖的简单字段，不得执行数据库、网络或复杂派生计算。</param>
    /// <returns>修改后的权威角色引用。</returns>
    public RoleInfo MutateRuntime(ClientSession session, Action<RoleInfo> change)
    {
        Entry entry = Locate(session);
        lock (entry.Sync)
        {
            RequireOwner(entry, session);
            // 冻结期间继续改写会覆盖待确认的数据库结果，拒绝本次运行时变更。
            if (entry.Uncertain is not null)
                throw new GameplayException("角色提交待确认，角色写入暂时关闭；请使用保存角色重试确认。");
            change(entry.Role);
            entry.Version++;
            return entry.Role;
        }
    }

    /// <summary>在角色锁内执行只读投影，不复制整份角色；委托内不得访问其他缓存或执行外部调用。</summary>
    /// <param name="actorId">角色编号。</param>
    /// <param name="selector">只读投影委托。</param>
    /// <returns>角色存在时返回投影结果，否则为空。</returns>
    public T? Read<T>(long actorId, Func<RoleInfo, T> selector) where T : struct
    {
        if (!_roles.TryGetValue(actorId, out Entry? entry))
            return null;
        lock (entry.Sync)
            return selector(entry.Role);
    }

    /// <summary>在角色锁内执行只读投影，返回调用方新建的引用结果，不暴露可变角色对象。</summary>
    /// <param name="actorId">角色编号。</param>
    /// <param name="selector">只读投影委托，返回结果不能引用角色内部可变对象。</param>
    /// <returns>角色存在时返回投影结果，否则为空。</returns>
    public T? ReadValue<T>(long actorId, Func<RoleInfo, T> selector) where T : class
    {
        if (!_roles.TryGetValue(actorId, out Entry? entry))
            return null;
        lock (entry.Sync)
            return selector(entry.Role);
    }

    /// <summary>读取准确所有者对应的角色快照。</summary>
    /// <param name="session">当前所有者。</param><returns>独立角色快照。</returns>
    public RoleInfo Get(ClientSession session)
    {
        Entry entry = Locate(session);
        lock (entry.Sync)
        {
            RequireOwner(entry, session);
            return entry.Role.Clone();
        }
    }

    /// <summary>只读取准确会话角色的占格信息，避免宝宝寻路为每个坐标深复制整份存档。</summary>
    /// <param name="session">已经确认的当前角色所有者。</param>
    /// <returns>锁内取得的横纵坐标和存活标记，不暴露可变角色引用。</returns>
    public (int X, int Y, bool Alive) GetPosition(ClientSession session)
    {
        Entry entry = Locate(session);
        lock (entry.Sync)
        {
            RequireOwner(entry, session);
            return (entry.Role.X, entry.Role.Y, entry.Role.Hp > 0);
        }
    }

    /// <summary>在角色实例内独立校验并消费技能和公共攻击冷却，不把运行时变化标记为待存档。</summary>
    /// <param name="session">已持账号门且完成目标验证的准确会话。</param>
    /// <param name="skillGroup">客户端使用的技能组，即技能编号除以1000的整数商。</param>
    /// <param name="now">当前TickCount64单调毫秒值。</param>
    /// <param name="skillCooldown">已应用减冷却属性的非负技能毫秒数。</param>
    /// <param name="publicCooldown">已应用客户端帧容差的非负公共攻击毫秒数。</param>
    /// <param name="ignorePublic">配置明确忽略公共冷却时，不校验或覆写公共截止值。</param>
    /// <returns>两类冷却均结束时记录各自截止值并返回真，否则不改变任何冷却。</returns>
    public bool TryUseSkill(ClientSession session, int skillGroup, long now, long skillCooldown, long publicCooldown,
        bool ignorePublic = false)
    {
        if (skillCooldown < 0 || publicCooldown < 0)
            throw new ArgumentOutOfRangeException(nameof(skillCooldown), "技能和公共冷却不能为负数。");
        long skillEnd = checked(now + skillCooldown);
        long publicEnd = checked(now + publicCooldown);
        Entry entry = Locate(session);
        lock (entry.Sync)
        {
            RequireOwner(entry, session);
            if (entry.Uncertain is not null)
                throw new GameplayException("存档提交待确认，角色写入已暂停。");
            // 其他技能只能更新自己的截止值，不能把本技能长冷却变成公共攻击间隔。
            if (!ignorePublic && now < entry.Role.PublicAttackCooldownEnd ||
                now < entry.Role.SkillCooldownEnds.GetValueOrDefault(skillGroup))
                return false;
            entry.Role.SkillCooldownEnds[skillGroup] = skillEnd;
            if (!ignorePublic)
                entry.Role.PublicAttackCooldownEnd = publicEnd;
            return true;
        }
    }

    /// <summary>按实体编号读取状态快照，不泄露可变对象。</summary>
    /// <param name="actorId">持久角色编号。</param><returns>找到的快照，缺失时空引用。</returns>
    public RoleInfo? Find(long actorId)
    {
        if (!_roles.TryGetValue(actorId, out Entry? entry)) return null;
        lock (entry.Sync)
            return entry.Role.Clone();
    }

    /// <summary>创建同账号的待保存快照及版本，调用方负责账号串行门。</summary>
    /// <param name="accountId">目标账号。</param><returns>待保存的稳定角色快照与版本。</returns>
    public List<(RoleInfo Role, long Version)> Pending(int accountId)
    {
        List<(RoleInfo Role, long Version)> pending = [];
        foreach (Entry entry in _roles.Values)
            lock (entry.Sync)
                if (entry.Role.AccountId == accountId && entry.Uncertain is null &&
                    entry.Version != entry.SavedVersion)
                    pending.Add((entry.Role.Clone(), entry.Version));
        return pending;
    }

    /// <summary>列出缓存账号，用于包括离线失败存档在内的周期重试。</summary>
    /// <returns>去重账号主键数组。</returns>
    public int[] AccountIds()
    {
        HashSet<int> accountIds = [];
        foreach (Entry entry in _roles.Values)
            lock (entry.Sync)
                accountIds.Add(entry.Role.AccountId);
        return accountIds.ToArray();
    }

    /// <summary>用当前已确认角色快照覆盖排行数据库快照，排除结果不明的候选。</summary>
    /// <param name="persisted">刚从本服角色行成功读取的完整集合。</param>
    /// <returns>包含离线和在线角色的独立快照。</returns>
    public RoleInfo[] MergeRanking(IReadOnlyList<RoleInfo> persisted)
    {
        Dictionary<long, RoleInfo> result = persisted.ToDictionary(role => role.ActorId, role => role.Clone());
        // 列表函数逐条取锁，不同时持有多个角色锁。
        foreach (Entry entry in _roles.Values)
        {
            lock (entry.Sync)
                // 未确认的提交以数据库为准，不展示冻结候选中的奖励或进度。
                if (entry.Uncertain is null && (entry.Owner is not null || entry.Version != entry.SavedVersion))
                    result[entry.Role.ActorId] = entry.Role.Clone();
        }
        return result.Values.OrderBy(role => role.ActorId).ToArray();
    }

    /// <summary>成功保存后只确认该版本，后续变更不会被误标为已保存。</summary>
    /// <param name="role">已将玩法对象序列化到StateJson并完成保存的角色快照。</param>
    /// <param name="version">对应的缓存变更序号，不作为数据库版本校验。</param>
    /// <exception cref="SaveUncertainException">数据库已保存但缓存刷新失败，角色冻结等待权威重载。</exception>
    public void MarkSaved(RoleInfo role, long version)
    {
        if (!_roles.TryGetValue(role.ActorId, out Entry? entry)) return;
        lock (entry.Sync)
        {
            try
            {
                // 将保存时生成的JSON带回同一版本缓存，后续克隆仍保留匹配的存档正文。
                if (entry.Version == version)
                    RestorePersistedRole(entry, role);
                entry.SavedVersion = Math.Max(entry.SavedVersion, version);
            }
            catch (Exception ex)
            {
                // 数据库已成功；先保留提交正文冻结旧缓存，确认重载前不得再次写回旧状态。
                entry.Uncertain = role;
                entry.Uncertain = role.Clone();
                throw new SaveUncertainException(role, ex);
            }
        }
    }

    /// <summary>发布已持久化候选，调用方必须持有账号门且已确认数据库提交。</summary>
    /// <param name="session">准确所有者。</param><param name="role">完整候选。</param>
    /// <exception cref="SaveUncertainException">提交后的归属或发布检查失败，保留候选并禁止旧缓存再保存。</exception>
    public void Publish(ClientSession session, RoleInfo role)
    {
        Entry entry = _roles.GetOrAdd(role.ActorId, _ => new Entry { Role = role.Clone() });
        lock (entry.Sync)
        {
            try
            {
                RequireOwner(entry, session);
                if (entry.Uncertain is not null || entry.Role.ActorId != role.ActorId)
                    throw new InvalidOperationException("角色写入被冻结或归属发生变化。");
                entry.Role = role.Clone();
                entry.SavedVersion = ++entry.Version;
            }
            catch (Exception ex)
            {
                // 提交成功后的归属或发布错误不能按回滚处理，稳定候选留给统一确认链。
                entry.Uncertain = role;
                entry.Uncertain = role.Clone();
                throw new SaveUncertainException(role, ex);
            }
        }
    }

    /// <summary>发布已提交的离线角色候选；调用方须持账号门，禁止覆盖仍有会话或冻结的角色。</summary>
    /// <param name="role">数据库确认成功的独立角色快照。</param>
    /// <exception cref="SaveUncertainException">提交后的缓存发布失败，候选留给统一确认链。</exception>
    public void PublishOffline(RoleInfo role)
    {
        Entry entry = _roles.GetOrAdd(role.ActorId, _ => new Entry { Role = role.Clone() });
        lock (entry.Sync)
        {
            try
            {
                if (entry.Owner is not null || entry.Uncertain is not null ||
                    entry.Role.AccountId != role.AccountId)
                    throw new InvalidOperationException("离线提交不能覆盖在线或待确认角色。");
                RestorePersistedRole(entry, role);
                entry.SavedVersion = ++entry.Version;
            }
            catch (Exception ex)
            {
                // 先冻结再深复制，连复制异常也不能留下允许覆盖数据库的旧缓存。
                entry.Uncertain = role;
                entry.Uncertain = role.Clone();
                throw new SaveUncertainException(role, ex);
            }
        }
    }

    /// <summary>发布离线角色候选并保留待保存标记，由周期存档统一写回数据库。</summary>
    /// <param name="candidate">已完成校验和派生状态重算的独立离线候选。</param>
    /// <returns>发布后的独立角色快照；不会将其标记为已持久化。</returns>
    public RoleInfo PublishOfflineDirty(RoleInfo candidate)
    {
        Entry entry = _roles.GetOrAdd(candidate.ActorId, _ => new Entry { Role = candidate.Clone() });
        lock (entry.Sync)
        {
            // 离线投递不能覆盖仍有会话、冻结提交或归属变化的角色。
            if (entry.Owner is not null || entry.Uncertain is not null ||
                entry.Role.AccountId != candidate.AccountId)
                throw new InvalidOperationException("离线提交不能覆盖在线或待确认角色。");
            entry.Role = candidate.Clone();
            entry.Version++;
            return entry.Role.Clone();
        }
    }

    /// <summary>登记已从数据库读取的离线干净快照，后续扫描直接命中缓存避免重复查询。</summary>
    /// <param name="role">数据库读取的完整角色快照。</param>
    public void CachePersisted(RoleInfo role)
    {
        Entry entry = _roles.GetOrAdd(role.ActorId, _ => new Entry { Role = role.Clone() });
        lock (entry.Sync)
        {
            // 只登记无在线所有者、无冻结提交且没有待保存变更的干净快照。
            if (entry.Owner is not null || entry.Uncertain is not null || entry.Version != entry.SavedVersion)
                return;
            entry.Role = role.Clone();
        }
    }

    /// <summary>追踪没有会话的投递结果不明角色，使统一存档可以确认而不重发。</summary>
    /// <param name="snapshot">结果待确认的完整候选正文。</param>
    public void TrackOfflineUncertain(RoleInfo snapshot)
    {
        Entry entry = _roles.GetOrAdd(snapshot.ActorId, _ => new Entry { Role = snapshot.Clone() });
        lock (entry.Sync)
        {
            if (entry.Owner is not null)
                throw new InvalidOperationException("离线冻结不能覆盖在线实例。");
            entry.Uncertain = snapshot.Clone();
        }
    }

    /// <summary>冻结不明提交，拒绝移动和经济操作，保存不得用旧对象覆盖数据库。</summary>
    /// <param name="snapshot">提交结果待确认的候选。</param>
    public void Freeze(RoleInfo snapshot)
    {
        if (!_roles.TryGetValue(snapshot.ActorId, out Entry? entry)) return;
        lock (entry.Sync)
            entry.Uncertain = snapshot.Clone();
    }

    /// <summary>列出同账号需要锁定数据库确认的候选。</summary>
    /// <param name="accountId">目标账号。</param><returns>独立候选数组。</returns>
    public RoleInfo[] Uncertain(int accountId)
    {
        List<RoleInfo> uncertain = [];
        foreach (Entry entry in _roles.Values)
            lock (entry.Sync)
                if (entry.Role.AccountId == accountId && entry.Uncertain is not null)
                    uncertain.Add(entry.Uncertain.Clone());
        return uncertain.ToArray();
    }

    /// <summary>发布锁定读取确认的数据库状态，恢复后续写入。</summary>
    /// <param name="role">经数据库确认的权威快照。</param>
    public void Confirm(RoleInfo role)
    {
        if (!_roles.TryGetValue(role.ActorId, out Entry? entry))
            throw new InvalidOperationException("角色没有待确认提交。");
        lock (entry.Sync)
        {
            if (entry.Uncertain is null)
                throw new InvalidOperationException("角色没有待确认提交。");
            RestorePersistedRole(entry, role);
            entry.Uncertain = null;
            entry.SavedVersion = ++entry.Version;
        }
    }

    /// <summary>检查当前角色是否必须暂停推进。</summary>
    /// <param name="session">当前会话。</param><returns>存在待确认提交时为真。</returns>
    public bool IsFrozen(ClientSession session)
    {
        Entry entry = Locate(session);
        lock (entry.Sync)
        {
            RequireOwner(entry, session);
            return entry.Uncertain is not null;
        }
    }

    /// <summary>解除准确会话的所有权，迟到的旧连接不会清理新角色。</summary>
    /// <param name="session">需要解除的准确所有者。</param>
    public void Detach(ClientSession session)
    {
        if (_roles.TryGetValue(session.ActorId, out Entry? entry))
            lock (entry.Sync)
                if (entry.Owner == session.Id)
                    entry.Owner = null;
    }

    /// <summary>用权威存档刷新角色，同时保留当前进程角色实例的冷却，防止重登或提交确认绕过冷却。</summary>
    /// <param name="entry">已在状态锁内定位的缓存条目。</param>
    /// <param name="persisted">已成功读取的持久角色状态。</param>
    private static void RestorePersistedRole(Entry entry, RoleInfo persisted)
    {
        RoleInfo restored = persisted.Clone();
        // 单调时钟值不进数据库；仅从本进程旧实例深复制，服务重启自然重置。
        restored.PublicAttackCooldownEnd = entry.Role.PublicAttackCooldownEnd;
        restored.SkillCooldownEnds = new(entry.Role.SkillCooldownEnds);
        restored.Combat = entry.Role.Combat.Clone();
        // 刚重算的权威候选保留自身来源层；只有数据库原始读取为空时才借用本进程旧投影。
        if (restored.AttributeLayers.WithoutBuff.Count == 0)
            restored.AttributeLayers = entry.Role.AttributeLayers.Clone();
        entry.Role = restored;
    }

    /// <summary>定位稳定目录条目，不在字典内部锁下复制或操作角色。</summary>
    /// <param name="session">提供角色编号的会话。</param>
    /// <returns>需由调用方取得独立角色锁并复验归属的条目。</returns>
    private Entry Locate(ClientSession session) =>
        _roles.TryGetValue(session.ActorId, out Entry? entry) ? entry :
            throw new InvalidOperationException("连接已失去角色操作权。");

    /// <summary>在已持有本角色锁时验证准确会话和账号，避免迟到请求修改交接后的角色。</summary>
    /// <param name="entry">已定位且持有独立锁的角色条目。</param>
    /// <param name="session">需要验证的会话。</param>
    private static void RequireOwner(Entry entry, ClientSession session)
    {
        if (entry.Role.ActorId != session.ActorId || entry.Owner != session.Id ||
            entry.Role.AccountId != session.AccountId)
            throw new InvalidOperationException("连接已失去角色操作权。");
    }
}
