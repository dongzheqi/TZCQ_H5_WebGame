namespace WebGame.Server;

/// <summary>四龙柱公共事实及角色提交日志；角色保存与数据库公共账本以操作键可恢复衔接。</summary>
internal sealed class MainlandPublicState
{
    private readonly PublicStateStore<MainlandPublicInfo> storage;
    private State state;
    /// <summary>跨账号公共提交门；先持账号门再持本门，内部不获取其他账号门。</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>从本服公共数据库实体恢复大陆事实，确保缺行时也已建立可确认实体。</summary>
    /// <param name="serverId">当前服务器编号。</param>
    public MainlandPublicState(int serverId)
    {
        storage = new PublicStateStore<MainlandPublicInfo>(serverId);
        state = FromEntity(storage.Load(() => new MainlandPublicInfo()));
    }

    /// <summary>读取公共柱子已提交进度；未决预留不作为已唤醒进度。</summary>
    /// <param name="id">柱子编号。</param><returns>已提交数量。</returns>
    public int Progress(int id)
    {
        storage.EnsureAvailable();
        return Volatile.Read(ref state).Progress.GetValueOrDefault(id);
    }

    /// <summary>列出重启后需要读取权威角色存档确认的角色标识。</summary>
    /// <returns>去重后的角色标识。</returns>
    public long[] PendingActors()
    {
        storage.EnsureAvailable();
        return state.Pending.Select(value => value.ActorId).Distinct().ToArray();
    }

    /// <summary>原子预留贡献数量，防止并发角色在满额边缘多扣材料。</summary>
    /// <param name="role">当前角色。</param><param name="id">柱子。</param>
    /// <param name="requested">申请数量。</param><param name="maximum">配置上限。</param>
    /// <returns>需同角色经济事实保存的准确操作。</returns>
    public PendingOperation Prepare(RoleInfo role, int id, int requested, int maximum)
    {
        storage.EnsureAvailable();
        if (id is < 1 or > 4 || requested <= 0 || maximum <= 0)
            throw new GameplayException("龙柱贡献参数无效。");
        // 公共预留按长整数累加，损坏或超额状态不能溢出成额外可贡献数量。
        long reserved = state.Pending.Where(value => value.Id == id).Sum(value => (long)value.Count);
        int count = checked((int)Math.Min(requested, Math.Max(0L, (long)maximum - Progress(id) - reserved)));
        if (count <= 0)
            throw new GameplayException("该龙柱已完成或存在尚待确认的贡献。");
        PendingOperation operation = new()
        {
            ActorId = role.ActorId, Id = id, Count = count, Name = role.Name,
            Key = "mainland:pillar-operation:" + Guid.NewGuid().ToString("N")
        };
        State candidate = Copy();
        candidate.Pending.Add(operation);
        Save(candidate);
        return operation;
    }

    /// <summary>依据数据库确认过的角色事实完成或撤销其预留；同操作只结算一次。</summary>
    /// <param name="role">成功保存或重新加载的权威角色，不能传未保存候选。</param>
    public void Resolve(RoleInfo role)
    {
        storage.EnsureAvailable();
        PendingOperation[] operations = state.Pending.Where(value => value.ActorId == role.ActorId).ToArray();
        if (operations.Length == 0)
            return;
        State candidate = Copy();
        foreach (PendingOperation operation in operations)
        {
            // 操作事实和扣材同一角色行保存，恢复时无需推测数据库写入结果。
            if (role.Game.Claims.Contains(operation.Key))
            {
                candidate.Progress[operation.Id] = checked(
                    candidate.Progress.GetValueOrDefault(operation.Id) + operation.Count);
                candidate.Records.Add(new ContributionRecord
                {
                    Id = operation.Id, Count = operation.Count, Name = operation.Name
                });
            }
            candidate.Pending.RemoveAll(value => value.Key == operation.Key);
        }
        // 公共历史仅供客户端最近贡献展示；核心进度与未决操作不裁剪。
        if (candidate.Records.Count > 200)
            candidate.Records.RemoveRange(0, candidate.Records.Count - 200);
        Save(candidate);
    }

