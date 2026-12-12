namespace NextChats.Core.Configuration;

/// <summary>策略引擎配置（危险操作拦截）</summary>
public sealed class PolicyOptions
{
    /// <summary>危险工具名匹配模式（命中 → 需审批或拦截）</summary>
    public string[] DangerousToolPatterns { get; set; } =
    [
        ".*(delete|drop|remove|truncate|purge|destroy).*",
        ".*(exec|shell|command|run_script|bash|powershell).*",
        ".*(send_|transfer|payment|charge|approve|publish|release|deploy).*",
        ".*(update_password|reset_password|revoke|(^|[^a-z])(ban|unban)([^a-z]|$)).*",
    ];

    /// <summary>豁免（危险名单但属于系统内置白名单工具）</summary>
    public string[] AllowToolPatterns { get; set; } = [];

    /// <summary>直接拦截名单（命中 → Deny，不走审批）</summary>
    public string[] DenyToolPatterns { get; set; } = [];

    /// <summary>审批超时（秒），超时自动 Expired</summary>
    public int ApprovalTimeoutSeconds { get; set; } = 120;

    /// <summary>ReAct 最大迭代轮数（防止死循环烧 Token；触顶时引擎会下发提示事件）</summary>
    public int MaxReActSteps { get; set; } = 50;

    /// <summary>
    /// 单次 LLM 输出上限（max_tokens）。很多网关/代理在该值缺省时只给 4096，
    /// 长回答或长工具调用参数会被截断 → 该轮无正文也无工具调用 → 会话"静默结束"。默认 16384。
    /// </summary>
    public int MaxOutputTokens { get; set; } = 16384;

    /// <summary>工具调用最大重试次数（错误进循环 + 重试策略，而不是打印一行就结束）</summary>
    public int MaxToolRetries { get; set; } = 2;

    /// <summary>工具重试退避毫秒</summary>
    public int ToolRetryDelayMs { get; set; } = 300;
}

/// <summary>上下文管理（压缩/截断策略）配置</summary>
public sealed class ContextOptions
{
    /// <summary>粗估 token：字符数/token 的比例分母</summary>
    public int CharsPerToken { get; set; } = 4;

    /// <summary>上下文水位线：达到 contextWindow * 0.8 即触发压缩</summary>
    public double CompressThreshold { get; set; } = 0.8;

    /// <summary>压缩后保留的目标水位（占 contextWindow 比例）</summary>
    public double CompressTarget { get; set; } = 0.5;

    /// <summary>硬截断下限：至少保留的消息条数</summary>
    public int MinMessagesAfterTruncate { get; set; } = 4;

    /// <summary>溢出时按“丢弃最旧的 user/assistant 对”进行截断</summary>
    public int TruncateChunkMessages { get; set; } = 4;
}

/// <summary>已用工具集按需裁剪：每轮只向 LLM 发送"实际用到的工具"的定义，避免多轮重复计费大体积工具 schema</summary>
public sealed class ToolTrimOptions
{
    /// <summary>总开关</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>稳定判定：连续 N 轮调用集合未超出"历史 seen 集合"时才允许裁剪（默认 2 轮）</summary>
    public int StableRounds { get; set; } = 2;

    /// <summary>预算判定：第 N 轮起无论如何开始收窄到 seen 集合（默认第 3 轮）</summary>
    public int AfterRounds { get; set; } = 3;

    /// <summary>工具总数大于该值才裁剪；子代理白名单很小（≤3）则跳过</summary>
    public int MinTools { get; set; } = 4;

    /// <summary>每轮补发上限：检测到模型调用"未声明工具"时补入该工具并重决策的次数（防御未严格约束的工具调用）</summary>
    public int RefillLimitPerRound { get; set; } = 1;
}

/// <summary>LLM 流式并发限制：多会话/多子代理同时推理时，限制打到上游（网关）的并发流数量，
/// 避免并发洪峰压垮上游导致 HTTP 500（表现为"等待模型响应"后失败，而模型实际可用）</summary>
public sealed class LlmConcurrencyOptions
{
    /// <summary>同一供应商允许的最大并发流式 LLM 请求数（超出的请求排队等待，等待期间前端持续显示等待提示）。
    /// 0 = 不限制。</summary>
    public int MaxConcurrentStreams { get; set; } = 3;
}

