using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using web.Data;
using web.Hubs;
using web.Models;
using web.Services;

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

var serverPort = builder.Configuration.GetValue<int?>("Server:Port") ?? 5050;
var serverDns = builder.Configuration["Server:HostDns"] ?? "essexserver.serveminecraft.net";

// Ensure Data, keys, and uploads directories exist
var dataDir = Path.Combine(builder.Environment.ContentRootPath, "Data");
var keysDir = Path.Combine(dataDir, "keys");
AppDomain.CurrentDomain.SetData("DataDirectory", dataDir);
Directory.CreateDirectory(dataDir);
Directory.CreateDirectory(keysDir);
Directory.CreateDirectory(Path.Combine(builder.Environment.WebRootPath, "uploads"));

// ── Listen on all network interfaces & 100MB upload limit ─────
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 104857600; // 100MB
    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
    {
        options.ListenAnyIP(serverPort);
    }
});

builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 104857600; // 100MB
});

// ── Database (Independent SQLite DB) ──────────────────────────
var defaultDbPath = Path.Combine(dataDir, "nexus_server.db");
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? $"Data Source={defaultDbPath}";
if (connectionString.Contains("Data/nexus_server.db", StringComparison.OrdinalIgnoreCase))
{
    connectionString = connectionString.Replace("Data/nexus_server.db", defaultDbPath, StringComparison.OrdinalIgnoreCase);
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlite(connectionString));

// ── Identity ──────────────────────────────────────────────────
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    options.Password.RequireDigit = true;
    options.Password.RequiredLength = 8;
    options.Password.RequireUppercase = false;
    options.Password.RequireNonAlphanumeric = false;
    options.SignIn.RequireConfirmedAccount = false;
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddDefaultTokenProviders();

// ── Google OAuth 2.0 ──────────────────────────────────────────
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

// ── Cookies & Antiforgery (works over HTTP and proxied HTTPS) ─
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Account/Login";
    options.ExpireTimeSpan = TimeSpan.FromDays(7);
    options.SlidingExpiration = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir));

builder.Services.AddAntiforgery(options =>
{
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});

// ── Forwarded Headers (from web client proxy) ─────────────────
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
                             | ForwardedHeaders.XForwardedProto
                             | ForwardedHeaders.XForwardedHost;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// ── CORS ──────────────────────────────────────────────────────
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.SetIsOriginAllowed(_ => true)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// ── SignalR & MVC ─────────────────────────────────────────────
builder.Services.AddSignalR();
builder.Services.AddControllersWithViews();
builder.Services.AddHostedService<StoryCleanupService>();

var app = builder.Build();

// ── Auto-Create SQLite Schema & Seed Roles/Admin ──────────────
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
    const string adminEmail = "admin@nexus.com";
    var adminUser = await userManager.FindByEmailAsync(adminEmail);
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
        var result = await userManager.CreateAsync(admin, "Admin@123456");
        if (result.Succeeded)
            await userManager.AddToRoleAsync(admin, "Admin");
    }
    else if (!await userManager.IsInRoleAsync(adminUser, "Admin"))
    {
        await userManager.AddToRoleAsync(adminUser, "Admin");
    }
}

app.UseForwardedHeaders();
app.UseStaticFiles();
app.UseRouting();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    server = "NexusServer",
    dns = serverDns,
    port = serverPort,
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
/// Simple settings class to share Google OAuth status with controllers/views.
/// </summary>
public class GoogleAuthSettings
{
    public bool Enabled { get; set; }
}
