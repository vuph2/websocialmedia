using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;
using web.Data;
using web.Helpers;
using web.Hubs;
using web.Models;
using web.Services;

// Xác định thư mục wwwroot chứa tài nguyên tĩnh & ảnh/tệp upload
var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
if (Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "wwwroot")))
{
    webRoot = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = webRoot
});

// Tự động nạp User Secrets (nếu có trên máy host) kể cả khi chạy ở môi trường Production
builder.Configuration.AddUserSecrets(typeof(GoogleAuthSettings).Assembly, optional: true);

var serverPort = builder.Configuration.GetValue<int?>("Server:Port") ?? 5050;
var serverDns = builder.Configuration["Server:HostDns"] ?? "localhost";

// Tạo sẵn thư mục lưu CSDL SQLite, khóa DataProtection và thư mục uploads
var dataDir = Path.Combine(builder.Environment.ContentRootPath, "Data");
var keysDir = Path.Combine(dataDir, "keys");
AppDomain.CurrentDomain.SetData("DataDirectory", dataDir);
Directory.CreateDirectory(dataDir);
Directory.CreateDirectory(keysDir);
Directory.CreateDirectory(Path.Combine(builder.Environment.WebRootPath, "uploads"));

// ── Cấu hình Kestrel lắng nghe mọi card mạng (LAN/Hamachi) & giới hạn upload 100MB ──
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;                // Ẩn header Server để giảm lộ thông tin hệ thống
    options.Limits.MaxRequestBodySize = 104857600;  // 100MB
    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
    {
        options.ListenAnyIP(serverPort);
    }
});

builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 104857600; // 100MB
});

// ── Cấu hình CSDL SQLite độc lập (Data/nexus_server.db) ───────
var defaultDbPath = Path.Combine(dataDir, "nexus_server.db");
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? $"Data Source={defaultDbPath}";
if (connectionString.Contains("Data/nexus_server.db", StringComparison.OrdinalIgnoreCase))
{
    connectionString = connectionString.Replace("Data/nexus_server.db", defaultDbPath, StringComparison.OrdinalIgnoreCase);
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlite(connectionString));

// ── Cấu hình Identity (Mật khẩu, Email duy nhất & Lockout chống Brute-Force) ──
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    options.Password.RequireDigit = true;
    options.Password.RequiredLength = 8;
    options.Password.RequireUppercase = false;
    options.Password.RequireNonAlphanumeric = false;
    options.SignIn.RequireConfirmedAccount = false;

    options.User.RequireUniqueEmail = true;

    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddDefaultTokenProviders();

// Kiểm tra SecurityStamp mỗi 1 phút để cập nhật ngay khi khóa tài khoản hoặc thay đổi vai trò
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.ValidationInterval = TimeSpan.FromMinutes(1);
});

// ── Cấu hình đăng nhập Google OAuth 2.0 (tùy chọn) ────────────
var googleClientId = builder.Configuration["Authentication:Google:ClientId"] ?? "";
var googleClientSecret = builder.Configuration["Authentication:Google:ClientSecret"] ?? "";
var googleEnabled = !string.IsNullOrEmpty(googleClientId)
                 && googleClientId != "YOUR_GOOGLE_CLIENT_ID"
                 && !string.IsNullOrEmpty(googleClientSecret)
                 && googleClientSecret != "YOUR_GOOGLE_CLIENT_SECRET";

if (googleEnabled)
{
    builder.Services.AddAuthentication()
        .AddGoogle(options =>
        {
            options.ClientId = googleClientId;
            options.ClientSecret = googleClientSecret;
            options.Scope.Add("profile");
        });
}

builder.Services.AddSingleton(new GoogleAuthSettings { Enabled = googleEnabled });

// ── Cấu hình Cookie, DataProtection & Antiforgery (hỗ trợ cả HTTP và HTTPS qua Proxy) ──
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name         = ".Nexus.Auth";
    options.Cookie.HttpOnly     = true;
    options.Cookie.SameSite     = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.LoginPath           = "/Account/Login";
    options.LogoutPath          = "/Account/Logout";
    options.AccessDeniedPath    = "/Account/Login";
    options.ExpireTimeSpan      = TimeSpan.FromDays(7);
    options.SlidingExpiration   = true;
});

// Lưu khóa mã hóa Cookie xuống ổ cứng để không mất phiên đăng nhập khi khởi động lại Server
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir));

builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name         = ".Nexus.Antiforgery";
    options.Cookie.HttpOnly     = true;
    options.Cookie.SameSite     = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});

// ── Cấu hình Forwarded Headers khi nhận request từ Web Client YARP Proxy ──
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
                             | ForwardedHeaders.XForwardedProto
                             | ForwardedHeaders.XForwardedHost;
    options.ForwardLimit = 2;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// ── Cấu hình CORS chặt chẽ theo danh sách Origin được phép (không dùng wildcard với Credentials) ──
var configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
var allowedOrigins = new HashSet<string>(configuredOrigins, StringComparer.OrdinalIgnoreCase)
{
    $"http://{serverDns}:{serverPort}",
    $"https://{serverDns}:{serverPort}",
    $"http://localhost:{serverPort}",
    "http://localhost:5004",
    "http://localhost:5123",
    "https://localhost:7123"
};

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.SetIsOriginAllowed(origin => allowedOrigins.Contains(origin))
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// ── Cấu hình Rate Limiting chống Brute-Force & Flood ──────────
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Giới hạn đăng nhập / đăng ký / đổi mật khẩu: tối đa 10 lần/phút/IP
    options.AddPolicy("auth", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // Giới hạn tải tệp lên: tối đa 20 lần/phút theo tài khoản
    options.AddPolicy("upload", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.User.Identity?.Name ?? httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // Giới hạn toàn cục: tối đa 180 request/phút/IP
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        RateLimitPartition.GetSlidingWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 180,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueLimit = 0
            }));
});

// ── SignalR, MVC & Dịch vụ nền dọn Story hết hạn ──────────────
builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 64 * 1024;
});
builder.Services.AddControllersWithViews();
builder.Services.AddHostedService<StoryCleanupService>();

var app = builder.Build();

// ── Tự động khởi tạo Schema SQLite, Role và tài khoản Admin lần đầu ──
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await db.Database.EnsureCreatedAsync();

    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    string[] roles = ["Admin", "Moderator", "User"];
    foreach (var role in roles)
    {
        if (!await roleManager.RoleExistsAsync(role))
            await roleManager.CreateAsync(new IdentityRole(role));
    }

    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var adminEmail = builder.Configuration["AdminSeed:Email"] ?? "admin@nexus.com";
    var adminPassword = builder.Configuration["AdminSeed:Password"];
    var adminUser = await userManager.FindByEmailAsync(adminEmail);
    if (adminUser == null)
    {
        // Khuyến khích đặt AdminSeed:Password qua biến môi trường; ghi cảnh báo nếu dùng mật khẩu dự phòng
        if (string.IsNullOrWhiteSpace(adminPassword))
        {
            adminPassword = "Admin@123456";
            app.Logger.LogWarning("SECURITY WARNING: Default admin account seeded with fallback password. Set AdminSeed:Password in configuration or change the admin password immediately.");
        }

        var admin = new ApplicationUser
        {
            UserName = "admin",
            Email = adminEmail,
            FirstName = "Admin",
            LastName = "Nexus",
            EmailConfirmed = true,
            CreatedAt = DateTime.UtcNow
        };
        var result = await userManager.CreateAsync(admin, adminPassword);
        if (result.Succeeded)
            await userManager.AddToRoleAsync(admin, "Admin");
    }
    else if (!await userManager.IsInRoleAsync(adminUser, "Admin"))
    {
        await userManager.AddToRoleAsync(adminUser, "Admin");
    }
}

// ── HTTP Request Pipeline ─────────────────────────────────────
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
}

app.UseForwardedHeaders();         // 1. Đọc IP/Host thực từ reverse proxy
app.UseSecurityHeaders();          // 2. Gắn Security Headers & CSP
app.UseStaticFiles();              // 3. Phục vụ tệp tĩnh & uploads
app.UseRouting();                  // 4. Định tuyến URL
app.UseCors();                     // 5. Áp dụng chính sách CORS theo Origin cho phép
app.UseAuthentication();           // 6. Xác thực phiên Cookie
app.UseBlockedUserEnforcement();   // 7. Ngắt phiên ngay nếu tài khoản bị khóa
app.UseRateLimiter();              // 8. Áp dụng Rate Limiting
app.UseAuthorization();            // 9. Kiểm tra quyền truy cập

// Điểm cuối kiểm tra tình trạng sống của Server (Health Check)
app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    server = "NexusServer",
    utcTime = DateTime.UtcNow
}));

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.MapHub<NexusHub>("/nexusHub");

Console.WriteLine("==================================================");
Console.WriteLine("  Nexus Independent Server is running!");
Console.WriteLine($"  Local listen : http://0.0.0.0:{serverPort}");
Console.WriteLine($"  Public DNS   : http://{serverDns}:{serverPort}");
Console.WriteLine("  Database     : SQLite (Data/nexus_server.db)");
Console.WriteLine("==================================================");

app.Run();

/// <summary>
/// Lớp cấu hình gọn nhẹ dùng để truyền trạng thái kích hoạt Google OAuth tới Controller và View.
/// </summary>
public class GoogleAuthSettings
{
    public bool Enabled { get; set; }
}