    /// <summary>取得不可变投影，调用方不能修改已发布的公共集合。</summary>
    /// <returns>最近贡献记录快照。</returns>
    public ContributionRecord[] Records()
    {
        storage.EnsureAvailable();
        return Volatile.Read(ref state).Records.ToArray();
    }

    /// <summary>以已经保存的到访事实登记18大陆唯一进入人数，必须在公共门内调用。</summary>
    /// <param name="role">已提交或从存档重新加载的角色；未保存候选不能登记。</param>
    /// <returns>本次是否新增加一个进入角色。</returns>
    public bool RecordEntrance(RoleInfo role)
    {
        storage.EnsureAvailable();
        if (role.Game.Counters.GetValueOrDefault("mainland:entered:18") <= 0 ||
            state.EnteredActors.Contains(role.ActorId))
            return false;
        State candidate = Copy();
        candidate.EnteredActors.Add(role.ActorId);
        Save(candidate);
        return true;
    }

    /// <summary>取得已保存的18大陆去重进入人数，不把重复切图算作新增角色。</summary>
    /// <returns>唯一角色数量。</returns>
    public int EntranceCount()
    {
        storage.EnsureAvailable();
        return Volatile.Read(ref state).EnteredActors.Count;
    }

    /// <summary>复制待发布公共对象，数据库成功前保持旧内存事实。</summary>
    /// <returns>独立候选。</returns>
    private State Copy()
    {
        storage.EnsureAvailable();
        return new State
        {
            Progress = new(state.Progress), Pending = new(state.Pending), Records = new(state.Records),
            EnteredActors = new(state.EnteredActors)
        };
    }

    /// <summary>先校验并保存完整公共候选，成功后才发布内存；失败保留未决恢复记录。</summary>
    /// <param name="candidate">完整公共候选。</param>
    private void Save(State candidate)
    {
        Validate(candidate);
        // 每次构建全新实体树，明细主键从零开始，旧快照不参与覆盖写入。
        storage.Save(ToEntity(candidate));
        Volatile.Write(ref state, candidate);
    }

    /// <summary>由周期存档将最新四龙柱公共状态写回数据库。</summary>
    public void Flush() => storage.Flush();

    /// <summary>将完整内存事实展开为独立的强类型公共实体树。</summary>
    /// <param name="candidate">已校验且尚未发布的公共状态。</param>
    /// <returns>主键全为零的新公共实体及明细。</returns>
    private static MainlandPublicInfo ToEntity(State candidate) => new()
    {
        Progress = candidate.Progress.OrderBy(value => value.Key)
            .Select((value, sequence) => new MainlandPillarProgressInfo
            {
                Sequence = sequence, PillarId = value.Key, Count = value.Value
            }).ToListSafe(),
        Pending = candidate.Pending.Select((value, sequence) => new MainlandPendingInfo
        {
            Sequence = sequence, ActorId = value.ActorId, PillarId = value.Id, Count = value.Count,
            Name = value.Name, OperationKey = value.Key
        }).ToListSafe(),
        Contributions = candidate.Records.Select((value, sequence) => new MainlandContributionInfo
        {
            Sequence = sequence, PillarId = value.Id, Name = value.Name, Count = value.Count
        }).ToListSafe(),
        EnteredActors = candidate.EnteredActors.Order()
            .Select((actorId, sequence) => new MainlandEnteredActorInfo
            {
                Sequence = sequence, ActorId = actorId
            }).ToListSafe()
    };

