using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using web.Data;
using web.Models;

namespace web.Helpers
{
    /// <summary>
    /// Các Middleware bảo mật dùng chung cho cả dự án Web và Server:
    /// 1) Gắn HTTP Security Headers & CSP, cô lập tệp tải lên.
    /// 2) Cưỡng chế đăng xuất ngay lập tức đối với tài khoản bị Admin khóa.
    /// </summary>
    public static class SecurityMiddlewareExtensions
    {
        /// <summary>
        /// Gắn các HTTP Security Headers cho mọi phản hồi: chống MIME sniffing, Clickjacking,
        /// rò rỉ Referrer, lạm dụng quyền thiết bị và thực thi mã độc trong tệp upload.
        /// </summary>
        public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app)
        {
            return app.Use(async (context, next) =>
            {
                context.Response.OnStarting(() =>
                {
                    var headers = context.Response.Headers;

                    headers["X-Content-Type-Options"] = "nosniff";                           // Ngăn trình duyệt tự đoán kiểu MIME
                    headers["X-Frame-Options"] = "SAMEORIGIN";                               // Chống nhúng iframe trái phép (Clickjacking)
                    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";          // Giới hạn thông tin Referrer gửi ra ngoài
                    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
                    headers["X-XSS-Protection"] = "0";                                       // Khuyến nghị hiện đại của OWASP khi đã có CSP

                    // Đối với tệp trong /uploads/: ép tải xuống cho tài liệu và chạy trong sandbox để ngăn thực thi script
                    var path = context.Request.Path.Value ?? string.Empty;
                    if (path.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase))
                    {
                        var ext = Path.GetExtension(path);
                        if (!FileSecurityHelper.IsInlineMediaExtension(ext))
                        {
                            headers["Content-Disposition"] = "attachment";
                            headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
                        }
                        else
                        {
                            headers["Content-Security-Policy"] = "default-src 'none'; img-src 'self'; media-src 'self'; sandbox";
                        }
                    }
                    else if (!headers.ContainsKey("Content-Security-Policy"))
                    {
                        // Chính sách CSP cho các trang giao diện chính (cho phép Bootstrap, Fonts, SignalR, YouTube/Medal embed)
                        headers["Content-Security-Policy"] =
                            "default-src 'self'; " +
                            "script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com; " +
                            "style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://fonts.googleapis.com; " +
                            "font-src 'self' https://cdn.jsdelivr.net https://fonts.gstatic.com data:; " +
                            "img-src 'self' https: data: blob:; " +
                            "media-src 'self' https: blob:; " +
                            "connect-src 'self' ws: wss:; " +
                            "frame-src 'self' https://www.youtube.com https://medal.tv; " +
                            "object-src 'none'; " +
                            "base-uri 'self'; " +
                            "form-action 'self'; " +
                            "frame-ancestors 'self';";
                    }

                    return Task.CompletedTask;
                });

                await next();
            });
        }

        /// <summary>
        /// Kiểm tra trạng thái khóa (IsBlocked) trên mỗi request đã đăng nhập.
        /// Nếu tài khoản vừa bị Admin khóa, đăng xuất ngay và chuyển hướng về Login (hoặc trả 403 với API/SignalR).
        /// </summary>
        public static IApplicationBuilder UseBlockedUserEnforcement(this IApplicationBuilder app)
        {
            return app.Use(async (context, next) =>
            {
                if (context.User.Identity?.IsAuthenticated == true)
                {
                    var path = context.Request.Path.Value ?? string.Empty;
                    // Bỏ qua tài nguyên tĩnh và trang đăng nhập/đăng xuất để tránh vòng lặp chuyển hướng
                    var isStaticAsset = path.StartsWith("/lib/", StringComparison.OrdinalIgnoreCase)
                                     || path.StartsWith("/css/", StringComparison.OrdinalIgnoreCase)
                                     || path.StartsWith("/js/", StringComparison.OrdinalIgnoreCase)
                                     || path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase)
                                     || path.StartsWith("/Account/Logout", StringComparison.OrdinalIgnoreCase)
                                     || path.StartsWith("/Account/Login", StringComparison.OrdinalIgnoreCase);

                    if (!isStaticAsset)
                    {
                        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                        if (!string.IsNullOrEmpty(userId))
                        {
                            var db = context.RequestServices.GetService<ApplicationDbContext>();
                            if (db != null)
                            {
                                var isBlocked = await db.Users
                                    .AsNoTracking()
                                    .Where(u => u.Id == userId)
                                    .Select(u => u.IsBlocked)
                                    .FirstOrDefaultAsync();

                                if (isBlocked)
                                {
                                    var signInManager = context.RequestServices.GetService<SignInManager<ApplicationUser>>();
                                    if (signInManager != null)
                                        await signInManager.SignOutAsync();

                                    // Phân biệt request API/AJAX/SignalR với request trang web thông thường
                                    var isApiLike = path.StartsWith("/nexusHub", StringComparison.OrdinalIgnoreCase)
                                                 || string.Equals(context.Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase)
                                                 || context.Request.Headers["Accept"].ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);

                                    if (isApiLike)
                                    {
                                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                        await context.Response.WriteAsJsonAsync(new { success = false, message = "Tài khoản của bạn đã bị khóa." });
                                    }
                                    else
                                    {
                                        context.Response.Redirect("/Account/Login");
                                    }
                                    return;
                                }
                            }
                        }
                    }
                }

                await next();
            });
        }
    }
}
