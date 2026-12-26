using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;
using Yarp.ReverseProxy.Configuration;
using web.Data;
using web.Helpers;
using web.Hubs;
using web.Models;
using web.Services;

var builder = WebApplication.CreateBuilder(args);

// ── Chế độ Reverse Proxy (kết nối máy chủ từ xa qua LAN / Hamachi) ──
var remoteServerEnabled = builder.Configuration.GetValue<bool>("RemoteServer:Enabled");
var remoteServerUrl = builder.Configuration["RemoteServer:Url"]?.TrimEnd('/');

if (remoteServerEnabled && !string.IsNullOrEmpty(remoteServerUrl))
{
    // Tắt header Server để không lộ thông tin Kestrel và cho phép upload tới 100MB
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.AddServerHeader = false;
        options.Limits.MaxRequestBodySize = 104857600; // 100MB
    });

    // Cấu hình YARP chuyển tiếp toàn bộ HTTP và WebSocket (SignalR) tới RemoteServer
    builder.Services.AddReverseProxy()
        .LoadFromMemory(
            [
                new RouteConfig
                {
                    RouteId = "nexus-remote-route",
                    ClusterId = "nexus-remote-cluster",
                    Match = new RouteMatch { Path = "{**catch-all}" }
                }
            ],
            [
                new ClusterConfig
                {
                    ClusterId = "nexus-remote-cluster",
                    Destinations = new Dictionary<string, DestinationConfig>
                    {
                        ["server"] = new DestinationConfig { Address = remoteServerUrl }
                    }
                }
            ]);

    var proxyApp = builder.Build();
    proxyApp.UseSecurityHeaders();  // Gắn Security Headers cho mọi phản hồi qua proxy
    proxyApp.UseWebSockets();       // Hỗ trợ chuyển tiếp kết nối SignalR WebSocket
    proxyApp.MapReverseProxy();

    Console.WriteLine("==================================================");
    Console.WriteLine("  Nexus Web Client -> Connected to Remote Server");
    Console.WriteLine($"  Server URL: {remoteServerUrl}");
    Console.WriteLine("==================================================");

    proxyApp.Run();
    return;
}

// ── Chế độ Standalone cục bộ (SQL Server LocalDB) ─────────────
// Thiết lập thư mục |DataDirectory| trỏ vào web/Databases cho chuỗi kết nối AttachDbFilename
var dataDirectory = Path.Combine(builder.Environment.ContentRootPath, "Databases");
AppDomain.CurrentDomain.SetData("DataDirectory", dataDirectory);

// ── Cấu hình giới hạn upload & ẩn header Server của Kestrel ───
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 104857600; // 100MB
});

builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 104857600; // 100MB
});

// ── Cấu hình Entity Framework Core (SQL Server + tự thử lại khi rớt mạng) ──
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (connectionString != null && connectionString.Contains("|DataDirectory|"))
{
    connectionString = connectionString.Replace("|DataDirectory|", dataDirectory);
}
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(
        connectionString,
        sqlOptions => sqlOptions.EnableRetryOnFailure(
            maxRetryCount: 5,
            maxRetryDelay: TimeSpan.FromSeconds(10),
            errorNumbersToAdd: null
        )
    )
);

// ── Cấu hình ASP.NET Core Identity (Mật khẩu, Email duy nhất & Chống Brute-Force) ──
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    // Chính sách mật khẩu tối thiểu 8 ký tự và có chữ số
    options.Password.RequireDigit = true;
    options.Password.RequiredLength = 8;
    options.Password.RequireUppercase = false;
    options.Password.RequireNonAlphanumeric = false;
    options.SignIn.RequireConfirmedAccount = false;

    // Đảm bảo mỗi Email chỉ đăng ký cho 1 tài khoản duy nhất
    options.User.RequireUniqueEmail = true;

    // Khóa tạm tài khoản 15 phút nếu đăng nhập sai liên tiếp 5 lần
    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddDefaultTokenProviders();

// Kiểm tra lại SecurityStamp mỗi 1 phút để việc đổi quyền / khóa tài khoản có hiệu lực nhanh
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.ValidationInterval = TimeSpan.FromMinutes(1);
});

// ── Cấu hình đăng nhập bên thứ ba Google OAuth 2.0 ────────────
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

// Chia sẻ trạng thái bật/tắt Google OAuth cho Controller và View hiển thị nút đăng nhập
builder.Services.AddSingleton(new GoogleAuthSettings { Enabled = googleEnabled });

