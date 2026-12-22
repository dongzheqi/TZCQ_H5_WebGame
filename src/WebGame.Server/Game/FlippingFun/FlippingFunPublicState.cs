namespace WebGame.Server;

/// <summary>全服最新十五条十五点中奖名单和角色奖励提交前的数据库预留。</summary>
internal sealed class FlippingFunPublicState
{
    private readonly PublicStateStore<FlippingFunPublicInfo> storage;
    private State state;

    /// <summary>绑定本服独立实体；首次读取和恢复均使用严格数据库查询。</summary>
    /// <param name="serverId">公共名单所属区服。</param>
    public FlippingFunPublicState(int serverId)
    {
        storage = new PublicStateStore<FlippingFunPublicInfo>(serverId);
        FlippingFunPublicInfo entity = storage.Load(() => new FlippingFunPublicInfo());
        state = new State { Records = ReadRecords(entity.Records), Pending = ReadRecords(entity.Pending) };
        Validate(state);
    }

    /// <summary>复制数据库已确认的快照，不为每次角色经济变更重新查询整个公共名单。</summary>
    /// <returns>仅由持翻翻乐公共门的调用链使用的独立状态。</returns>
    public State Read()
    {
        storage.EnsureAvailable();
        State current = Volatile.Read(ref state);
        return new State { Records = CopyRecords(current.Records), Pending = CopyRecords(current.Pending) };
    }

    /// <summary>校验后映射为独立实体及子列表，使用SaveEntity提交；失败不发布中奖名单。</summary>
    /// <param name="candidate">已持公共门且从当前权威实体创建的候选。</param>
    public void Save(State candidate)
    {
        Validate(candidate);
        storage.Save(new FlippingFunPublicInfo
        {
            Records = WriteRecords(candidate.Records),
            Pending = WriteRecords(candidate.Pending)
        });
        Volatile.Write(ref state, candidate);
    }

    /// <summary>由周期存档将最新公共候选写回数据库。</summary>
    public void Flush() => storage.Flush();

    /// <summary>复制公开名单和预留中的可变条目，候选变更不污染已发布事实。</summary>
    /// <param name="records">已提交快照内的记录。</param>
    /// <returns>不共享可变记录对象的新列表。</returns>
    private static List<WinningRecord> CopyRecords(List<WinningRecord> records) =>
        records.Select(value => new WinningRecord
        {
            ActorId = value.ActorId, Round = value.Round, At = value.At,
            Name = value.Name, Key = value.Key
        }).ToList();

    /// <summary>只有角色行确认发奖且包含相同凭据时才加入名单，否则撤销该角色预留。</summary>
    /// <param name="saved">已保存或从数据库严格重载的权威角色，不能传未保存候选。</param>
    public void Resolve(RoleInfo saved)
    {
        State state = Read();
        WinningRecord? pending = state.Pending.SingleOrDefault(value => value.ActorId == saved.ActorId);
        if (pending is null) return;
        FlippingFunStateInfo personal = saved.Game.FlippingFun;
        if (personal.LastPublicOperation == pending.Key && personal.Round == pending.Round &&
            personal.Settled && personal.Points.Sum() == 15)
        {
            // 公告与pending删除属于同一公共实体提交；重启重试不会重复插入同一中奖局。
            state.Records.Insert(0, pending);
            state.Records = state.Records.OrderByDescending(value => value.At).Take(15).ToList();
        }
        state.Pending.RemoveAll(value => value.Key == pending.Key);
        Save(state);
    }

