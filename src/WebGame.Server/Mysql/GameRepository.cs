using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using MySql.Data.MySqlClient;
using Newtonsoft.Json;

namespace WebGame.Server;

/// <summary>保留参数化身份认证，将全部玩家玩法JSON与基础字段保存到同一RoleInfo记录。</summary>
public sealed partial class GameRepository : IDisposable
{
    private const int PasswordIterations = 120000;
    private const string AccountTable = "LocalAccount";
    private const string RoleTable = "RoleInfo";
    private readonly ServerSettings _settings;
    private readonly GameConfig _config;
    private bool _initialized;
    private bool _disposed;
    private bool _ownsPool;
    private static readonly FieldInfo[] RoleFields = typeof(RoleInfo)
        .GetFields(BindingFlags.Public | BindingFlags.Instance)
        .Where(field => field.GetCustomAttribute<IgnoreFieldMysqlAttribute>() == null).ToArray();
    private static readonly string RoleColumnList = string.Join(",", RoleFields.Select(field => $"`{field.Name}`"));
    private static readonly FieldInfo[] MutableRoleFields = RoleFields.Where(field => field.Name is not nameof(RoleInfo.Id)
        and not nameof(RoleInfo.ActorId) and not nameof(RoleInfo.AccountId)
        and not nameof(RoleInfo.ServerId) and not nameof(RoleInfo.Slot)
        and not nameof(RoleInfo.Name) and not nameof(RoleInfo.CreatedAt)).ToArray();
    private static readonly string RoleUpdateSet = string.Join(",",
        MutableRoleFields.Select(field => $"`{field.Name}`=@{field.Name}"));

    /// <summary>账号认证记录，不将派生口令信息放入游戏角色对象。</summary>
    private sealed class AccountRecord
    {
        public int Id;
        public string AccountKey = "";
        public byte[] PasswordSalt = [];
        public byte[] PasswordHash = [];
        public int PasswordIterations;
        public long CreatedAt;
        public long LastLoginAt;
    }