/// <summary>
/// 运行中心（RunHub）配置：让一次推理脱离发起它的 HTTP 连接独立运行，并支持任意客户端按序号附着/续订。
/// </summary>
public sealed class RunOptions
{
    /// <summary>单次运行时长上限（分钟）：超时按失败处理并落库已生成内容，避免断线后无限烧 token</summary>
    public int MaxRunMinutes { get; set; } = 30;

    /// <summary>运行结束后事件缓冲保留时长（分钟），供迟到的附着者回放</summary>
    public int RunRetentionMinutes { get; set; } = 5;

    /// <summary>单个运行的事件缓冲上限（MB）：超出后 Replayable=false（已连接的订阅者不受影响）</summary>
    public int MaxBufferMegabytes { get; set; } = 8;

    /// <summary>同一用户允许同时进行的运行数：超出返回 429 RUN_LIMIT</summary>
    public int MaxConcurrentRunsPerUser { get; set; } = 8;

    /// <summary>订阅端空闲保活间隔（秒）：期间无事件则写一行 SSE 注释 `: ping`</summary>
    public int PingSeconds { get; set; } = 15;
}

/// <summary>内置工具（http_fetch 等）配置 —— HTTP 抓取默认仅放行白名单域名，防 SSRF</summary>
public sealed class BuiltinToolOptions
{
    /// <summary>http_fetch 允许访问的域名（精确或子域后缀匹配；默认 GitHub 系，可自行增删）</summary>
    public string[] HttpFetchAllowHosts { get; set; } = ["github.com", "raw.githubusercontent.com"];

    /// <summary>响应体最大字节数（超出报“内容过大”，默认 2 MB）</summary>
    public int HttpFetchMaxBytes { get; set; } = 2_000_000;

    /// <summary>返回给模型的文本最大字符数（超出截断；http_fetch 与 mcp_read_resource 共用）</summary>
    public int HttpFetchMaxChars { get; set; } = 40_000;

    /// <summary>单次抓取超时（秒）</summary>
    public int HttpFetchTimeoutSeconds { get; set; } = 12;
}

/// <summary>工具调用轨迹（toolTrace）落库/展示配置</summary>
public sealed class ToolTraceOptions
{
    /// <summary>工具调用结果在消息记录中保存与默认展示的最大字符数（超出截断并加“…”）
    /// —— 对应前端工具卡“结果”区；appsettings.json 中 “ToolTrace” 节可覆盖</summary>
    public int MaxResultPreviewChars { get; set; } = 2000;
}

/// <summary>安全配置</summary>
public sealed class SecurityOptions
{
    /// <summary>AES-GCM 主密钥（Base64，32 字节；生产环境务必通过环境变量/密钥管理注入）</summary>
    public string EncryptionKey { get; set; } = string.Empty;

    /// <summary>JWT 签名密钥（生产环境通过环境变量注入）</summary>
    public string JwtKey { get; set; } = string.Empty;

    public string JwtIssuer { get; set; } = "next-chats";

    public string JwtAudience { get; set; } = "next-chats-web";

    /// <summary>access token 有效期（分钟）。方案 B 双令牌：短时 access，到期由 refresh token 静默续期</summary>
    public int JwtExpireMinutes { get; set; } = 30;

    /// <summary>refresh token 有效期（天）；每次使用轮换（旧令牌撤销），空闲超过该时长需重新登录</summary>
    public int JwtRefreshExpireDays { get; set; } = 7;

    /// <summary>注入检测告警后是否仍放行（False = 拦截并提示，True = 放行但审计标记）</summary>
    public bool ProceedOnInjection { get; set; } = true;
}

/// <summary>A2A v1.0 ????(??????:Next-Chats ?? A2A server)</summary>
public sealed class A2AOptions
{
    /// <summary>?????? A2A ??(????)</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>??????(?? + ???);??? GetTask/ListTasks ?????????? =3,?? 7</summary>
    public int RetentionDays { get; set; } = 7;

    /// <summary>???????(??,UTF-8);?????? Part + ??????? 64KB</summary>
    public int InlineArtifactBytes { get; set; } = 65_536;

    /// <summary>???????(????????)</summary>
    public string ArtifactDirectory { get; set; } = "uploads/a2a";

    /// <summary>默认审批超时（秒；A2A 会话，默认 600 秒）</summary>
    public int DefaultApprovalTimeoutSeconds { get; set; } = 600;

    /// <summary>SSE ????(?)</summary>
    public int PingSeconds { get; set; } = 15;
}