using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using web.Data;
using web.Helpers;
using web.Models;

namespace web.Controllers
{
    /// <summary>
    /// Controller quản trị hệ thống (chỉ dành cho vai trò Admin):
    /// Dashboard thống kê, quản lý tài khoản/phân quyền/khóa, xử lý báo cáo và sao lưu CSDL trực tuyến.
    /// </summary>
    [Authorize(Roles = "Admin")]
    public class AdminController : Controller
    {
        private static readonly HashSet<string> AllowedRoles = new(StringComparer.Ordinal)
        {
            "Admin", "Moderator", "User"
        };

        private static readonly HashSet<string> AllowedReportStatuses = new(StringComparer.Ordinal)
        {
            "Pending", "Resolved", "Dismissed"
        };

        private readonly ApplicationDbContext _db;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly RoleManager<IdentityRole> _roleManager;
        private readonly IWebHostEnvironment _env;
        private readonly ILogger<AdminController> _logger;

        public AdminController(
            ApplicationDbContext db,
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager,
            IWebHostEnvironment env,
            ILogger<AdminController> logger)
        {
            _db = db;
            _userManager = userManager;
            _roleManager = roleManager;
            _env = env;
            _logger = logger;
        }

        /// <summary>
        /// Trang tổng quan Admin: thống kê số lượng người dùng, bài viết, bình luận, tin nhắn,
        /// báo cáo chờ xử lý, tài khoản bị khóa và danh sách hoạt động gần đây.
        /// </summary>
        // GET /Admin/Dashboard
        public async Task<IActionResult> Dashboard()
        {
            var today = DateTime.UtcNow.Date;
            var vm = new AdminDashboardViewModel
            {
                TotalUsers     = await _db.Users.CountAsync(),
                TotalPosts     = await _db.Posts.CountAsync(),
                TotalComments  = await _db.Comments.CountAsync(),
                TotalMessages  = await _db.ChatMessages.CountAsync(),
                PendingReports = await _db.Reports.CountAsync(r => r.Status == "Pending"),
                BlockedUsers   = await _db.Users.CountAsync(u => u.IsBlocked),
                NewUsersToday  = await _db.Users.CountAsync(u => u.CreatedAt >= today),
                NewPostsToday  = await _db.Posts.CountAsync(p => p.CreatedAt >= today),
            };

            var recentUsers = await _db.Users
                .OrderByDescending(u => u.CreatedAt)
                .Take(5)
                .ToListAsync();

            foreach (var u in recentUsers)
            {
                var roles = await _userManager.GetRolesAsync(u);
                var postCount = await _db.Posts.CountAsync(p => p.UserId == u.Id);
                var reportCount = await _db.Reports.CountAsync(r => r.TargetUserId == u.Id);
                vm.RecentUsers.Add(new AdminUserViewModel
                {
                    Id            = u.Id,
                    FullName      = $"{u.FirstName} {u.LastName}".Trim(),
                    Email         = u.Email ?? "",
                    Username      = u.UserName,
                    Avatar        = u.ProfilePictureUrl,
                    CreatedAt     = u.CreatedAt,
                    IsBlocked     = u.IsBlocked,
                    BlockedReason = u.BlockedReason,
                    BlockedAt     = u.BlockedAt,
                    Roles         = roles.ToList(),
                    PostCount     = postCount,
                    ReportCount   = reportCount
                });
            }

            var recentReports = await _db.Reports
                .Include(r => r.Reporter)
                .Include(r => r.TargetPost).ThenInclude(p => p != null ? p.User : null)
                .Include(r => r.TargetUser)
                .Where(r => r.Status == "Pending")
                .OrderByDescending(r => r.CreatedAt)
                .Take(5)
                .ToListAsync();

            vm.RecentReports = recentReports.Select(MapToQueueVm).ToList();

            return View(vm);
        }