    /// <summary>记录配置；构造时不打开数据库。</summary>
    /// <param name="settings">已读取的启动配置。</param>
    /// <param name="config">固定客户端配置。</param>
    public GameRepository(ServerSettings settings, GameConfig config)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>连接现有数据库，建立角色聚合及公共玩法实体表，保留现有身份唯一约束。</summary>
    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized)
            throw new InvalidOperationException("角色存储已经初始化。");
        try
        {
            MySqlConnectionPool.Initialize(_settings);
            _ownsPool = true;
            // 同一窗口重复开服时重新读取字段映射，角色与公共玩法使用各自的权威主行。
            MysqlHelpers.ClearAllCaches();
            MysqlHelpers.EnsureEntityTable<AccountRecord>(AccountTable);
            MysqlHelpers.EnsureEntityTable<RoleInfo>(RoleTable);
            MysqlHelpers.EnsureEntityTable<OfflineHangupInfo>(OfflineHangupTable);
            EnsurePublicStateTables();
            WithConnection(connection =>
            {
                EnsureTransactionalTable(connection, AccountTable);
                EnsureTransactionalTable(connection, RoleTable);
                EnsureTransactionalTable(connection, OfflineHangupTable);
                EnsureUniqueIndex(connection, OfflineHangupTable, "UX_OfflineHangup_Account",
                    ["ServerId", "AccountId"]);
                // 通用字符串列默认255字符，玩家JSON需要完整文本列，身份列保持索引长度限制。
                EnsureStateJsonColumn(connection);
                EnsureIdentityColumnLength(connection, AccountTable, "AccountKey", 32);
                EnsureIdentityColumnLength(connection, RoleTable, "Name", 12);
                EnsureUniqueIndex(connection, AccountTable, "UX_LocalAccount_Key", ["AccountKey"]);
                EnsureUniqueIndex(connection, RoleTable, "UX_RoleInfo_Actor", ["ActorId"]);
                EnsureUniqueIndex(connection, RoleTable, "UX_RoleInfo_Slot", ["AccountId", "ServerId", "Slot"]);
                EnsureUniqueIndex(connection, RoleTable, "UX_RoleInfo_Name", ["ServerId", "Name"]);
                using var invalid = new MySqlCommand(
                    $"SELECT `Id` FROM `{RoleTable}` WHERE `StateJson` IS NULL OR `StateJson`='' LIMIT 1",
                    connection);
                if (invalid.ExecuteScalar() is not null)
                    throw new InvalidDataException("角色JSON存档缺失，请手动清空旧表后重新启动；程序不自动迁移或补空背包。");
                return true;
            }, requireInitialized: false);
            _initialized = true;
        }
        catch
        {
            if (_ownsPool)
            {
                MySqlConnectionPool.Dispose();
                _ownsPool = false;
            }
            throw;
        }
    }

    /// <summary>查询并验证本地账号；仅不存在时尝试注册，避免普通登录消耗自增编号。</summary>
    /// <param name="account">本地账号，3至32个ASCII字母、数字或._-。</param>
    /// <param name="password">原始口令，仅用于派生和恒定时间比对，不写日志。</param>
    /// <returns>不包含认证秘密的已登录账号。</returns>
    public Account LoginOrRegister(string account, string password)
    {
        EnsureReady();
        account = (account ?? "").Trim().ToLowerInvariant();
        // 统一账号大小写并拒绝格式异常，避免排序规则导致身份歧义。
        if (account.Length is < 3 or > 32 ||
            account.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '_' and not '-'))
            throw new ArgumentException("账号须为 3 至 32 个字母、数字或 ._-。");
        if (password == null || password.Length is < 6 or > 128)
            throw new ArgumentException("密码长度须为 6 至 128 个字符。");
        byte[] newSalt = [], newHash = [];
        Account? result = null;
        try
        {
            Mysql.ExecuteTransaction((connection, transaction) =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                bool exists;
                using (var check = new MySqlCommand(
                    $"SELECT `Id` FROM `{AccountTable}` WHERE `AccountKey`=@account", connection, transaction))
                {
                    check.Parameters.AddWithValue("@account", account);
                    exists = check.ExecuteScalar() is not null;
                }
                // 只有真正不存在才插入，重复登录不以试插入探测账号。
                if (!exists)
                {
                    // 普通登录只验证一次已有哈希，只有真实注册才派生新认证数据。
                    newSalt = RandomNumberGenerator.GetBytes(16);
                    newHash = Rfc2898DeriveBytes.Pbkdf2(password, newSalt, PasswordIterations,
                        HashAlgorithmName.SHA256, 32);
                    using var insert = new MySqlCommand(
                        $"INSERT INTO `{AccountTable}` (`AccountKey`,`PasswordSalt`,`PasswordHash`," +
                        "`PasswordIterations`,`CreatedAt`,`LastLoginAt`) VALUES " +
                        "(@account,@salt,@hash,@iterations,@now,@now) " +
                        "ON DUPLICATE KEY UPDATE `Id`=LAST_INSERT_ID(`Id`)", connection, transaction);
                    insert.Parameters.AddWithValue("@account", account);
                    insert.Parameters.AddWithValue("@salt", newSalt);
                    insert.Parameters.AddWithValue("@hash", newHash);
                    insert.Parameters.AddWithValue("@iterations", PasswordIterations);
                    insert.Parameters.AddWithValue("@now", now);
                    insert.ExecuteNonQuery();
                }
                byte[] storedSalt;
                byte[] storedHash;
                int iterations;
                using (var select = new MySqlCommand(
                    $"SELECT `Id`,`AccountKey`,`PasswordSalt`,`PasswordHash`,`PasswordIterations`," +
                    $"`CreatedAt` FROM `{AccountTable}` WHERE `AccountKey`=@account FOR UPDATE",
                    connection, transaction))
                {
                    select.Parameters.AddWithValue("@account", account);
                    using MySqlDataReader reader = select.ExecuteReader();
                    if (!reader.Read())
                        throw new InvalidDataException("无法读取本地账号。");
                    storedSalt = (byte[])reader["PasswordSalt"];
                    storedHash = (byte[])reader["PasswordHash"];
                    iterations = Convert.ToInt32(reader["PasswordIterations"], CultureInfo.InvariantCulture);
                    result = new Account
                    {
                        Id = Convert.ToInt32(reader["Id"], CultureInfo.InvariantCulture),
                        AccountKey = reader.GetString("AccountKey"),
                        CreatedAt = Convert.ToInt64(reader["CreatedAt"], CultureInfo.InvariantCulture),
                        LastLoginAt = now
                    };
                }
                // 认证数据异常时拒绝登录，不能降级为默认口令或内存账号。
                if (storedSalt.Length != 16 || storedHash.Length != 32 ||
                    iterations is < 100000 or > 1000000)
                    throw new InvalidDataException("账号认证数据异常。");
                // 并发注册可能由另一请求抢先插入，仅盐值确实一致时复用本次新哈希。
                byte[] candidate = newHash.Length == 32 && iterations == PasswordIterations &&
                    storedSalt.AsSpan().SequenceEqual(newSalt)
                    ? newHash.ToArray()
                    : Rfc2898DeriveBytes.Pbkdf2(password, storedSalt, iterations, HashAlgorithmName.SHA256, 32);
                try
                {
                    if (!CryptographicOperations.FixedTimeEquals(candidate, storedHash))
                        throw new UnauthorizedAccessException("账号或密码不正确。");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(candidate);
                }
                using var update = new MySqlCommand(
                    $"UPDATE `{AccountTable}` SET `LastLoginAt`=@now WHERE `Id`=@id",
                    connection, transaction);
                update.Parameters.AddWithValue("@now", now);
                update.Parameters.AddWithValue("@id", result.Id);
                update.ExecuteNonQuery();
                return true;
            });
            return result ?? throw new InvalidOperationException("账号认证没有完成。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(newHash);
        }
    }

    /// <summary>在同一角色行中读取基础字段和JSON，恢复包含物品、余额与任务的完整状态。</summary>
    /// <param name="accountId">已认证的账号数据库主键。</param>
    /// <param name="serverId">当前进程区服编号。</param>
    /// <returns>按槽位排序的零至两个角色；读取失败不返回伪造空列表。</returns>
    public List<RoleInfo> GetRoles(int accountId, int serverId)
    {
        EnsureReady();
        ValidateOwner(accountId, serverId);
        return WithConnection(connection =>
        {
            using var command = new MySqlCommand(
                $"SELECT {RoleColumnList} FROM `{RoleTable}` WHERE `AccountId`=@account " +
                "AND `ServerId`=@server ORDER BY `Slot`", connection);
            command.Parameters.AddWithValue("@account", accountId);
            command.Parameters.AddWithValue("@server", serverId);
            List<RoleInfo> result = [];
            using MySqlDataReader reader = command.ExecuteReader();
            while (reader.Read())
                result.Add(ReadRole(reader));
            if (result.Count > 2 || result.Select(role => role.Slot).Distinct().Count() != result.Count)
                throw new InvalidDataException("角色槽存档异常。");
            return result;
        });
    }

    /// <summary>公共启动恢复时锁定准确角色行，等待旧不明写入落定，不使用在线脏缓存或普通快照。</summary>
    /// <param name="actorId">公共恢复日志内的角色标识。</param><param name="serverId">本服编号。</param>
    /// <returns>数据库确认的完整角色；缺失角色明确报错而非撤销可能已扣费的操作。</returns>
    internal RoleInfo GetRoleForRecovery(long actorId, int serverId)
    {
        EnsureReady();
        if (actorId <= 0 || serverId <= 0) throw new InvalidDataException("恢复角色标识无效。");
        return WithConnection(connection =>
        {
            using MySqlTransaction transaction = connection.BeginTransaction();
            // 与ConfirmSave采用相同行锁语义，迟到提交未落定时不能先撤销公共预留。
            using MySqlCommand command = new(
                $"SELECT {RoleColumnList} FROM `{RoleTable}` WHERE `ActorId`=@actor AND `ServerId`=@server FOR UPDATE",
                connection, transaction);
            command.Parameters.AddWithValue("@actor", actorId);
            command.Parameters.AddWithValue("@server", serverId);
            RoleInfo role;
            using (MySqlDataReader reader = command.ExecuteReader())
            {
                if (!reader.Read()) throw new InvalidDataException("公共提交对应角色不存在，无法确认扣费。");
                role = ReadRole(reader);
                if (reader.Read()) throw new InvalidDataException("公共提交对应角色不唯一。");
            }
            transaction.Commit();
            return role;
        });
    }

    /// <summary>读取本服全部已持久化角色供玩法排行使用，包含离线角色，不访问账号凭据。</summary>
    /// <param name="serverId">当前配置的本服编号。</param>
    /// <returns>完整且互相独立的角色快照；读取失败保持异常，不降级为空榜。</returns>
    internal List<RoleInfo> GetRankingRoles(int serverId)
    {
        EnsureReady();
        if (serverId != _settings.ServerId)
            throw new UnauthorizedAccessException("排行区服无效。");
        return WithConnection(connection =>
        {
            using MySqlCommand command = new(
                $"SELECT {RoleColumnList} FROM `{RoleTable}` WHERE `ServerId`=@server ORDER BY `ActorId`",
                connection);
            command.Parameters.AddWithValue("@server", serverId);
            List<RoleInfo> result = [];
            using MySqlDataReader reader = command.ExecuteReader();
            while (reader.Read())
                result.Add(ReadRole(reader));
            return result;
        });
    }

    /// <summary>在账号行锁和唯一索引保护下创建角色，基础字段与新手玩法JSON在同一身份事务中保存。</summary>
    /// <param name="accountId">已认证的账号数据库主键。</param>
    /// <param name="serverId">目标区服。</param>
    /// <param name="name">规范化后2至12个字符的角色姓名。</param>
    /// <param name="job">职业，1至3。</param>
    /// <param name="sex">性别，0或1。</param>
    /// <returns>已保存完整出生状态的角色。</returns>
    public RoleInfo CreateRole(int accountId, int serverId, string name, int job, int sex)
    {
        EnsureReady();
        ValidateOwner(accountId, serverId);
        name = (name ?? "").Trim().Normalize(NormalizationForm.FormC);
        if (name.Length is < 2 or > 12 || name.Any(c => !char.IsLetterOrDigit(c)))
            throw new ArgumentException("角色名称须为 2 至 12 个文字或数字。");
        if (job is < 1 or > 3 || sex is < 0 or > 1)
            throw new ArgumentException("职业或性别无效。");
        RoleInfo? created = null;
        try
        {
            Mysql.ExecuteTransaction((connection, transaction) =>
            {
                // 同账号建角串行化，唯一索引同时保护角色名和两个角色槽。
                using (var account = new MySqlCommand(
                    $"SELECT `Id` FROM `{AccountTable}` WHERE `Id`=@account FOR UPDATE", connection, transaction))
                {
                    account.Parameters.AddWithValue("@account", accountId);
                    if (account.ExecuteScalar() is null)
                        throw new UnauthorizedAccessException("账号不存在。");
                }
                HashSet<int> occupied = [];
                using (var query = new MySqlCommand(
                    $"SELECT `Slot` FROM `{RoleTable}` WHERE `AccountId`=@account AND `ServerId`=@server",
                    connection, transaction))
                {
                    query.Parameters.AddWithValue("@account", accountId);
                    query.Parameters.AddWithValue("@server", serverId);
                    using MySqlDataReader reader = query.ExecuteReader();
                    while (reader.Read())
                        occupied.Add(reader.GetInt32(0));
                }
                int slot = !occupied.Contains(0) ? 0 : !occupied.Contains(1) ? 1 : -1;
                if (slot < 0)
                    throw new RoleCreationException(-11, "两个角色槽已满。");
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                created = new RoleInfo
                {
                    AccountId = accountId, ServerId = serverId, Slot = slot, Name = name,
                    Job = job, Sex = sex, MapId = _config.SceneId, InstanceId = _config.InstanceId,
                    X = _config.BornX, Y = _config.BornY, CreatedAt = now, LastLoginAt = now
                };
                GameplayEventHelper.Refresh(created, _config);
                RoleAttrHelper.Recalculate(created, _config);
                created.Hp = created.HpMax;
                created.Mp = created.MpMax;
                created.StateJson = SerializeGameState(created.Game);
                FieldInfo[] insertFields = RoleFields.Where(field => field.Name != nameof(RoleInfo.Id)).ToArray();
                string columns = string.Join(",", insertFields.Select(field => $"`{field.Name}`"));
                string parameters = string.Join(",", insertFields.Select(field => $"@{field.Name}"));
                using (var insert = new MySqlCommand(
                    $"INSERT INTO `{RoleTable}` ({columns}) VALUES ({parameters})", connection, transaction))
                {
                    AddRoleParameters(insert, created, insertFields);
                    // 取得数据库主键后再分配协议标识，临时NULL不占用唯一键。
                    insert.Parameters["@ActorId"].Value = DBNull.Value;
                    if (insert.ExecuteNonQuery() != 1 || insert.LastInsertedId is <= 0 or > int.MaxValue)
                        throw new InvalidOperationException("角色创建未完成。");
                    created.Id = (int)insert.LastInsertedId;
                    created.ActorId = created.Id;
                    created.Game.NextItemUid = (created.ActorId << 22) + 1;
                }
                // 新手物品使用角色独占UID区间，最终血蓝与JSON一起回写同一角色行。
                NewRoleHelper.Initialize(created, _config);
                ValidateGameState(created.Game);
                ValidateItemNamespace(created);
                created.StateJson = SerializeGameState(created.Game);
                FieldInfo[] updateFields = RoleFields.Where(field => field.Name != nameof(RoleInfo.Id)).ToArray();
                using var identify = new MySqlCommand(
                    $"UPDATE `{RoleTable}` SET {string.Join(",", updateFields.Select(field => $"`{field.Name}`=@{field.Name}"))} " +
                    "WHERE `Id`=@Id", connection, transaction);
                AddRoleParameters(identify, created, updateFields);
                identify.Parameters.AddWithValue("@Id", created.Id);
                if (identify.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("角色编号或新手状态保存未完成。");
                return true;
            });
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            throw new RoleCreationException(-4, "角色名称已被使用。", ex);
        }
        return created ?? throw new InvalidOperationException("角色创建没有完成。");
    }

    /// <summary>保存角色基础字段和包含全部玩家子项的JSON，不新增数据库版本或多表事务机制。</summary>
    /// <param name="role">由账号门串行保护的完整角色快照。</param>
    public void SaveRole(RoleInfo role)
    {
        ArgumentNullException.ThrowIfNull(role);
        Exception? error = SaveRoles([role])[0].Error;
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    /// <summary>在同一连接租约内依次保存独立角色，保留调用方已有的批次结果接口。</summary>
    /// <param name="snapshots">不重复的完整角色快照，调用方保持账号保存串行。</param>
    /// <returns>与输入同序的角色及保存异常；不引入数据库版本比较或事务结果判断。</returns>
    public IReadOnlyList<(RoleInfo Role, Exception? Error)> SaveRoles(IReadOnlyList<RoleInfo> snapshots)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(snapshots);
        if (snapshots.Any(role => role is null) ||
            snapshots.Select(role => role.ActorId).Distinct().Count() != snapshots.Count)
            throw new ArgumentException("批量保存快照不能为空或包含重复角色。", nameof(snapshots));
        List<(RoleInfo Role, Exception? Error)> results = new(snapshots.Count);
        if (snapshots.Count == 0)
            return results;
        try
        {
            WithConnection(connection =>
            {
                foreach (RoleInfo role in snapshots)
                {
                    try
                    {
                        SaveRoleOnConnection(connection, role);
                        results.Add((role, null));
                    }
                    catch (Exception ex)
                    {
                        results.Add((role, ex));
                    }
                }
                return true;
            });
        }
        catch (Exception ex)
        {
            // 租借失败时保留未保存状态；连接释放异常也不能静默报告本批全部成功。
            for (int index = 0; index < results.Count; index++)
                if (results[index].Error is null)
                    results[index] = (results[index].Role, ex);
            for (int index = results.Count; index < snapshots.Count; index++)
                results.Add((snapshots[index], ex));
        }
        return results;
    }

    /// <summary>单条参数化UPDATE同时保存基础字段与玩法JSON，余额也属于该JSON唯一来源。</summary>
    /// <param name="connection">当前批次租借的数据库连接。</param>
    /// <param name="role">经过账号串行门保护的独立角色快照。</param>
    /// <param name="transaction">离线登记与角色行共同提交时使用的同连接事务。</param>
    private void SaveRoleOnConnection(MySqlConnection connection, RoleInfo role,
        MySqlTransaction? transaction = null)
    {
        ValidateOwner(role.AccountId, role.ServerId);
        if (role.Id <= 0 || role.ActorId != role.Id || role.Slot is < 0 or > 1 ||
            role.Level < 1 || role.MapId <= 0 || role.InstanceId <= 0 ||
            role.X < 0 || role.Y < 0 || role.HpMax < 1 || role.MpMax < 0 ||
            role.HpMax > BagHelper.MaximumExactInteger || role.MpMax > BagHelper.MaximumExactInteger ||
            role.Hp < 0 || role.Hp > role.HpMax || role.Mp < 0 || role.Mp > role.MpMax)
            throw new InvalidDataException("角色快照字段无效。");
        ValidateGameState(role.Game);
        ValidateItemNamespace(role);
        BagHelper.Validate(role, _config);
        role.Game.OfflineHangup.Validate(role, _config);
        MailHelper.Validate(role, _config);
        CountryWarPassHelper.Validate(role, _config);
        role.StateJson = SerializeGameState(role.Game);
        using var command = new MySqlCommand(
            $"UPDATE `{RoleTable}` SET {RoleUpdateSet} " +
            "WHERE `Id`=@Id AND `AccountId`=@AccountId AND `ServerId`=@ServerId AND `ActorId`=@ActorId",
            connection, transaction);
        AddRoleParameters(command, role, MutableRoleFields);
        command.Parameters.AddWithValue("@Id", role.Id);
        command.Parameters.AddWithValue("@AccountId", role.AccountId);
        command.Parameters.AddWithValue("@ServerId", role.ServerId);
        command.Parameters.AddWithValue("@ActorId", role.ActorId);
        try
        {
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("角色存档不存在或身份已变化。");
        }
        catch (MySqlException ex) when (transaction is null && ex.Number is 0 or -1 or 1042 or 2006 or 2013)
        {
            // 自动提交UPDATE可能已落库但响应丢失，先冻结并重读，禁止直接重发经济候选。
            throw new SaveUncertainException(role, ex);
        }
    }

    /// <summary>锁定准确角色行，等待原不明提交落定后恢复权威JSON，不使用数据库版本比较。</summary>
    /// <param name="snapshot">需要重新读取的角色身份。</param>
    /// <returns>数据库中的完整角色状态。</returns>
    public RoleInfo ConfirmSave(RoleInfo snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateOwner(snapshot.AccountId, snapshot.ServerId);
        return WithConnection(connection =>
        {
            using MySqlTransaction transaction = connection.BeginTransaction();
            // 普通快照读可能早于迟到COMMIT；行锁必须等原写入提交或回滚后才能解除冻结。
            using MySqlCommand command = new(
                $"SELECT {string.Join(",", RoleFields.Select(field => $"`{field.Name}`"))} " +
                $"FROM `{RoleTable}` WHERE `Id`=@id AND `AccountId`=@account " +
                "AND `ServerId`=@server AND `ActorId`=@actor FOR UPDATE", connection, transaction);
            command.Parameters.AddWithValue("@id", snapshot.Id);
            command.Parameters.AddWithValue("@account", snapshot.AccountId);
            command.Parameters.AddWithValue("@server", snapshot.ServerId);
            command.Parameters.AddWithValue("@actor", snapshot.ActorId);
            RoleInfo confirmed;
            using (MySqlDataReader reader = command.ExecuteReader())
            {
                if (!reader.Read())
                    throw new InvalidDataException("无法重载角色，存档不存在或身份已变化。");
                confirmed = ReadRole(reader);
            }
            transaction.Commit();
            return confirmed;
        });
    }

    /// <summary>将通用映射产生的StateJson字符串列扩展为完整JSON文本列，不更改通用数据库模块。</summary>
    /// <param name="connection">初始化期间使用的连接。</param>
    private static void EnsureStateJsonColumn(MySqlConnection connection)
    {
        using var schema = new MySqlCommand(
            "SELECT DATA_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() " +
            "AND TABLE_NAME=@table AND COLUMN_NAME='StateJson'", connection);
        schema.Parameters.AddWithValue("@table", RoleTable);
        string? type = Convert.ToString(schema.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (type == "longtext")
            return;
        if (type != "varchar")
            throw new InvalidDataException("RoleInfo.StateJson列类型不符，请手动清空旧表后重新启动。");
        using var alter = new MySqlCommand(
            $"ALTER TABLE `{RoleTable}` MODIFY COLUMN `StateJson` LONGTEXT CHARACTER SET utf8mb4 NULL", connection);
        alter.ExecuteNonQuery();
    }

    /// <summary>序列化角色玩法事实和全部余额，派生属性不重复存储。</summary>
    /// <param name="state">角色玩法聚合。</param>
    /// <returns>写入RoleInfo.StateJson的完整玩法JSON。</returns>
    private static string SerializeGameState(RoleGameState state)
    {
        RoleGameState copy = state.Clone();
        copy.Attributes.Clear();
        return JsonConvert.SerializeObject(copy);
    }

    /// <summary>验证角色独占的物品编号区间，禁止跨角色复用UID。</summary>
    /// <param name="role">待读写的完整角色。</param>
    private static void ValidateItemNamespace(RoleInfo role)
    {
        long lower = role.ActorId << 22;
        long upper = (role.ActorId + 1L) << 22;
        if (role.Game.NextItemUid <= lower || role.Game.NextItemUid > upper ||
            role.Game.Items.Concat(role.Game.OfflineHangup.Items)
                .Any(item => item.Uid <= lower || item.Uid >= upper) ||
            role.Game.NextItemUid <= role.Game.OfflineHangup.Items.Select(item => item.Uid).DefaultIfEmpty(0).Max())
            throw new InvalidDataException("物品编号不在所属角色的独占区间。");
    }

    /// <summary>校验物品、余额与已支持玩家状态，不将格式异常降级成空背包。</summary>
    /// <param name="state">包含字典和集合的完整玩法状态。</param>
    private static void ValidateGameState(RoleGameState state)
    {
        if (state is null || state.BagCapacity < 1 || state.Items is null || state.Currencies is null ||
            state.Tasks is null || state.Claims is null || state.OpenSystems is null ||
            state.MedicineCooldownUntil is < 0 or > 253402300799999L ||
            state.CancelledSpecialAttributes is null || state.CancelledSpecialAttributes.Any(id => id != 528) ||
            state.Counters is null || state.Privileges is null || state.Skills is null || state.Buffs is null ||
            state.Recharge is null || state.Activities is null || state.Collection is null || state.Sponsor is null ||
            state.RedPackets is null || state.RedPacketActivities is null || state.MarkSix is null ||
            state.FlippingFun is null || state.FlyingSword is null || state.FiveElementsGift is null ||
            state.FortuneSign is null ||
            state.GrowthPills is null || state.PermanentItems is null || state.Dress is null ||
            state.Titles is null || state.DragonDungeons is null || state.AscensionRoad is null ||
            state.OfflineHangup is null || state.Mail is null || state.CountryWarPass is null ||
            state.SubJob is < 0 or > 3 || state.PkMode is not (1 or 2) ||
            state.GrowthPills.Any(pair => pair.Key <= 0 || pair.Value <= 0) ||
            state.Privileges.Any(pair => pair.Value is null || pair.Key != pair.Value.Id ||
                pair.Key <= 0 || !double.IsFinite(pair.Value.EndTime) ||
                pair.Value.EndTime <= 0 || pair.Value.Count < 0) ||
            state.Skills.Any(pair => pair.Value is null || pair.Key != pair.Value.Index ||
                pair.Key <= 0 || pair.Value.Level <= 0 || pair.Value.IsGod is not (0 or 1)) ||
            state.Items.Any(item => item is null || item.Uid <= 0 || item.Uid > 9007199254740991L ||
                item.Count <= 0 || item.ItemId <= 0 || item.EquipSlot < -1 || item.EquipSlot >= 0 && item.Count != 1) ||
            state.Items.Select(item => item.Uid).Distinct().Count() != state.Items.Count ||
            state.Items.Where(item => item.EquipSlot >= 0).GroupBy(item => item.EquipSlot).Any(group => group.Count() != 1) ||
            state.Items.Any(item => item.EquipSlot < 0 && item.Index < 1 ||
                item.EquipSlot >= 0 && item.Index != -1) ||
            state.Items.Where(item => item.EquipSlot < 0).GroupBy(item => (item.BagType, item.Index))
                .Any(group => group.Count() != 1) ||
            state.Currencies.Any(item => item is null || item.Type <= 0 || item.Amount < 0 || item.Amount > 9007199254740991L) ||
            state.Currencies.Select(item => item.Type).Distinct().Count() != state.Currencies.Count ||
            state.NextItemUid <= state.Items.Select(item => item.Uid).DefaultIfEmpty(0).Max())
            throw new InvalidDataException("角色玩法存档不满足物品、余额或归属约束。");
        // 各模块验证业务事实，不再用首版只允许技能1的限制拒绝合法成长和职业书。
        state.Activities.Validate();
        state.RedPackets.Validate();
        state.RedPacketActivities.Validate();
        state.MarkSix.Validate();
        state.FlippingFun.Validate();
        state.FiveElementsGift.Validate();
        state.FortuneSign.Validate();
        state.FlyingSword.Validate();
        state.Collection.Validate();
        state.Sponsor.Validate();
        state.Recharge.Validate();
        state.PermanentItems.Validate();
        state.Dress.Validate();
        state.Titles.Validate();
        state.DragonDungeons.Validate();
        state.AscensionRoad.Validate();
        state.PlatformRewards.Validate();
        state.FirstAchievements.Validate();
        state.CountryWar.Validate();
        state.Mail.Validate();
        state.CountryWarPass.Validate();
        BuffHelper.ValidateState(state);
    }

    /// <summary>保留身份事务所需的引擎要求，不自动修改已有表引擎。</summary>
    /// <param name="connection">初始化连接。</param>
    /// <param name="table">代码内固定表名。</param>
    private static void EnsureTransactionalTable(MySqlConnection connection, string table)
    {
        using var command = new MySqlCommand(
            "SELECT ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@table",
            connection);
        command.Parameters.AddWithValue("@table", table);
        string? engine = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (!string.Equals(engine, "InnoDB", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"数据表 {table} 必须使用 InnoDB 引擎。");
    }

    /// <summary>收紧身份列，兼容767字节索引限制且不截断已有数据。</summary>
    /// <param name="connection">初始化期间的连接。</param>
    /// <param name="table">代码内固定表名。</param>
    /// <param name="column">代码内固定身份列名。</param>
    /// <param name="length">业务输入允许的最大字符数。</param>
    private static void EnsureIdentityColumnLength(MySqlConnection connection, string table, string column, int length)
    {
        string collation;
        bool nullable;
        using (var schema = new MySqlCommand(
            "SELECT DATA_TYPE,CHARACTER_MAXIMUM_LENGTH,CHARACTER_SET_NAME,COLLATION_NAME," +
            "IS_NULLABLE,COLUMN_DEFAULT,EXTRA,COLUMN_COMMENT FROM information_schema.COLUMNS " +
            "WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@table AND COLUMN_NAME=@column", connection))
        {
            schema.Parameters.AddWithValue("@table", table);
            schema.Parameters.AddWithValue("@column", column);
            using MySqlDataReader reader = schema.ExecuteReader();
            if (!reader.Read() || reader.GetString(0) != "varchar" || reader.GetString(2) != "utf8mb4")
                throw new InvalidDataException($"数据列 {table}.{column} 必须为 utf8mb4 VARCHAR。");
            int currentLength = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
            if (currentLength == length)
                return;
            if (currentLength != 255 || !reader.IsDBNull(5) ||
                reader.GetString(6).Length != 0 || reader.GetString(7).Length != 0)
                throw new InvalidDataException($"数据列 {table}.{column} 结构不兼容，请确认后手动调整为 VARCHAR({length})。");
            collation = reader.GetString(3);
            nullable = reader.GetString(4) == "YES";
            if (collation.Length == 0 || collation.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                throw new InvalidDataException($"数据列 {table}.{column} 排序规则无效。");
        }
        using (var check = new MySqlCommand(
            $"SELECT `Id` FROM `{table}` WHERE CHAR_LENGTH(`{column}`)>@length LIMIT 1", connection))
        {
            check.Parameters.AddWithValue("@length", length);
            if (check.ExecuteScalar() is not null)
                throw new InvalidDataException($"数据列 {table}.{column} 存在超过 {length} 字符的历史数据，未修改列或截断数据。");
        }
        // 保留原排序规则与可空性，只收紧受业务限制的身份列。
        using var alter = new MySqlCommand(
            $"ALTER TABLE `{table}` MODIFY COLUMN `{column}` VARCHAR({length}) " +
            $"CHARACTER SET utf8mb4 COLLATE `{collation}` " +
            (nullable ? "NULL DEFAULT NULL" : "NOT NULL"), connection);
        alter.ExecuteNonQuery();
    }

    /// <summary>补齐身份唯一索引，已有索引必须具有完整且顺序一致的列。</summary>
    /// <param name="connection">初始化期间的连接。</param>
    /// <param name="table">代码内固定表名。</param>
    /// <param name="index">代码内固定索引名。</param>
    /// <param name="columns">代码内固定且有序的列名。</param>
    private static void EnsureUniqueIndex(MySqlConnection connection, string table, string index, string[] columns)
    {
        using var check = new MySqlCommand("SELECT COLUMN_NAME,NON_UNIQUE,SUB_PART,SEQ_IN_INDEX " +
            "FROM information_schema.STATISTICS " +
            "WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@table AND INDEX_NAME=@index ORDER BY SEQ_IN_INDEX",
            connection);
        check.Parameters.AddWithValue("@table", table);
        check.Parameters.AddWithValue("@index", index);
        List<string> existingColumns = [];
        bool exactIndex = true;
        using (MySqlDataReader reader = check.ExecuteReader())
        {
            while (reader.Read())
            {
                existingColumns.Add(reader.IsDBNull(0) ? "" : reader.GetString(0));
                exactIndex &= Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture) == 0 &&
                    reader.IsDBNull(2) &&
                    Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture) == existingColumns.Count;
            }
        }
        if (existingColumns.Count > 0)
        {
            if (!exactIndex || !existingColumns.SequenceEqual(columns, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"数据表 {table} 的索引 {index} 与身份约束不一致。");
            return;
        }
        using var create = new MySqlCommand(
            $"ALTER TABLE `{table}` ADD UNIQUE INDEX `{index}` ({string.Join(",", columns.Select(column => $"`{column}`"))})",
            connection);
        create.ExecuteNonQuery();
    }

    /// <summary>读取角色全部基础字段，并从同一行StateJson恢复玩法状态。</summary>
    /// <param name="reader">位于有效角色行的数据读取器。</param>
    /// <returns>完整角色状态；空JSON、非法JSON及损坏子项明确拒绝。</returns>
    private RoleInfo ReadRole(MySqlDataReader reader)
    {
        RoleInfo role = new();
        foreach (FieldInfo field in RoleFields)
        {
            object value = reader[field.Name];
            if (value is DBNull)
                throw new InvalidDataException($"角色存档字段 {field.Name} 为空，请检查存档或手动清库重建。");
            field.SetValue(role, Convert.ChangeType(value, field.FieldType, CultureInfo.InvariantCulture));
        }
        if (role.Id <= 0 || role.ActorId != role.Id || role.Slot is < 0 or > 1)
            throw new InvalidDataException("角色身份存档无效。");
        if (string.IsNullOrWhiteSpace(role.StateJson))
            throw new InvalidDataException("角色JSON存档缺失，请手动清空旧表后重新启动。");
        // 明确禁用类型名反序列化，存档内容只能恢复为声明的玩法模型。
        role.Game = JsonConvert.DeserializeObject<RoleGameState>(role.StateJson,
            new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None })
            ?? throw new InvalidDataException("角色玩法JSON为空。");
        ValidateGameState(role.Game);
        ValidateItemNamespace(role);
        BagHelper.Validate(role, _config);
        role.Game.OfflineHangup.Validate(role, _config);
        MailHelper.Validate(role, _config);
        CountryWarPassHelper.Validate(role, _config);
        return role;
    }

    /// <summary>为身份创建和角色保存添加数据库参数，不拼接客户端字符串。</summary>
    /// <param name="command">数据库写入命令。</param>
    /// <param name="role">待写入的角色。</param>
    /// <param name="fields">代码内筛选出的持久字段。</param>
    private static void AddRoleParameters(MySqlCommand command, RoleInfo role, IEnumerable<FieldInfo> fields)
    {
        foreach (FieldInfo field in fields)
            command.Parameters.AddWithValue($"@{field.Name}", field.GetValue(role) ?? DBNull.Value);
    }

    /// <summary>验证账号和区服边界，不接受客户端自行指定其他区服。</summary>
    /// <param name="accountId">已认证账号主键。</param>
    /// <param name="serverId">请求区服。</param>
    private void ValidateOwner(int accountId, int serverId)
    {
        if (accountId <= 0 || serverId != _settings.ServerId)
            throw new UnauthorizedAccessException("账号或区服无效。");
    }

    /// <summary>租借连接执行操作，结束后归还原有连接池。</summary>
    /// <typeparam name="T">操作结果类型。</typeparam>
    /// <param name="action">使用租借连接执行的操作。</param>
    /// <param name="requireInitialized">初始化阶段允许仓库尚未标记就绪。</param>
    /// <returns>操作返回值。</returns>
    private T WithConnection<T>(Func<MySqlConnection, T> action, bool requireInitialized = true)
    {
        if (requireInitialized)
            EnsureReady();
        MySqlConnection connection = MySqlConnectionPool.AcquireConnection();
        try
        {
            return action(connection);
        }
        finally
        {
            MySqlConnectionPool.ReleaseConnection(connection);
        }
    }

    /// <summary>阻止未启动、启动失败或已释放仓库继续执行业务。</summary>
    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
            throw new InvalidOperationException("数据库尚未完成初始化。");
    }

    /// <summary>在网络与保存工作结束后关闭连接池，支持重复释放。</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        if (_ownsPool)
        {
            MySqlConnectionPool.Dispose();
            _ownsPool = false;
        }
        _initialized = false;
        _disposed = true;
    }
}
