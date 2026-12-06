using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using NextChats.Api;
using NextChats.Core.Configuration;
using NextChats.Infrastructure;
using NextChats.Infrastructure.Data;
using Serilog;
using Serilog.Events;

// ================= Serilog（日志脱敏由托管 provider 统一处理） =================
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .WriteTo.File("logs/nextchats-.log", rollingInterval: RollingInterval.Day, outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog();
builder.Configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
    .AddEnvironmentVariables();

var securityOptions = builder.Configuration.GetSection("Security").Get<SecurityOptions>() ?? new SecurityOptions();
if (string.IsNullOrWhiteSpace(securityOptions.JwtKey))
{
    securityOptions.JwtKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    Log.Warning("未配置 Security:JwtKey，已生成随机临时密钥（重启后旧 Token 失效）");
}

builder.Services.Configure<SecurityOptions>(o =>
{
    o.EncryptionKey = securityOptions.EncryptionKey;
    o.JwtKey = securityOptions.JwtKey;
    o.JwtIssuer = securityOptions.JwtIssuer;
    o.JwtAudience = securityOptions.JwtAudience;
    o.JwtExpireMinutes = securityOptions.JwtExpireMinutes;
    o.ProceedOnInjection = securityOptions.ProceedOnInjection;
});

builder.Services.AddOptions<NextChats.Core.Configuration.PolicyOptions>().Bind(builder.Configuration.GetSection("Policy"));
builder.Services.AddOptions<NextChats.Core.Configuration.ContextOptions>().Bind(builder.Configuration.GetSection("Context"));
builder.Services.AddOptions<NextChats.Core.Configuration.ToolTrimOptions>().Bind(builder.Configuration.GetSection("ToolTrim"));
builder.Services.AddOptions<NextChats.Core.Configuration.LlmConcurrencyOptions>().Bind(builder.Configuration.GetSection("LlmConcurrency"));
builder.Services.AddOptions<NextChats.Core.Configuration.BuiltinToolOptions>().Bind(builder.Configuration.GetSection("BuiltinTool"));
builder.Services.AddOptions<NextChats.Core.Configuration.ToolTraceOptions>().Bind(builder.Configuration.GetSection("ToolTrace"));

builder.Services.AddNextChatsInfrastructure(builder.Configuration);

// ================= 认证与授权（JWT + 角色隔离） =================
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // 保持原始声明类型（"role"/"uid"），否则 JwtSecurityTokenHandler 默认映射会改写声明
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = securityOptions.JwtIssuer,
            ValidateAudience = true,
            ValidAudience = securityOptions.JwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(NextChats.Api.Security.JwtTokenFactory.GetKey(securityOptions)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("admin", p => p.RequireClaim("role", "admin"));
});

builder.Services.AddControllers()
    .AddJsonOptions(o =>
    {
        o.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.JsonSerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
        o.JsonSerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        // 枚举以字符串序列化（前端筛选/显示依赖 "Pending"/"Approved" 等字符串）
        o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });

builder.Services.AddCors(o => o.AddPolicy("web", p =>
{
    var origins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:5173"];
    p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
}));

builder.Services.AddOpenApi();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSingleton<NextChats.Api.Services.ChatImageStorage>();
builder.Services.AddSingleton<NextChats.Core.Abstractions.IChatImageStorage>(sp => sp.GetRequiredService<NextChats.Api.Services.ChatImageStorage>());

var app = builder.Build();

// ================= 初始化数据库 + 种子数据 =================
// SQLite 相对路径基于进程工作目录解析，先确保 data 目录存在
Directory.CreateDirectory(Path.Combine(Directory.GetCurrentDirectory(), "data"));
Directory.CreateDirectory(Path.Combine(app.Environment.ContentRootPath, "data"));
await app.Services.InitializeDatabaseAsync();
await app.Services.SeedAsync(app.Logger);

// ================= 启动清理：遗留 Pending 审批 =================
// 审批等待者存在进程内存（ApprovalCoordinator），进程重启后没有人再等待。
// 若不清理，库里会留下“待审批但无人等”的幽灵项（助手/用户点了批准也不会生效）。
try
{
    var chatStore = app.Services.GetRequiredService<NextChats.Core.Abstractions.IChatStore>();
    var expiredApprovals = await chatStore.ExpirePendingApprovalsAsync();
    if (expiredApprovals > 0)
    {
        app.Logger.LogWarning("启动清理：{Count} 条遗留 Pending 审批已置为 Expired", expiredApprovals);
    }
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "启动清理遗留审批失败（不影响启动）");
}

// ================= 启动清理：未完成的 A2A 任务 =================
// 运行中心是进程内存态：重启会丢掉在途运行。若不清理，委派方会看到永远 WORKING 的僵尸任务。
try
{
    var a2aStore = app.Services.GetRequiredService<NextChats.Core.Abstractions.IA2ATaskStore>();
    var failed = await a2aStore.FailNonTerminalAsync("SERVICE_RESTART", "服务重启，任务未能继续；请重新委派");
    if (failed > 0)
    {
        app.Logger.LogWarning("启动清理：{Count} 条未完成 A2A 任务已置为 FAILED(SERVICE_RESTART)", failed);
    }
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "启动清理未完成 A2A 任务失败（不影响启动）");
}

app.UseMiddleware<NextChats.Api.Middleware.ApiErrorMiddleware>();
app.UseSerilogRequestLogging(o =>
{
    o.EnrichDiagnosticContext = (diag, http) =>
    {
        diag.Set("UserId", http.User.FindFirstValue("uid"));
        diag.Set("TraceId", http.TraceIdentifier);
    };
});
// 前端静态资源（wwwroot 下的 dist 产物）：默认文档 index.html + 静态文件，需在认证之前
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseCors("web");
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapGet("/health", () => Results.Json(new { status = "ok", time = DateTimeOffset.UtcNow }));
// SPA 回退：非 /api 的未知路径一律返回 index.html（前端路由由 Vue Router 接管）
app.MapFallbackToFile("index.html");

app.Run();

namespace NextChats.Api
{
    public partial class Program
    {
    }
}
