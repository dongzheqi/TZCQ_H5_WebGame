using System.Globalization;
using System.Net;

namespace WebGame.Server;

/// <summary>保存本地首阶段服务端所需配置，不主动连接数据库。</summary>
public sealed class ServerSettings
{
    public string ListenIP { get; private set; } = "127.0.0.1";
    public int Port { get; private set; } = 18080;
    public int ServerId { get; private set; } = 1;
    public string ServerName { get; private set; } = "本地一区";
    /// <summary>攻城、行会及赛季使用的全服开服时间，按UTC+8日界计算，其他玩法使用角色建角时间。</summary>
    public DateTimeOffset OpenTime { get; private set; }
    public string CaptureRoot { get; private set; } = "";
    public string ConfigRoot { get; private set; } = "";
    public string ResourceIndexPath { get; private set; } = "";
    /// <summary>本次导入生成的客户端快照路径，缺省与资源清单同目录。</summary>
    public string ClientSnapshotPath { get; private set; } = "";
    /// <summary>本次导入锁定的客户端版本、协议摘要与钉住资源，由 Load 赋值。</summary>
    public ClientSnapshot Client { get; private set; } = null!;
    /// <summary>官方静态资源站根地址，导入采集数据时可由脚本自动更新。</summary>
    public string ResourceBaseUrl { get; private set; } = "https://res.tzcq.longget.com";
    /// <summary>请求官方静态资源时使用的 Referer。</summary>
    public string ResourceReferer { get; private set; } = "https://logpay.tzcq.longget.com/";
    /// <summary>将资源站根地址解析为 Uri，供索引校验与下载拼接复用。</summary>
    public Uri ResourceBaseUri => new(ResourceBaseUrl, UriKind.Absolute);
    public bool AutoDownloadMissing { get; private set; } = true;
    public int FirstMapId { get; private set; } = 7003;
    public int FirstInstanceId { get; private set; } = 50003;
    public int FirstX => 330;
    public int FirstY => 332;
    public int SaveIntervalSeconds { get; private set; } = 180;
    public string Database { get; private set; } = "";
    public string DatabaseIP { get; private set; } = "";
    public int DatabasePort { get; private set; } = 3306;
    public string DatabaseUser { get; private set; } = "";
    public string DatabasePassword { get; private set; } = "";

    /// <summary>保留配置 IP 的实际监听地址，包括 IPv4/IPv6 通配地址。</summary>
    public string ListenUrl => new UriBuilder("http", ListenIP, Port).Uri.GetLeftPart(UriPartial.Authority);

    /// <summary>供本机浏览器打开的地址，将通配地址转换为本机回环地址。</summary>
    public string BaseUrl
    {
        get
        {
            // 通配监听地址不能直接作为浏览器目标地址，IPv6 地址需要方括号。
            string host = ListenIP is "0.0.0.0" or "::" ? "127.0.0.1" : ListenIP;
            return new UriBuilder("http", host, Port).Uri.GetLeftPart(UriPartial.Authority);
        }
    }