        /// <summary>
        /// Danh sách quản lý người dùng có phân trang, tìm kiếm theo tên/email/username và lọc tài khoản bị khóa.
        /// </summary>
        // GET /Admin/Users
        public async Task<IActionResult> Users(string? search, string? filter, int page = 1)
        {
            const int pageSize = 20;
            page = Math.Max(1, page);
            var query = _db.Users.AsQueryable();

            if (!string.IsNullOrWhiteSpace(search))
            {
                var searchTerm = search.Trim().ToLower();
                query = query.Where(u =>
                    (u.FirstName + " " + u.LastName).ToLower().Contains(searchTerm) ||
                    (u.Email != null && u.Email.ToLower().Contains(searchTerm)) ||
                    (u.UserName != null && u.UserName.ToLower().Contains(searchTerm)));
            }

            if (filter == "blocked")
                query = query.Where(u => u.IsBlocked);

            var total = await query.CountAsync();
            var users = await query
                .OrderByDescending(u => u.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            var vmList = new List<AdminUserViewModel>();
            foreach (var u in users)
            {
                var roles = await _userManager.GetRolesAsync(u);
                var postCount = await _db.Posts.CountAsync(p => p.UserId == u.Id);
                var reportCount = await _db.Reports.CountAsync(r => r.TargetUserId == u.Id);
                vmList.Add(new AdminUserViewModel
                {
                    Id            = u.Id,
                    FullName      = $"{u.FirstName} {u.LastName}".Trim(),
                    Email         = u.Email ?? "",
                    Username      = u.UserName,
                    Avatar        = u.ProfilePictureUrl,
                    CreatedAt     = u.CreatedAt,
                    IsBlocked     = u.IsBlocked,
                    BlockedReason = u.BlockedReason,
                    BlockedAt     = u.BlockedAt,
                    Roles         = roles.ToList(),
                    PostCount     = postCount,
                    ReportCount   = reportCount
                });
            }

            ViewBag.Search      = search;
            ViewBag.Filter      = filter;
            ViewBag.CurrentPage = page;
            ViewBag.TotalPages  = (int)Math.Ceiling(total / (double)pageSize);
            ViewBag.TotalUsers  = total;
            return View(vmList);
        }

        /// <summary>
        /// Khóa tài khoản người dùng kèm lý do (ngăn tự khóa mình hoặc khóa Admin khác)
        /// và cập nhật SecurityStamp để vô hiệu hóa phiên đăng nhập hiện tại.
        /// </summary>
        // POST /Admin/BlockUser
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> BlockUser(string userId, string reason)
        {
            if (string.IsNullOrWhiteSpace(userId)) return BadRequest();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userId == currentUserId)
            {
                TempData["Error"] = "Bạn không thể tự khóa tài khoản của chính mình.";
                return RedirectToAction("Users");
            }

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null) return NotFound();

            if (await _userManager.IsInRoleAsync(user, "Admin"))
            {
                TempData["Error"] = "Không thể khóa tài khoản có quyền Admin.";
                return RedirectToAction("Users");
            }

            var cleanReason = string.IsNullOrWhiteSpace(reason) ? "Vi phạm chính sách cộng đồng" : reason.Trim();
            if (cleanReason.Length > 500) cleanReason = cleanReason[..500];

            user.IsBlocked     = true;
            user.BlockedAt     = DateTime.UtcNow;
            user.BlockedReason = cleanReason;
            await _userManager.UpdateAsync(user);
            // Invalidate active auth cookies immediately
            await _userManager.UpdateSecurityStampAsync(user);

            TempData["Success"] = $"Tài khoản \"{user.UserName}\" đã bị khóa.";
            return RedirectToAction("Users");
        }

        /// <summary>
        /// Mở khóa tài khoản người dùng đang bị đình chỉ.
        /// </summary>
        // POST /Admin/UnblockUser
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> UnblockUser(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return BadRequest();

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null) return NotFound();

            user.IsBlocked     = false;
            user.BlockedAt     = null;
            user.BlockedReason = null;
            await _userManager.UpdateAsync(user);
            await _userManager.UpdateSecurityStampAsync(user);

