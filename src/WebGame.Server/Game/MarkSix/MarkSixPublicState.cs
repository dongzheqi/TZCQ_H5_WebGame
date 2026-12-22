using System.Text.Json;

namespace WebGame.Server;

/// <summary>本服宝彩奖池、投注镜像、冻结开奖及角色行确认日志。</summary>
internal sealed partial class MarkSixPublicState
{
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };
    private readonly PublicStateStore<MarkSixPublicInfo> storage;
    private State state;

    /// <summary>从本服独立数据库实体恢复完整公共账本；失败不能重新摇号。</summary>
    /// <param name="serverId">账本所属单服编号。</param>
    public MarkSixPublicState(int serverId)
    {
        storage = new(serverId);
        state = FromEntity(storage.Load(() => ToEntity(new State())));
        Validate(state);
    }

    /// <summary>取得已发布对象，仅供当前持门调用链读取。</summary>
    /// <returns>不得直接修改的已提交公共事实。</returns>
    public State Read()
    {
        storage.EnsureAvailable();
        return Volatile.Read(ref state);
    }

    /// <summary>完整复制奖池和投注；JSON只用于内存深复制，不作为公共持久化格式。</summary>
    /// <returns>独立公共候选。</returns>
    public State Copy() => JsonSerializer.Deserialize<State>(JsonSerializer.Serialize(Read(), Options), Options)!;

    /// <summary>验证后保存独立关联实体图，完整读回及发布确认成功后才替换内存。</summary>
    /// <param name="candidate">调用方已持公共门的完整候选。</param>
    public void Save(State candidate)
    {
        Validate(candidate);
        // 所有数据库主键重新分配，未完整发布的子表草稿不能覆盖旧权威账本。
        storage.Save(ToEntity(candidate));
        Volatile.Write(ref state, candidate);
    }

    /// <summary>由周期存档将最新公共账本写回数据库。</summary>
    public void Flush() => storage.Flush();

    /// <summary>依据权威角色行确认预留；角色扣物未提交时只撤销镜像候选。</summary>
    /// <param name="role">已提交或从数据库重新读取的角色，不能传未保存候选。</param>
    public void Resolve(RoleInfo role)
    {
        PendingOperation? pending = Read().Pending.SingleOrDefault(value => value.ActorId == role.ActorId);
        if (pending is null) return;
        State candidate = Copy();
        if (role.Game.MarkSix.LastPublicOperation == pending.Key)
        {
            Period period = candidate.Periods[pending.Draw];
            if (period.Settled)
                throw new InvalidDataException("宝彩未确认投注已被错误结算。");
            if (pending.Actor is not null)
                period.Actors[role.ActorId] = pending.Actor;
            long prior = candidate.Contributions.GetValueOrDefault(role.ActorId);
            if (pending.ContributionTotal < prior)
                throw new InvalidDataException("宝彩奖池贡献发生回退。");
            // 贡献总账来自已保存角色，重复恢复不会再次累加同一笔福利。
            period.Pool = checked(period.Pool + pending.ContributionTotal - prior);
            candidate.Contributions[role.ActorId] = pending.ContributionTotal;
        }
        candidate.Pending.RemoveAll(value => value.Key == pending.Key);
        Save(candidate);
    }

    /// <summary>校验公共金额守恒、开奖号码和未决操作，拒绝带损坏事实继续发奖。</summary>
    /// <param name="value">读取或待提交的账本。</param>
    private static void Validate(State value)
    {
        if (value.CurrentDraw < 0 || value.Periods is null || value.Pending is null || value.Contributions is null ||
            value.CurrentDraw > 0 && !value.Periods.ContainsKey(value.CurrentDraw) ||
            value.Pending.Any(operation => operation is null) ||
            value.Pending.Select(operation => operation.ActorId).Distinct().Count() != value.Pending.Count ||
            value.Contributions.Any(pair => pair.Key <= 0 || pair.Value < 0 ||
                pair.Value > BagHelper.MaximumExactInteger) ||
            value.Pending.Any(operation => operation.ActorId <= 0 ||
                string.IsNullOrEmpty(operation.Key) ||
                operation.Draw != value.CurrentDraw || !value.Periods.ContainsKey(operation.Draw) ||
                operation.ContributionTotal < 0 || operation.ContributionTotal > BagHelper.MaximumExactInteger ||
                operation.Actor is not null && !ValidActor(operation.Actor)))
            throw new InvalidDataException("宝彩公共账本或待确认日志损坏。");
        foreach ((int draw, Period period) in value.Periods)
        {
            if (draw <= 0 || period is null || period.StartAt <= 0 || period.DrawAt <= period.StartAt ||
                period.DrawAt > int.MaxValue || period.Pool < 0 || period.Pool > BagHelper.MaximumExactInteger ||
                period.SystemTopUp < 0 || period.SystemTopUp > BagHelper.MaximumExactInteger ||
                period.Carry < 0 || period.Carry > BagHelper.MaximumExactInteger ||
                period.Actors is null || period.Prizes is null || period.Numbers is null ||
                period.Actors.Any(pair => pair.Key <= 0 || !ValidActor(pair.Value)) ||
                period.Prizes.Any(pair => !period.Actors.ContainsKey(pair.Key) || pair.Value is null ||
                    pair.Value.Count != period.Actors[pair.Key].Bets.Count ||
                    pair.Value.Any(prize => prize is null || prize.Hit is < 0 or > 4 || prize.Lingfu < 0 ||
                        prize.Lingfu > BagHelper.MaximumExactInteger || prize.Rewards is null ||
                        prize.Rewards.Any(reward => reward.Count <= 0))))
                throw new InvalidDataException("宝彩公共期次损坏。");
            if (period.Settled && (period.Numbers.Length != 4 ||
                period.Numbers.Any(number => number is < 0 or > 9) ||
                period.Prizes.Count != period.Actors.Count ||
                checked(period.Prizes.Values.SelectMany(prizes => prizes).Sum(prize => prize.Lingfu) + period.Carry) !=
                checked(period.Pool + period.SystemTopUp)))
                throw new InvalidDataException("宝彩冻结开奖或奖池守恒无效。");
            if (!period.Settled && (period.Numbers.Length != 0 || period.Prizes.Count != 0 ||
                period.SystemTopUp != 0 || period.Carry != 0))
                throw new InvalidDataException("宝彩未开奖期含不合法的冻结奖金。");
        }
    }

    /// <summary>校验镜像角色身份和冻结投注，身份只用作历史列表展示。</summary>
    /// <param name="actor">原子预留中记录的角色。</param><returns>身份和所有投注均有效。</returns>
    private static bool ValidActor(Actor actor) => actor is not null && actor.Name is not null &&
        actor.Level > 0 && actor.Job > 0 && actor.Rebirth >= 0 && actor.Ascension >= 0 &&
        actor.Bets is not null && actor.Bets.All(MarkSixBetInfo.IsValid);

    /// <summary>本服公共账本的运行态投影，保存时转换为显式关联实体。</summary>
    internal sealed class State
    {
        /// <summary>当前接受投注或等待开奖的期次。</summary>
        public int CurrentDraw;
        /// <summary>已开奖和当前期的永久冻结账本。</summary>
        public Dictionary<int, Period> Periods = [];
        /// <summary>角色总贡献镜像，按已保存角色行确认。</summary>
        public Dictionary<long, long> Contributions = [];
        /// <summary>落角色行前的预留，存在时不得跨过开奖边界。</summary>
        public List<PendingOperation> Pending = [];
    }

    /// <summary>一期固定边界和完整开奖事实。</summary>
    internal sealed class Period
    {
        /// <summary>投注开放秒。</summary>
        public long StartAt;
        /// <summary>08:00开奖秒，前600秒停止投注。</summary>
        public long DrawAt;
        /// <summary>初始投放、上期结转与已确认贡献的合计。</summary>
        public long Pool;
        /// <summary>开奖时为覆盖固定奖金和每注头奖保底而明确追加的系统补池。</summary>
        public long SystemTopUp;
        /// <summary>开奖是否已经冻结，重启不得重摇。</summary>
        public bool Settled;
        /// <summary>冻结的四位中奖数字。</summary>
        public int[] Numbers = [];
        /// <summary>未分配整数余数和封顶结余，转入下一期。</summary>
        public long Carry;
        /// <summary>只镜像角色行确认的真实下注。</summary>
        public Dictionary<long, Actor> Actors = [];
        /// <summary>按角色和投注顺序冻结的奖金与实物，领取时不重读奖励表。</summary>
        public Dictionary<long, List<Prize>> Prizes = [];
    }

    /// <summary>投注镜像及历史展示需要的角色信息。</summary>
    internal sealed class Actor
    {
        /// <summary>投注时角色名。</summary>
        public string Name = "";
        /// <summary>投注时显示等级。</summary>
        public int Level;
        /// <summary>投注时基础职业。</summary>
        public int Job;
        /// <summary>投注时合计转生。</summary>
        public int Rebirth;
        /// <summary>投注时飞升等级。</summary>
        public int Ascension;
        /// <summary>本期全部已确认投注。</summary>
        public List<MarkSixBetInfo> Bets = [];
    }

    /// <summary>单注冻结奖励，灵符与实物分开计量以校验奖池守恒。</summary>
    internal sealed class Prize
    {
        /// <summary>对应位置命中数。</summary>
        public int Hit;
        /// <summary>本注灵符奖金。</summary>
        public long Lingfu;
        /// <summary>中奖档位的非奖池固定实物。</summary>
        public List<RewardInfo> Rewards = [];
    }

    /// <summary>公共实体先保存日志，随后角色行同写LastPublicOperation确认本操作。</summary>
    internal sealed class PendingOperation
    {
        /// <summary>精确角色标识。</summary>
        public long ActorId;
        /// <summary>同角色行保存的唯一键。</summary>
        public string Key = "";
        /// <summary>预留所属当前公共期。</summary>
        public int Draw;
        /// <summary>候选贡献累计，不是可重复叠加的差值。</summary>
        public long ContributionTotal;
        /// <summary>本次有下注变化时的完整角色投注镜像。</summary>
        public Actor? Actor;
    }
}