    /// <summary>读取并校验可执行文件旁的 INI；不创建库、表或目录。</summary>
    /// <returns>经过基本范围和路径校验的配置。</returns>
    public static ServerSettings Load()
    {
        // 配置文件不存在时拒绝静默使用旧数据库或开发者目录。
        if (!File.Exists(Config.iniPath))
            throw new FileNotFoundException("请先填写可执行文件旁的 config.ini。", Config.iniPath);

        var settings = new ServerSettings
        {
            ListenIP = Config.GetIni("Server", "ListenIP", "127.0.0.1").Trim(),
            // 固定客户端的启动参数使用 HTTP 端口加 2000，必须为该偏移保留范围。
            Port = ReadInt("Server", "Port", 18080, 1, 63535),
            ServerId = ReadInt("Server", "ServerId", 1, 1, int.MaxValue),
            ServerName = Config.GetIni("Server", "ServerName", "本地一区").Trim(),
            OpenTime = ReadOpenTime(),
            // 缓存写回仅由3~5分钟周期时钟执行，旧配置值统一收敛到该区间。
            SaveIntervalSeconds = Math.Clamp(
                ReadInt("GameSetting", "SaveIntervalSeconds", 180, 10, 86400), 180, 300),
            FirstMapId = ReadInt("GameSetting", "FirstMapId", 7003, 1, int.MaxValue),
            FirstInstanceId = ReadInt("GameSetting", "FirstInstanceId", 50003, 1, int.MaxValue),
            CaptureRoot = ReadPath("CaptureRoot", @"D:\ServerCS\webGame\captures"),
            ConfigRoot = ReadPath("ConfigRoot", @"D:\ServerCS\webGame\analysis\baidu-121549018\decoded-config"),
            ResourceIndexPath = ReadPath("ResourceIndexPath",
                @"D:\ServerCS\webGame\analysis\baidu-121549018\resource-download-index.jsonl"),
            ResourceBaseUrl = ReadResourceBaseUrl(),
            ResourceReferer = ReadResourceReferer(),
            AutoDownloadMissing = ReadInt("Resources", "AutoDownloadMissing", 1, 0, 1) == 1,
            Database = Config.GetIni("DBSetting", "Database", "tzcq_local").Trim(),
            DatabaseIP = Config.GetIni("DBSetting", "DBIP", "127.0.0.1").Trim(),
            DatabasePort = ReadInt("DBSetting", "DBPT", 3306, 1, 65535),
            DatabaseUser = Config.GetIni("DBSetting", "User").Trim(),
            DatabasePassword = Config.GetIni("DBSetting", "Pwd")
        };
        // 快照缺省与资源清单同目录，导入脚本整体切换采集目录时无需额外配置。
        string snapshotText = Config.GetIni("Resources", "ClientSnapshotPath").Trim();
        settings.ClientSnapshotPath = snapshotText.Length > 0
            ? Path.GetFullPath(Path.IsPathRooted(snapshotText)
                ? snapshotText : Path.Combine(AppContext.BaseDirectory, snapshotText))
            : ClientSnapshot.DefaultPath(settings.ResourceIndexPath);
        settings.Client = ClientSnapshot.Load(settings.ClientSnapshotPath);

        // 第一阶段只接受 IP 监听，拒绝 URL 与主机名混入绑定参数。
        if (!IPAddress.TryParse(settings.ListenIP, out _))
            throw new InvalidDataException("Server/ListenIP 必须填写有效 IP 地址。");
        // 快照来自其它采集目录时资源表和钉住对象会互相矛盾。
        if (settings.Client.CaptureRoot.Length > 0 &&
            !Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Client.CaptureRoot)).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.CaptureRoot)),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("客户端快照来自其他采集目录，请重新运行 Import-Captures.cmd。");
        // 账号和库名必须明确填写；空密码允许用于用户自行配置的本地数据库。
        if (settings.Database.Length == 0 || settings.DatabaseIP.Length == 0 ||
            settings.DatabaseUser.Length == 0 || settings.ServerName.Length == 0)
            throw new InvalidDataException("请填写 DBSetting/Database、DBIP、User 和 Server/ServerName。");
        return settings;
    }

    /// <summary>读取带明确UTC+8偏移的固定开服时间，拒绝省略配置或隐式使用系统时区。</summary>
    /// <returns>已规范为UTC+8的开服时间。</returns>
    /// <exception cref="InvalidDataException">未填写、格式非法或超出客户端Unix秒范围。</exception>
    private static DateTimeOffset ReadOpenTime()
    {
        string value = Config.GetIni("Server", "OpenTime").Trim();
        if (!DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:sszzz",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset time) ||
            time.Offset != TimeSpan.FromHours(8) ||
            time.ToUnixTimeSeconds() is < 0 or > int.MaxValue)
            throw new InvalidDataException(
                "请填写 Server/OpenTime，格式为 2026-11-24T00:00:00+08:00；此时间固定后请勿随重启修改。");
        return time;
    }

    /// <summary>读取受限整数配置，拒绝错误文本和越界值。</summary>
    /// <param name="section">配置节。</param>
    /// <param name="key">配置键。</param>
    /// <param name="fallback">缺失时的值。</param>
    /// <param name="minimum">允许的最小值。</param>
    /// <param name="maximum">允许的最大值。</param>
    /// <returns>范围内的配置值。</returns>
    private static int ReadInt(string section, string key, int fallback, int minimum, int maximum)
    {
        string text = Config.GetIni(section, key, fallback.ToString(CultureInfo.InvariantCulture));
        // 避免错误数字被默默替换成默认值而连接错误区服。
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ||
            value < minimum || value > maximum)
            throw new InvalidDataException($"配置项 {section}/{key} 的范围应为 {minimum} 到 {maximum}。");
        return value;
    }

    /// <summary>读取静态资源站根地址，只接受 https 站点根路径。</summary>
    /// <returns>不含末尾斜杠的资源站根地址。</returns>
    private static string ReadResourceBaseUrl()
    {
        string value = Config.GetIni("Resources", "ResourceBaseUrl", "https://res.tzcq.longget.com").Trim().TrimEnd('/');
        // 只允许站点根地址，防止配置把下载器指向任意路径或协议。
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || uri.AbsolutePath != "/")
            throw new InvalidDataException("配置项 Resources/ResourceBaseUrl 必须是 https 站点根地址，不能带路径、查询、片段或账号信息。");
        return value;
    }

    /// <summary>读取静态资源请求 Referer，只接受不带查询和片段的 https 地址。</summary>
    /// <returns>用于资源下载请求的 Referer。</returns>
    private static string ReadResourceReferer()
    {
        string value = Config.GetIni("Resources", "ResourceReferer", "https://logpay.tzcq.longget.com/").Trim();
        // Referer 只用于来源标识，禁止账号信息和动态查询参数。
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0)
            throw new InvalidDataException("配置项 Resources/ResourceReferer 必须是合法的 https 地址，不能带查询、片段或账号信息。");
        return value;
    }

    /// <summary>将资源配置路径按可执行文件目录解析为绝对路径。</summary>
    /// <param name="key">Resources 配置键。</param>
    /// <param name="fallback">未配置时的相对路径。</param>
    /// <returns>规范化后的绝对路径。</returns>
    private static string ReadPath(string key, string fallback)
    {
        string value = Config.GetIni("Resources", key, fallback).Trim();
        return Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(AppContext.BaseDirectory, value));
    }
}
