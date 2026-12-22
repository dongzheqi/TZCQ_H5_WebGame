using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace WebGame.Server;

/// <summary>公共关联图内存缓存与周期写回；玩法交互只更新缓存，数据库写入仅由周期时钟触发。</summary>
/// <typeparam name="T">具有公开字段、嵌套子类型和ListSafe成员的公共根实体。</typeparam>
internal sealed class PublicStateStore<T> where T : PublicStateInfo, new()
{
    private readonly int serverId;
    private readonly object dirtySync = new();
    private PublicStateCommitInfo? current;
    private T? dirty;
    private volatile bool unavailable;

    /// <summary>绑定区服，构造时不读写数据库。</summary>
    /// <param name="serverId">配置指定的单服编号。</param>
    public PublicStateStore(int serverId)
    {
        if (serverId <= 0) throw new ArgumentOutOfRangeException(nameof(serverId));
        this.serverId = serverId;
    }

    /// <summary>阻止发布结果不明后使用旧内存覆盖权威实体，须重启严格恢复。</summary>
    /// <exception cref="InvalidOperationException">前一次公共发布尚无法确认。</exception>
    public void EnsureAvailable()
    {
        if (unavailable)
            throw new InvalidOperationException($"公共实体 {typeof(T).Name} 提交待确认，请恢复数据库连接后重新开服。");
    }

    /// <summary>按发布指针一次查回完整关联图，只有严格确认无发布记录才初始化。</summary>
    /// <param name="createDefault">首次创建时生成主键均为零的默认实体图。</param>
    /// <returns>已经发布的完整公共实体。</returns>
    public T Load(Func<T> createDefault)
    {
        EnsureAvailable();
        PublicStateCommitInfo? head = QueryHead();
        if (head is null)
        {
            if (current is not null)
                throw new InvalidDataException($"公共实体 {typeof(T).Name} 发布记录丢失。");
            T initial = createDefault();
            Save(initial);
            return initial;
        }
        T graph = MysqlHelpers.QueryEntity<T>("`Id`=" + Number(head.SnapshotId), true).SingleOrDefault() ??
            throw new InvalidDataException($"公共实体 {typeof(T).Name} 已发布关联图缺失。");
        if (graph.ServerId != serverId || graph.CommitKey != head.CommitKey ||
            Convert.ToHexString(Digest(graph)) != head.GraphHash)
            throw new InvalidDataException($"公共实体 {typeof(T).Name} 发布凭据不匹配。");
        current = head;
        return graph;
    }

    /// <summary>校验候选并更新内存待写回快照；不在玩法交互中执行任何数据库操作。</summary>
    /// <param name="candidate">所有数据库主键均为零的独立候选，业务字段已经验证。</param>
    public void Save(T candidate)
    {
        EnsureAvailable();
        ValidateNewGraph(candidate);
        candidate.ServerId = serverId;
        candidate.CommitKey = Guid.NewGuid().ToString("N");
        // 只替换待写回引用，真正的数据库发布交由周期存档统一执行。
        lock (dirtySync)
            dirty = candidate;
    }

    /// <summary>由周期存档将最新公共候选写入数据库；失败保留待写快照供下轮重试。</summary>
    public void Flush()
    {
        EnsureAvailable();
        T? candidate;
        // 取出当前待写快照后释放锁，数据库写入期间不阻塞玩法线程更新公共缓存。
        lock (dirtySync)
            candidate = dirty;
        // 没有新的公共候选时本轮不写数据库。
        if (candidate is null)
            return;
        PublishToDatabase(candidate);
        // 只有期间没有产生更新候选时才清除待写标记，新候选留待下一轮周期存档。
        lock (dirtySync)
        {
            if (ReferenceEquals(dirty, candidate))
                dirty = null;
        }
    }

    /// <summary>先保存全新关联图并读回核验，再以简单实体发布指针，避免部分子表成为权威。</summary>
    /// <param name="candidate">所有数据库主键均为零的独立候选，业务字段已经验证。</param>
    private void PublishToDatabase(T candidate)
    {
        byte[] expected = Digest(candidate);
        Exception? failure = null;
        try { MysqlHelpers.SaveEntity(candidate); }
        catch (Exception ex) { failure = ex; }
        // SaveEntity跨子表不构成事务。独立新图失败只产生未发布草稿，原权威图保持完整。
        T? confirmed = MysqlHelpers.QueryEntity<T>(
            "`ServerId`=" + Number(serverId) + " AND `CommitKey`='" + candidate.CommitKey + "'", true)
            .SingleOrDefault();
        // 必须读回并校验完整关联图后才允许推进发布指针。
        if (confirmed is null || !Digest(confirmed).SequenceEqual(expected))
            throw new InvalidOperationException($"公共实体 {typeof(T).Name} 关联图保存不完整，未发布。", failure);
        // 先读取当前发布指针，重试上轮未确认的发布时更新原行而不是插入重复头记录。
        PublicStateCommitInfo? existing = QueryHead();
        string graphHash = Convert.ToHexString(expected);
        if (existing is not null && existing.SnapshotId == confirmed.Id &&
            existing.CommitKey == confirmed.CommitKey && existing.GraphHash == graphHash)
        {
            int previousSnapshot = current?.SnapshotId ?? 0;
            current = existing;
            // 上次发布已成功但回读失败时，补做旧图清理后再结束本轮写回。
            if (previousSnapshot > 0 && previousSnapshot != existing.SnapshotId)
                MysqlHelpers.DeleteEntity(new T { Id = previousSnapshot });
            return;
        }
        PublicStateCommitInfo next = new()
        {
            Id = existing?.Id ?? 0, ServerId = serverId, StateKind = typeof(T).Name,
            SnapshotId = confirmed.Id, CommitKey = confirmed.CommitKey,
            GraphHash = graphHash
        };
        failure = null;
        try { MysqlHelpers.SaveEntity(next); }
        catch (Exception ex) { failure = ex; }
        PublicStateCommitInfo? published;
        try { published = QueryHead(); }
        catch (Exception ex)
        {
            // 指针可能已经提交，保留待写快照下轮重试，不冻结仍在内存中的权威状态。
            throw new InvalidOperationException($"公共实体 {typeof(T).Name} 发布结果无法确认。", ex);
        }
        if (published is null || published.SnapshotId != next.SnapshotId ||
            published.CommitKey != next.CommitKey || published.GraphHash != next.GraphHash)
        {
            // 超时写入可能尚在数据库执行；保留待写快照供下轮重试，旧指针仍指向完整旧图。
            throw new InvalidOperationException($"公共实体 {typeof(T).Name} 发布未能确认。", failure);
        }
        int prior = current?.SnapshotId ?? 0;
        current = published;
        // 发布完成后旧图才允许级联回收；清理失败不会使新权威图失效。
        if (prior > 0 && prior != published.SnapshotId)
            MysqlHelpers.DeleteEntity(new T { Id = prior });
    }