    /// <summary>按显式顺序恢复关联子表，不能依赖数据库未排序的返回行顺序。</summary>
    /// <param name="records">QueryEntity查回的关联记录。</param>
    /// <returns>具有独立可变对象的运行态记录。</returns>
    private static List<WinningRecord> ReadRecords(ListSafe<FlippingFunWinnerInfo> records)
    {
        if (records is null)
            throw new InvalidDataException("翻翻乐公共记录关联列表缺失。");
        // 先取得单次安全快照，校验和排序始终使用同一份列表内容。
        List<FlippingFunWinnerInfo> snapshot = records.ToList();
        if (snapshot.Any(value => value is null || value.Sequence <= 0) ||
            snapshot.Select(value => value.Sequence).Distinct().Count() != snapshot.Count)
            throw new InvalidDataException("翻翻乐公共记录关联顺序损坏。");
        return snapshot.OrderBy(value => value.Sequence).Select(value => new WinningRecord
        {
            ActorId = value.ActorId, Round = value.Round, At = value.At,
            Name = value.Name, Key = value.OperationKey
        }).ToList();
    }

    /// <summary>重建候选的关联子实体，不复用旧子行编号，防止修改已确认公共快照。</summary>
    /// <param name="records">已校验且具有完整顺序的运行态记录。</param>
    /// <returns>Id为零且顺序明确的独立关联列表。</returns>
    private static ListSafe<FlippingFunWinnerInfo> WriteRecords(List<WinningRecord> records) =>
        records.Select((value, index) => new FlippingFunWinnerInfo
        {
            Id = 0, Sequence = index + 1L, ActorId = value.ActorId,
            Round = value.Round, At = value.At, Name = value.Name, OperationKey = value.Key
        }).ToListSafe();

    /// <summary>检查身份、中奖局、稳定凭据和时间顺序，拒绝损坏名单继续覆盖数据库。</summary>
    /// <param name="state">严格读取或准备提交的完整公共事实。</param>
    private static void Validate(State state)
    {
        if (state.Records is null || state.Pending is null || state.Records.Count > 15 ||
            state.Records.Concat(state.Pending).Any(value => value is null ||
                value.ActorId <= 0 || value.ActorId > BagHelper.MaximumExactInteger ||
                value.Round <= 0 || value.At <= 0 || string.IsNullOrEmpty(value.Name) ||
                string.IsNullOrEmpty(value.Key) || value.Key.Length > 80 ||
                !value.Key.StartsWith("flipping-fun:", StringComparison.Ordinal)) ||
            state.Pending.Select(value => value.ActorId).Distinct().Count() != state.Pending.Count ||
            state.Records.Concat(state.Pending).Select(value => value.Key).Distinct().Count() !=
                state.Records.Count + state.Pending.Count ||
            state.Records.Concat(state.Pending).Select(value => (value.ActorId, value.Round)).Distinct().Count() !=
                state.Records.Count + state.Pending.Count ||
            state.Records.Zip(state.Records.Skip(1)).Any(pair => pair.First.At < pair.Second.At))
            throw new InvalidDataException("翻翻乐公共中奖名单或待确认记录损坏。");
    }

    /// <summary>公共实体的运行态投影，不保存个人局数历史。</summary>
    internal sealed class State
    {
        /// <summary>全服已实际领取十五点奖励的最新十五条记录，同一角色不同中奖局各自保留。</summary>
        public List<WinningRecord> Records = [];
        /// <summary>角色行发奖前已持久化的预留，启动和冻结角色确认时恢复。</summary>
        public List<WinningRecord> Pending = [];
    }

    /// <summary>单次真实十五点中奖身份及跨实体提交凭据；时间供PB190直接展示。</summary>
    internal sealed class WinningRecord
    {
        /// <summary>准确角色标识，只用于去重和恢复，不发送账号数据。</summary>
        public long ActorId;
        /// <summary>该角色本次真实中奖局号。</summary>
        public long Round;
        /// <summary>本次领奖候选的Unix秒，作为PB190记录时间。</summary>
        public int At;
        /// <summary>本次领奖时的角色名。</summary>
        public string Name = "";
        /// <summary>与角色行LastPublicOperation一致的稳定预留键。</summary>
        public string Key = "";
    }
}