            TempData["Success"] = $"Tài khoản \"{user.UserName}\" đã được mở khóa.";
            return RedirectToAction("Users");
        }

        /// <summary>
        /// Thay đổi vai trò (User / Moderator / Admin) sau khi kiểm tra whitelist hợp lệ và làm mới SecurityStamp.
        /// </summary>
        // POST /Admin/ChangeRole
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> ChangeRole(string userId, string newRole)
        {
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(newRole)
                || !AllowedRoles.Contains(newRole) || !await _roleManager.RoleExistsAsync(newRole))
            {
                TempData["Error"] = "Vai trò không hợp lệ.";
                return RedirectToAction("Users");
            }

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userId == currentUserId)
            {
                TempData["Error"] = "Bạn không thể tự thay đổi vai trò của mình.";
                return RedirectToAction("Users");
            }

            var currentRoles = await _userManager.GetRolesAsync(user);
            await _userManager.RemoveFromRolesAsync(user, currentRoles);
            await _userManager.AddToRoleAsync(user, newRole);
            // Force refresh of role claims in active sessions
            await _userManager.UpdateSecurityStampAsync(user);

            TempData["Success"] = $"Vai trò của \"{user.UserName}\" đã được chuyển thành \"{newRole}\".";
            return RedirectToAction("Users");
        }

        /// <summary>
        /// Danh sách báo cáo vi phạm theo trạng thái (Pending / Resolved / Dismissed) có phân trang.
        /// </summary>
        // GET /Admin/Reports
        public async Task<IActionResult> Reports(string? status, int page = 1)
        {
            const int pageSize = 20;
            page = Math.Max(1, page);

            var query = _db.Reports
                .Include(r => r.Reporter)
                .Include(r => r.TargetPost).ThenInclude(p => p != null ? p.User : null)
                .Include(r => r.TargetUser)
                .Include(r => r.ResolvedBy)
                .AsQueryable();

            if (!string.IsNullOrEmpty(status) && AllowedReportStatuses.Contains(status))
                query = query.Where(r => r.Status == status);
            else
                status = null;

            var total = await query.CountAsync();
            var reports = await query
                .OrderByDescending(r => r.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            ViewBag.Status         = status;
            ViewBag.CurrentPage    = page;
            ViewBag.TotalPages     = (int)Math.Ceiling(total / (double)pageSize);
            ViewBag.TotalReports   = total;
            ViewBag.PendingReports = await _db.Reports.CountAsync(r => r.Status == "Pending");
            return View(reports.Select(MapToQueueVm).ToList());
        }

        /// <summary>
        /// Xử lý báo cáo vi phạm: xóa bài viết vi phạm (kèm xóa tệp media vật lý & gửi cảnh báo tác giả) hoặc bác bỏ báo cáo.
        /// </summary>
        // POST /Admin/ResolveReport
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> ResolveReport(int reportId, string action, string? note)
        {
            if (action != "remove" && action != "dismiss")
                return BadRequest();

            var report = await _db.Reports
                .Include(r => r.TargetPost).ThenInclude(p => p != null ? p.Media : null)
                .FirstOrDefaultAsync(r => r.Id == reportId);

            if (report == null) return NotFound();
            if (report.Status != "Pending")
            {
                TempData["Error"] = "Báo cáo này đã được xử lý trước đó.";
                return RedirectToAction("Reports");
            }

            var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            if (cleanNote != null && cleanNote.Length > 500) cleanNote = cleanNote[..500];

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            report.Status        = action == "remove" ? "Resolved" : "Dismissed";
            report.ResolvedAt    = DateTime.UtcNow;
            report.ResolvedById  = currentUserId;
            report.ModeratorNote = cleanNote;

            if (action == "remove" && report.TargetPost != null)
            {
                var post = report.TargetPost;

                // Safely delete physical media files associated with the removed post
                foreach (var m in post.Media)
                {
                    if (FileSecurityHelper.TryGetSafePath(_env.WebRootPath, m.ImageUrl, out var filePath)
                        && System.IO.File.Exists(filePath))
                    {
                        try { System.IO.File.Delete(filePath); } catch { /* ignore */ }
                    }
                }

                _db.Notifications.Add(new Notification
                {
                    UserId     = post.UserId,
                    Content    = "Một bài viết của bạn đã bị xóa do vi phạm chính sách cộng đồng.",
                    Type       = "moderation",
                    RelatedUrl = "/",
                    CreatedAt  = DateTime.UtcNow
                });

                _db.Posts.Remove(post);
            }

            await _db.SaveChangesAsync();
            TempData["Success"] = action == "remove" ? "Bài viết đã bị xóa." : "Báo cáo đã bị bác bỏ.";
            return RedirectToAction("Reports");
        }

        // Helper
        private static ModerationQueueViewModel MapToQueueVm(Report r) => new()
        {
            ReportId       = r.Id,
            ReporterId     = r.ReporterId,
            ReporterName   = r.Reporter != null ? $"{r.Reporter.FirstName} {r.Reporter.LastName}".Trim() : "Unknown",
            ReporterAvatar = r.Reporter?.ProfilePictureUrl,
            PostId         = r.TargetPostId,
            PostContent    = r.TargetPost?.Content,
            PostAuthorName = r.TargetPost?.User != null ? $"{r.TargetPost.User.FirstName} {r.TargetPost.User.LastName}".Trim() : null,
            PostAuthorId   = r.TargetPost?.UserId,
            TargetUserId   = r.TargetUserId,
            TargetUserName = r.TargetUser != null ? $"{r.TargetUser.FirstName} {r.TargetUser.LastName}".Trim() : null,
            Reason         = r.Reason,
            Status         = r.Status,
            ModeratorNote  = r.ModeratorNote,
            CreatedAt      = r.CreatedAt,
            ResolvedAt     = r.ResolvedAt,
            ResolvedByName = r.ResolvedBy != null ? $"{r.ResolvedBy.FirstName} {r.ResolvedBy.LastName}".Trim() : null
        };

        /// <summary>
        /// Hiển thị danh sách các tệp sao lưu CSDL (.bak hoặc .db) trong thư mục Backups.
        /// </summary>
        // GET /Admin/Backup
        public IActionResult Backup()
        {
            var dbFolder = AppDomain.CurrentDomain.GetData("DataDirectory") as string;
            var backupsList = new List<BackupFileViewModel>();

            if (!string.IsNullOrEmpty(dbFolder))
            {
                var backupFolder = Path.Combine(dbFolder, "Backups");
                if (Directory.Exists(backupFolder))
                {
                    var files = Directory.GetFiles(backupFolder, "*.bak")
                        .Concat(Directory.GetFiles(backupFolder, "*.db"));
                    foreach (var file in files)
                    {
                        var info = new FileInfo(file);
                        backupsList.Add(new BackupFileViewModel
                        {
                            Filename  = info.Name,
                            FileSize  = info.Length,
                            CreatedAt = info.CreationTime
                        });
                    }
                }
            }

            ViewBag.Backups     = backupsList.OrderByDescending(b => b.CreatedAt).ToList();
            ViewBag.CurrentPage = "Backup";
            ViewBag.IsSqlite    = _db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;
            return View();
        }

        /// <summary>
        /// Tạo bản sao lưu CSDL trực tuyến không gây gián đoạn (VACUUM INTO cho SQLite, BACKUP DATABASE cho SQL Server).
        /// </summary>
        // POST /Admin/CreateBackup
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateBackup()
        {
            var dbFolder = AppDomain.CurrentDomain.GetData("DataDirectory") as string;
            if (string.IsNullOrEmpty(dbFolder))
            {
                TempData["Error"] = "Không thể định vị thư mục cơ sở dữ liệu.";
                return RedirectToAction("Backup");
            }

            var backupFolder = Path.Combine(dbFolder, "Backups");
            Directory.CreateDirectory(backupFolder);

            var isSqlite = _db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;
            var filename = isSqlite
                ? $"NexusServer_{DateTime.Now:yyyyMMdd_HHmmss}.db"
                : $"WebSocialMediaDB_{DateTime.Now:yyyyMMdd_HHmmss}.bak";
            var backupPath = Path.Combine(backupFolder, filename);

            try
            {
                if (isSqlite)
                {
                    // Atomic online snapshot safe even under concurrent reads/writes
                    await _db.Database.ExecuteSqlRawAsync("VACUUM INTO {0}", backupPath);
                }
                else
                {
                    await _db.Database.ExecuteSqlRawAsync("BACKUP DATABASE [WebSocialMediaDB] TO DISK = {0} WITH FORMAT, INIT", backupPath);
                }
                TempData["Success"] = $"Sao lưu dữ liệu thành công! Đã tạo bản sao lưu: {filename}";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Database backup failed.");
                TempData["Error"] = "Lỗi sao lưu cơ sở dữ liệu. Vui lòng kiểm tra nhật ký hệ thống.";
            }

            return RedirectToAction("Backup");
        }

        /// <summary>
        /// Tải tệp sao lưu về máy Admin (kiểm tra tên tệp & đường dẫn chống Path Traversal).
        /// </summary>
        // GET /Admin/DownloadBackup
        public async Task<IActionResult> DownloadBackup(string filename)
        {
            if (!FileSecurityHelper.IsSafeBackupFilename(filename))
                return BadRequest("Tên tệp không hợp lệ.");

            var dbFolder = AppDomain.CurrentDomain.GetData("DataDirectory") as string;
            if (string.IsNullOrEmpty(dbFolder)) return BadRequest();

            var backupFolder = Path.Combine(dbFolder, "Backups");
            if (!FileSecurityHelper.TryGetSafePath(backupFolder, filename, out var filePath)
                || !System.IO.File.Exists(filePath))
            {
                return NotFound("Không tìm thấy tệp sao lưu.");
            }

            var bytes = await System.IO.File.ReadAllBytesAsync(filePath);
            return File(bytes, "application/octet-stream", filename);
        }

        /// <summary>
        /// Xóa tệp sao lưu cũ khỏi thư mục Backups (kiểm tra an toàn đường dẫn trước khi xóa).
        /// </summary>
        // POST /Admin/DeleteBackup
        [HttpPost, ValidateAntiForgeryToken]
        public IActionResult DeleteBackup(string filename)
        {
            if (!FileSecurityHelper.IsSafeBackupFilename(filename))
                return BadRequest("Tên tệp không hợp lệ.");

            var dbFolder = AppDomain.CurrentDomain.GetData("DataDirectory") as string;
            if (string.IsNullOrEmpty(dbFolder)) return BadRequest();

            var backupFolder = Path.Combine(dbFolder, "Backups");
            if (FileSecurityHelper.TryGetSafePath(backupFolder, filename, out var filePath)
                && System.IO.File.Exists(filePath))
            {
                System.IO.File.Delete(filePath);
                TempData["Success"] = $"Đã xóa bản sao lưu: {filename}";
            }
            else
            {
                TempData["Error"] = "Không tìm thấy tệp sao lưu.";
            }

            return RedirectToAction("Backup");
        }
    }

    public class BackupFileViewModel
    {
        public string Filename { get; set; } = string.Empty;
        public long FileSize { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}