    /// <summary>严格按受控区服和固定实体名查询发布指针，不拼接客户端文本。</summary>
    /// <returns>唯一发布记录；不存在返回null，重复或损坏直接失败。</returns>
    private PublicStateCommitInfo? QueryHead()
    {
        string kind = MysqlHelpers.EscapeSqlString(typeof(T).Name);
        List<PublicStateCommitInfo> rows = MysqlHelpers.QueryEntity<PublicStateCommitInfo>(
            "`ServerId`=" + Number(serverId) + " AND `StateKind`='" + kind + "'", true);
        if (rows.Count > 1)
            throw new InvalidDataException($"公共实体 {typeof(T).Name} 有重复发布记录。");
        PublicStateCommitInfo? head = rows.SingleOrDefault();
        if (head is not null && (head.Id <= 0 || head.ServerId != serverId ||
            head.StateKind != typeof(T).Name || head.SnapshotId <= 0 || string.IsNullOrEmpty(head.CommitKey) ||
            head.GraphHash is not { Length: 64 } || head.GraphHash.Any(character => !Uri.IsHexDigit(character))))
            throw new InvalidDataException($"公共实体 {typeof(T).Name} 发布记录损坏。");
        return head;
    }

    /// <summary>确认关联图全新且没有复用已发布子行，避免候选写入修改旧权威快照。</summary>
    /// <param name="value">待保存的根或关联子对象。</param>
    private static void ValidateNewGraph(object? value)
    {
        if (value is null || value is string || value.GetType().IsValueType) return;
        if (value is IEnumerable list)
        {
            foreach (object? item in list) ValidateNewGraph(item);
            return;
        }
        foreach (FieldInfo field in StoredFields(value.GetType()))
        {
            object? item = field.GetValue(value);
            if (field.Name == "Id")
            {
                if (item is not int id || id != 0)
                    throw new InvalidOperationException("公共候选必须重建独立的关联实体编号。");
            }
            else ValidateNewGraph(item);
        }
    }

    /// <summary>对已映射字段计算结构摘要，忽略数据库主键；列表顺序由显式Sequence字段承载。</summary>
    /// <param name="value">候选或数据库回读对象。</param>
    /// <returns>完整实体图摘要，仅用于内存校验，不保存序列化正文。</returns>
    private static byte[] Digest(object? value)
    {
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true))
        {
            if (value is null) writer.Write("null");
            else if (value is string text)
            {
                writer.Write("string");
                writer.Write(text);
            }
            else if (value is IEnumerable list)
            {
                // 数据库不承诺查询行顺序，按子项摘要比较集合，Sequence仍参与子项摘要。
                string[] entries = list.Cast<object?>().Select(item => Convert.ToHexString(Digest(item)))
                    .Order(StringComparer.Ordinal).ToArray();
                writer.Write(entries.Length);
                foreach (string entry in entries) writer.Write(entry);
            }
            else if (value.GetType().IsValueType)
            {
                writer.Write(value.GetType().FullName!);
                writer.Write(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
            }
            else
                foreach (FieldInfo field in StoredFields(value.GetType()).Where(field => field.Name != "Id"))
                {
                    writer.Write(field.Name);
                    writer.Write(Digest(field.GetValue(value)));
                }
        }
        return SHA256.HashData(stream.ToArray());
    }

    /// <summary>沿用实体工具的公开字段及忽略标记约定。</summary>
    /// <param name="type">根或关联类型。</param>
    /// <returns>按名称稳定排序的持久化字段。</returns>
    private static IEnumerable<FieldInfo> StoredFields(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Where(field => field.GetCustomAttribute<IgnoreFieldMysqlAttribute>() is null)
            .OrderBy(field => field.Name, StringComparer.Ordinal);

    /// <summary>将内部整型标识转换为不受区域格式影响的查询条件。</summary>
    /// <param name="value">区服或数据库主键。</param>
    /// <returns>十进制数字。</returns>
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