    /// <summary>恢复完整数据库实体树，拒绝重复键、缺失集合或不完整的列表顺序。</summary>
    /// <param name="entity">公共存储已确认完整提交的主从实体。</param>
    /// <returns>校验完成的独立内存公共状态。</returns>
    private static State FromEntity(MainlandPublicInfo entity)
    {
        if (entity.Progress is null || entity.Pending is null || entity.Contributions is null ||
            entity.EnteredActors is null || entity.Progress.Any(value => value is null) ||
            entity.Pending.Any(value => value is null) || entity.Contributions.Any(value => value is null) ||
            entity.EnteredActors.Any(value => value is null))
            throw new InvalidDataException("大陆公共实体明细缺失。");

        // 数据库返回顺序不作为业务顺序，必须通过持久化Sequence完整还原。
        MainlandPillarProgressInfo[] progress = entity.Progress.OrderBy(value => value.Sequence).ToArray();
        MainlandPendingInfo[] pending = entity.Pending.OrderBy(value => value.Sequence).ToArray();
        MainlandContributionInfo[] records = entity.Contributions.OrderBy(value => value.Sequence).ToArray();
        MainlandEnteredActorInfo[] entered = entity.EnteredActors.OrderBy(value => value.Sequence).ToArray();
        if (progress.Where((value, index) => value.Sequence != index).Any() ||
            pending.Where((value, index) => value.Sequence != index).Any() ||
            records.Where((value, index) => value.Sequence != index).Any() ||
            entered.Where((value, index) => value.Sequence != index).Any() ||
            progress.Select(value => value.PillarId).Distinct().Count() != progress.Length ||
            entered.Select(value => value.ActorId).Distinct().Count() != entered.Length)
            throw new InvalidDataException("大陆公共实体明细顺序或唯一性无效。");

        State restored = new()
        {
            Progress = progress.ToDictionary(value => value.PillarId, value => value.Count),
            Pending = pending.Select(value => new PendingOperation
            {
                ActorId = value.ActorId, Id = value.PillarId, Count = value.Count,
                Name = value.Name, Key = value.OperationKey
            }).ToList(),
            Records = records.Select(value => new ContributionRecord
            {
                Id = value.PillarId, Name = value.Name, Count = value.Count
            }).ToList(),
            EnteredActors = entered.Select(value => value.ActorId).ToHashSet()
        };
        Validate(restored);
        return restored;
    }

    /// <summary>检查公共内存结构、领域编号及待确认操作唯一性。</summary>
    /// <param name="candidate">从存储加载或即将提交的公共状态。</param>
    private static void Validate(State candidate)
    {
        if (candidate.Progress is null || candidate.Pending is null || candidate.Records is null ||
            candidate.EnteredActors is null ||
            candidate.Progress.Any(value => value.Key is < 1 or > 4 || value.Value < 0) ||
            candidate.Records.Count > 200 ||
            candidate.EnteredActors.Any(actorId => actorId <= 0 || actorId > BagHelper.MaximumExactInteger))
            throw new InvalidDataException("大陆公共状态结构无效。");

        HashSet<string> keys = new(StringComparer.Ordinal);
        foreach (PendingOperation? operation in candidate.Pending)
        {
            if (operation is null || operation.ActorId <= 0 ||
                operation.ActorId > BagHelper.MaximumExactInteger || operation.Id is < 1 or > 4 ||
                operation.Count <= 0 || operation.Name is null || string.IsNullOrEmpty(operation.Key) ||
                !operation.Key.StartsWith(
                    "mainland:pillar-operation:", StringComparison.Ordinal) ||
                !Guid.TryParseExact(operation.Key["mainland:pillar-operation:".Length..], "N", out _) ||
                !keys.Add(operation.Key))
                throw new InvalidDataException("大陆公共待确认操作无效。");
        }

        foreach (ContributionRecord? record in candidate.Records)
        {
            if (record is null || record.Id is < 1 or > 4 || record.Count <= 0 ||
                record.Name is null)
                throw new InvalidDataException("大陆贡献记录无效。");
        }
    }

    /// <summary>运行时公共状态；数据库使用独立强类型主从实体映射，不保存此对象正文。</summary>
    internal sealed class State
    {
        public Dictionary<int, int> Progress { get; set; } = [];
        public List<PendingOperation> Pending { get; set; } = [];
        public List<ContributionRecord> Records { get; set; } = [];
        public HashSet<long> EnteredActors { get; set; } = [];
    }

    /// <summary>同角色扣费事实绑定的预留操作。</summary>
    internal sealed class PendingOperation
    {
        public long ActorId { get; set; }
        public int Id { get; set; }
        public int Count { get; set; }
        public string Name { get; set; } = "";
        public string Key { get; set; } = "";
    }

    /// <summary>客户端贡献记录所需的准确三字段。</summary>
    internal sealed class ContributionRecord
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Count { get; set; }
    }
}