// ── Bảo mật Cookie xác thực & Cookie chống CSRF (Antiforgery) ─
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name         = ".Nexus.Auth";
    options.Cookie.HttpOnly     = true;                           // Ngăn JavaScript đọc cookie phiên
    options.Cookie.SameSite     = SameSiteMode.Lax;               // Chống tấn công CSRF cơ bản
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.LoginPath           = "/Account/Login";
    options.LogoutPath          = "/Account/Logout";
    options.AccessDeniedPath    = "/Account/Login";
    options.ExpireTimeSpan      = TimeSpan.FromDays(7);
    options.SlidingExpiration   = true;
});

builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name         = ".Nexus.Antiforgery";
    options.Cookie.HttpOnly     = true;
    options.Cookie.SameSite     = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});

// ── Giới hạn tần suất truy cập (Rate Limiting chống dò mật khẩu & spam) ──
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Chính sách "auth": tối đa 10 lần/phút theo IP cho Đăng nhập / Đăng ký / Đổi mật khẩu
    options.AddPolicy("auth", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // Chính sách "upload": tối đa 20 lần/phút theo tài khoản cho các thao tác tải tệp
    options.AddPolicy("upload", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.User.Identity?.Name ?? httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // Giới hạn toàn cục: tối đa 180 request/phút mỗi IP (Sliding Window)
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

// ── Đăng ký SignalR, MVC và dịch vụ nền dọn Story hết hạn ─────
builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 64 * 1024; // Giới hạn gói tin SignalR tối đa 64 KB
});

builder.Services.AddControllersWithViews();
builder.Services.AddHostedService<StoryCleanupService>();

var app = builder.Build();

// ── Tự động Migrate CSDL & khởi tạo Role/Admin mặc định (môi trường Development) ──
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    db.Database.Migrate();

    // Khởi tạo 3 vai trò cốt lõi của hệ thống
    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    string[] roles = ["Admin", "Moderator", "User"];
    foreach (var role in roles)
    {
        if (!await roleManager.RoleExistsAsync(role))
            await roleManager.CreateAsync(new IdentityRole(role));
    }

    // Khởi tạo tài khoản Admin mặc định (ưu tiên đọc từ biến môi trường / User Secrets AdminSeed:Password)
    var userManager2 = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var adminEmail = builder.Configuration["AdminSeed:Email"] ?? "admin@nexus.com";
    var adminPassword = builder.Configuration["AdminSeed:Password"] ?? "Admin@123456";
    var adminUser = await userManager2.FindByEmailAsync(adminEmail);
    if (adminUser == null)
    {
        var admin = new ApplicationUser
        {
            UserName = "admin",
            Email = adminEmail,
            FirstName = "Admin",
            LastName = "Nexus",
            EmailConfirmed = true,
            CreatedAt = DateTime.UtcNow
        };
        var result = await userManager2.CreateAsync(admin, adminPassword);
        if (result.Succeeded)
            await userManager2.AddToRoleAsync(admin, "Admin");
    }
    else if (!await userManager2.IsInRoleAsync(adminUser, "Admin"))
    {
        await userManager2.AddToRoleAsync(adminUser, "Admin");
    }
}

// ── Cấu hình HTTP Request Pipeline theo thứ tự chuẩn bảo mật ──
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error"); // Ẩn chi tiết lỗi nội bộ ở môi trường Production
    app.UseHsts();
}

app.UseSecurityHeaders();          // 1. Gắn Security Headers (CSP, X-Frame-Options, nosniff...)
app.UseHttpsRedirection();         // 2. Chuyển hướng sang HTTPS
app.UseStaticFiles();              // 3. Phục vụ tài nguyên tĩnh & thư mục uploads
app.UseRouting();                  // 4. Định tuyến URL tới Controller/Hub
app.UseAuthentication();           // 5. Giải mã Cookie xác thực người dùng
app.UseBlockedUserEnforcement();   // 6. Chặn và đăng xuất ngay nếu tài khoản bị Admin khóa
app.UseRateLimiter();              // 7. Kiểm tra giới hạn tần suất request (đã có thông tin User)
app.UseAuthorization();            // 8. Kiểm tra phân quyền [Authorize] / Roles

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

// Ánh xạ điểm cuối SignalR Hub cho Chat & Thông báo thời gian thực
app.MapHub<NexusHub>("/nexusHub");

app.Run();

/// <summary>
/// Lớp cấu hình gọn nhẹ dùng để truyền trạng thái kích hoạt Google OAuth tới Controller và View.
/// </summary>
public class GoogleAuthSettings
{
    public bool Enabled { get; set; }
}
