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
    /// Controller kiểm duyệt nội dung dành cho Admin và Moderator:
    /// xem hàng đợi báo cáo vi phạm và xử lý (xóa bài vi phạm hoặc bác bỏ).
    /// </summary>
    [Authorize(Roles = "Admin,Moderator")]
    public class ModerationController : Controller
    {
        private static readonly HashSet<string> AllowedStatuses = new(StringComparer.Ordinal)
        {
            "Pending", "Resolved", "Dismissed"
        };

        private readonly ApplicationDbContext _db;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IWebHostEnvironment _env;

        public ModerationController(
            ApplicationDbContext db,
            UserManager<ApplicationUser> userManager,
            IWebHostEnvironment env)
        {
            _db = db;
            _userManager = userManager;
            _env = env;
        }

        /// <summary>
        /// Hiển thị danh sách báo cáo trong hàng đợi kiểm duyệt lọc theo trạng thái (Pending / Resolved / Dismissed).
        /// </summary>
        // GET /Moderation/Queue
        public async Task<IActionResult> Queue(string? status)
        {
            status = (!string.IsNullOrEmpty(status) && AllowedStatuses.Contains(status)) ? status : "Pending";

            var reports = await _db.Reports
                .Include(r => r.Reporter)
                .Include(r => r.TargetPost).ThenInclude(p => p != null ? p.User : null)
                .Include(r => r.TargetUser)
                .Include(r => r.ResolvedBy)
                .Where(r => r.Status == status)
                .OrderByDescending(r => r.CreatedAt)
                .ToListAsync();

            var vm = reports.Select(r => new ModerationQueueViewModel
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
            }).ToList();

            ViewBag.Status         = status;
            ViewBag.PendingCount   = await _db.Reports.CountAsync(r => r.Status == "Pending");
            ViewBag.ResolvedCount  = await _db.Reports.CountAsync(r => r.Status == "Resolved");
            ViewBag.DismissedCount = await _db.Reports.CountAsync(r => r.Status == "Dismissed");
            return View(vm);
        }

        /// <summary>
        /// Xử lý một báo cáo đang chờ: xóa bài viết vi phạm (dọn tệp media + gửi thông báo cảnh cáo) hoặc đánh dấu bác bỏ.
        /// </summary>
        // POST /Moderation/Process
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Process(int reportId, string action, string? note)
        {
            if (action != "remove" && action != "dismiss")
                return BadRequest();

            var report = await _db.Reports
                .Include(r => r.TargetPost).ThenInclude(p => p != null ? p.Media : null)
                .FirstOrDefaultAsync(r => r.Id == reportId);

            if (report == null) return NotFound();
            if (report.Status != "Pending")
            {
                TempData["Success"] = "Báo cáo này đã được xử lý trước đó.";
                return RedirectToAction("Queue");
            }

            var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            if (cleanNote != null && cleanNote.Length > 500) cleanNote = cleanNote[..500];

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            report.ResolvedById  = currentUserId;
            report.ResolvedAt    = DateTime.UtcNow;
            report.ModeratorNote = cleanNote;

            if (action == "remove" && report.TargetPost != null)
            {
                report.Status = "Resolved";
                var post = report.TargetPost;

                // Clean up physical media files safely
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
                    Content    = "Bài viết của bạn đã bị xóa do vi phạm chính sách cộng đồng.",
                    Type       = "moderation",
                    RelatedUrl = "/",
                    CreatedAt  = DateTime.UtcNow
                });

                _db.Posts.Remove(post);
            }
            else
            {
                report.Status = "Dismissed";
            }

            await _db.SaveChangesAsync();
            TempData["Success"] = action == "remove" ? "Bài viết đã bị xóa thành công." : "Báo cáo đã được đánh dấu không hợp lệ.";
            return RedirectToAction("Queue");
        }
    }
}
