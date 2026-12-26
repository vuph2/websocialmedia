using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;
using System.Security.Claims;
using web.Data;
using web.Helpers;
using web.Hubs;
using web.Models;

namespace web.Controllers
{
    /// <summary>
    /// Controller chính của mạng xã hội Nexus: xử lý Bảng tin, Bài viết, Cảm xúc, Bình luận,
    /// Bình chọn (Poll), Stories 24h, Kết bạn/Theo dõi, Trang cá nhân, Tìm kiếm, Cài đặt, Thông báo, Báo cáo và Chặn.
    /// </summary>
    [Authorize]
    public class HomeController : Controller
    {
        private static readonly HashSet<string> AllowedReactions = new(StringComparer.OrdinalIgnoreCase)
        {
            "like", "love", "haha", "wow", "sad", "angry"
        };

        private static readonly HashSet<string> AllowedPostTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "text", "media", "feeling", "poll"
        };

        private static readonly HashSet<string> AllowedPrivacies = new(StringComparer.OrdinalIgnoreCase)
        {
            "public", "followers", "private"
        };

        private readonly ApplicationDbContext _db;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IWebHostEnvironment _env;
        private readonly IHubContext<NexusHub> _hubContext;
        private readonly ILogger<HomeController> _logger;

        public HomeController(
            ApplicationDbContext db,
            UserManager<ApplicationUser> userManager,
            IWebHostEnvironment env,
            IHubContext<NexusHub> hubContext,
            ILogger<HomeController> logger)
        {
            _db = db;
            _userManager = userManager;
            _env = env;
            _hubContext = hubContext;
            _logger = logger;
        }

        /// <summary>Trang hiển thị thông báo lỗi chung an toàn (không lộ thông tin ngoại lệ nội bộ).</summary>
        [AllowAnonymous]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }

        /// <summary>Chuẩn hóa giá trị quyền riêng tư bài viết về 3 mức hợp lệ: public, followers, private.</summary>
        private static string NormalizePrivacy(string? privacy)
        {
            if (string.Equals(privacy, "friends", StringComparison.OrdinalIgnoreCase))
                return "followers";
            if (!string.IsNullOrWhiteSpace(privacy) && AllowedPrivacies.Contains(privacy))
                return privacy.ToLowerInvariant();
            return "public";
        }

        /// <summary>Kiểm tra hai người dùng có đang chặn nhau từ bất kỳ chiều nào hay không.</summary>
        private async Task<bool> IsBlockedEitherWayAsync(string userA, string userB)
        {
            return await _db.BlockedUsers.AnyAsync(b =>
                (b.BlockerId == userA && b.BlockedUserId == userB) ||
                (b.BlockerId == userB && b.BlockedUserId == userA));
        }

        /// <summary>
        /// Kiểm tra người dùng hiện tại có quyền xem/tương tác với bài viết không
        /// (xét chủ sở hữu, Admin/Moderator, quan hệ chặn 2 chiều và mức độ Privacy).
        /// </summary>
        private async Task<bool> CanAccessPostAsync(Post post, string currentUserId)
        {
            if (post.UserId == currentUserId) return true;
            if (User.IsInRole("Admin") || User.IsInRole("Moderator")) return true;

            if (await IsBlockedEitherWayAsync(currentUserId, post.UserId))
                return false;

            if (post.Privacy == "public") return true;
            if (post.Privacy == "followers")
                return await _db.Follows.AnyAsync(f => f.FollowerId == currentUserId && f.FollowedId == post.UserId);

            return false;
        }

        /// <summary>Chuyển đổi thực thể Post từ CSDL sang PostFeedViewModel để kết xuất ra giao diện.</summary>
        private static PostFeedViewModel MapPostToViewModel(Post p, string? currentUserId, HashSet<string>? followingSet = null)
        {
            var totalVotes = p.PollOptions.Sum(o => o.Votes.Count);
            var userLike = p.Likes.FirstOrDefault(l => l.UserId == currentUserId);
            return new PostFeedViewModel
            {
                Id                   = p.Id,
                Content              = p.Content,
                ImageUrl             = p.ImageUrl,
                PostType             = p.PostType,
                Privacy              = p.Privacy,
                Feeling              = p.Feeling,
                CreatedAt            = p.CreatedAt,
                UpdatedAt            = p.UpdatedAt,
                AuthorId             = p.UserId,
                AuthorName           = $"{p.User.FirstName} {p.User.LastName}".Trim(),
                AuthorUsername       = p.User.UserName ?? "user",
                AuthorAvatar         = p.User.ProfilePictureUrl,
                ImageUrls            = p.Media.Select(m => m.ImageUrl).ToList(),
                LikeCount            = p.Likes.Count,
                CommentCount         = p.Comments.Count,
                IsLikedByCurrentUser = userLike != null,
                CurrentUserReaction  = userLike?.ReactionType,
                IsOwnPost            = p.UserId == currentUserId,
                IsFollowedByAuthor   = followingSet != null && followingSet.Contains(p.UserId),
                HasVoted             = p.PollOptions.Any(o => o.Votes.Any(v => v.UserId == currentUserId)),
                PollOptions          = p.PollOptions.Select(o => new PollOptionViewModel
                {
                    Id                 = o.Id,
                    OptionText         = o.OptionText,
                    VoteCount          = o.Votes.Count,
                    VotedByCurrentUser = o.Votes.Any(v => v.UserId == currentUserId),
                    Percentage         = totalVotes == 0 ? 0 : Math.Round((double)o.Votes.Count / totalVotes * 100, 1)
                }).ToList(),
                RecentComments = p.Comments
                    .OrderByDescending(c => c.CreatedAt)
                    .Take(2)
                    .Select(c => new CommentViewModel
                    {
                        Id           = c.Id,
                        Content      = c.Content,
                        AuthorName   = c.User != null ? $"{c.User.FirstName} {c.User.LastName}".Trim() : "User",
                        AuthorAvatar = c.User?.ProfilePictureUrl,
                        CreatedAt    = c.CreatedAt,
                        IsOwnComment = c.UserId == currentUserId
                    }).ToList()
            };
        }

        /// <summary>
        /// Trang chủ bảng tin: nạp Stories còn hạn 24h, 20 bài viết mới nhất theo quyền riêng tư (lọc người bị chặn)
        /// và danh sách 3 người dùng gợi ý theo dõi ngẫu nhiên tương thích cả SQL Server và SQLite.
        /// </summary>
        // GET /Home/Index
        public async Task<IActionResult> Index()
        {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var vm = new FeedPageViewModel();
            try
            {
                var followingIds = await _db.Follows
                    .Where(f => f.FollowerId == currentUserId)
                    .Select(f => f.FollowedId)
                    .ToListAsync();
                var followingSet = followingIds.ToHashSet();

                var blockedUserIds = await _db.BlockedUsers
                    .Where(b => b.BlockerId == currentUserId || b.BlockedUserId == currentUserId)
                    .Select(b => b.BlockerId == currentUserId ? b.BlockedUserId : b.BlockerId)
                    .ToListAsync();

                var activeStories = await _db.Stories
                    .Include(s => s.User)
                    .Include(s => s.StoryLikes).ThenInclude(l => l.User)
                    .Include(s => s.StoryViews).ThenInclude(v => v.User)
                    .Where(s => s.ExpiresAt > DateTime.UtcNow
                             && !s.User.IsBlocked
                             && !blockedUserIds.Contains(s.UserId)
                             && (s.UserId == currentUserId || followingIds.Contains(s.UserId)))
                    .OrderByDescending(s => s.CreatedAt)
                    .ToListAsync();

                vm.UserStories = activeStories
                    .GroupBy(s => s.UserId)
                    .Select(g => new UserStoriesViewModel
                    {
                        UserId       = g.Key,
                        AuthorName   = $"{g.First().User.FirstName} {g.First().User.LastName}".Trim(),
                        AuthorAvatar = g.First().User.ProfilePictureUrl,
                        Stories      = g.Select(s => new StoryFeedViewModel
                        {
                            Id           = s.Id,
                            UserId       = s.UserId,
                            AuthorName   = $"{s.User.FirstName} {s.User.LastName}".Trim(),
                            AuthorAvatar = s.User.ProfilePictureUrl,
                            MediaUrl     = s.MediaUrl,
                            MediaType    = s.MediaType,
                            CreatedAt    = s.CreatedAt,
                            IsOwn        = s.UserId == currentUserId,
                            ViewCount    = s.StoryViews.Count,
                            Reactions    = s.StoryLikes.Select(l => new StoryStatViewModel
                            {
                                UserId       = l.UserId,
                                UserName     = $"{l.User.FirstName} {l.User.LastName}".Trim(),
                                UserAvatar   = l.User.ProfilePictureUrl,
                                ReactionType = l.ReactionType
                            }).ToList(),
                            Viewers = s.StoryViews.Select(v => new StoryStatViewModel
                            {
                                UserId     = v.UserId,
                                UserName   = $"{v.User.FirstName} {v.User.LastName}".Trim(),
                                UserAvatar = v.User.ProfilePictureUrl
                            }).ToList()
                        }).OrderBy(s => s.CreatedAt).ToList()
                    })
                    .OrderByDescending(u => u.UserId == currentUserId)
                    .ThenByDescending(u => u.Stories.Any() ? u.Stories.Max(s => s.CreatedAt) : DateTime.MinValue)
                    .ToList();

                var posts = await _db.Posts
                    .Include(p => p.User)
                    .Include(p => p.Likes)
                    .Include(p => p.Media)
                    .Include(p => p.Comments).ThenInclude(c => c.User)
                    .Include(p => p.PollOptions).ThenInclude(o => o.Votes)
                    .Where(p => !p.User.IsBlocked
                             && !blockedUserIds.Contains(p.UserId)
                             && (p.Privacy == "public"
                                 || p.UserId == currentUserId
                                 || (p.Privacy == "followers" && followingIds.Contains(p.UserId))))
                    .OrderByDescending(p => p.CreatedAt)
                    .Take(20)
                    .ToListAsync();

                vm.Posts = posts.Select(p => MapPostToViewModel(p, currentUserId, followingSet)).ToList();

                // SQLite-compatible random suggestion query (avoids OrderBy(u => Guid.NewGuid()) failure on SQLite)
                var candidateUsers = await _db.Users
                    .AsNoTracking()
                    .Where(u => u.Id != currentUserId
                             && !u.IsBlocked
                             && !blockedUserIds.Contains(u.Id)
                             && !followingIds.Contains(u.Id))
                    .OrderByDescending(u => u.CreatedAt)
                    .Take(30)
                    .Select(u => new SuggestUserViewModel
                    {
                        Id         = u.Id,
                        Name       = (u.FirstName + " " + u.LastName).Trim(),
                        Avatar     = u.ProfilePictureUrl,
                        Bio        = u.Bio,
                        IsFollowed = false
                    })
                    .ToListAsync();

                vm.SuggestedUsers = candidateUsers
                    .OrderBy(_ => Random.Shared.Next())
                    .Take(3)
                    .ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading home feed for user {UserId}", currentUserId);
                TempData["FeedError"] = "Không thể tải bảng tin lúc này. Vui lòng thử lại sau.";
            }
            return View(vm);
        }

        // GET /Home/CreatePost
        public IActionResult CreatePost() => View(new CreatePostViewModel());

        /// <summary>
        /// Đăng bài viết mới (văn bản / đa phương tiện tối đa 10 tệp / cảm xúc / khảo sát Poll):
        /// kiểm tra Magic Bytes & dung lượng toàn bộ tệp trước khi lưu vào CSDL và wwwroot/uploads.
        /// </summary>
        // POST /Home/CreatePost
        [HttpPost, ValidateAntiForgeryToken]
        [EnableRateLimiting("upload")]
        public async Task<IActionResult> CreatePost(CreatePostViewModel model)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return RedirectToAction("Login", "Account");

            var content = (model.Content ?? string.Empty).Trim();
            if (content.Length > 2000) content = content[..2000];

            var postType = AllowedPostTypes.Contains(model.PostType ?? "") ? model.PostType!.ToLowerInvariant() : "text";
            var privacy = NormalizePrivacy(model.Privacy);
            var feeling = string.IsNullOrWhiteSpace(model.Feeling) ? null : model.Feeling.Trim();
            if (feeling != null && feeling.Length > 50) feeling = feeling[..50];

            var filesToSave = (model.MediaFiles ?? Enumerable.Empty<IFormFile>()).Where(f => f != null && f.Length > 0).Take(10).ToList();
            var pollOptions = postType == "poll"
                ? (model.PollOptions ?? Enumerable.Empty<string>()).Select(o => o?.Trim() ?? "").Where(o => !string.IsNullOrEmpty(o)).Take(4).ToList()
                : new List<string>();

            if (string.IsNullOrEmpty(content) && filesToSave.Count == 0 && pollOptions.Count == 0)
            {
                TempData["FeedError"] = "Bài viết không được để trống.";
                return RedirectToAction("Index");
            }

            // Validate ALL uploaded files BEFORE creating the post or writing to disk
            var validatedFiles = new List<(IFormFile File, string Ext)>();
            foreach (var file in filesToSave)
            {
                var check = await FileSecurityHelper.ValidateAttachmentAsync(file);
                if (!check.IsValid)
                {
                    TempData["FeedError"] = check.ErrorMessage ?? "Tệp tải lên không hợp lệ.";
                    return RedirectToAction("Index");
                }
                validatedFiles.Add((file, check.NormalizedExtension));
            }

            var post = new Post
            {
                Content   = content,
                PostType  = postType,
                Feeling   = feeling,
                Privacy   = privacy,
                UserId    = user.Id,
                CreatedAt = DateTime.UtcNow
            };

            _db.Posts.Add(post);
            await _db.SaveChangesAsync();

            if (validatedFiles.Count > 0)
            {
                var uploadsDir = Path.Combine(_env.WebRootPath, "uploads");
                Directory.CreateDirectory(uploadsDir);

                foreach (var (file, ext) in validatedFiles)
                {
                    var fileName = FileSecurityHelper.CreateSafeFileName(file.FileName, ext, preserveDisplayName: true);
                    var fullPath = Path.Combine(uploadsDir, fileName);
                    using (var stream = new FileStream(fullPath, FileMode.Create))
                    {
                        await file.CopyToAsync(stream);
                    }

                    var media = new PostMedia
                    {
                        PostId   = post.Id,
                        ImageUrl = $"/uploads/{fileName}"
                    };
                    _db.PostMedia.Add(media);

                    if (string.IsNullOrEmpty(post.ImageUrl))
                    {
                        post.ImageUrl = media.ImageUrl;
                    }
                }
                await _db.SaveChangesAsync();
            }

            if (pollOptions.Count >= 2)
            {
                foreach (var opt in pollOptions)
                {
                    var trimmedOpt = opt.Length > 200 ? opt[..200] : opt;
                    _db.PollOptions.Add(new PollOption
                    {
                        PostId     = post.Id,
                        OptionText = trimmedOpt
                    });
                }
                await _db.SaveChangesAsync();
            }

            return RedirectToAction("Index");
        }

        /// <summary>Xóa bài viết của chính mình kèm dọn sạch các tệp media vật lý trên ổ đĩa.</summary>
        // POST /Home/DeletePost
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> DeletePost(int postId)
        {
            var userId = _userManager.GetUserId(User);
            var post = await _db.Posts.FirstOrDefaultAsync(p => p.Id == postId && p.UserId == userId);
            if (post == null)
                return Json(new { success = false, message = "Post not found or not yours." });

            var postMedia = await _db.PostMedia.Where(m => m.PostId == postId).ToListAsync();
            foreach (var m in postMedia)
            {
                if (FileSecurityHelper.TryGetSafePath(_env.WebRootPath, m.ImageUrl, out var filePath)
                    && System.IO.File.Exists(filePath))
                {
                    try { System.IO.File.Delete(filePath); } catch { /* ignore */ }
                }
            }

            if (!string.IsNullOrEmpty(post.ImageUrl)
                && FileSecurityHelper.TryGetSafePath(_env.WebRootPath, post.ImageUrl, out var legacyPath)
                && System.IO.File.Exists(legacyPath))
            {
                try { System.IO.File.Delete(legacyPath); } catch { /* ignore */ }
            }

            _db.Posts.Remove(post);
            await _db.SaveChangesAsync();

            return Json(new { success = true });
        }

        /// <summary>Thả/đổi/hủy cảm xúc (like, love, haha, wow, sad, angry) và gửi thông báo thời gian thực qua SignalR.</summary>
        // POST /Home/ToggleLike
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> ToggleLike(int postId, string type = "like")
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Unauthorized();

            var normalizedType = AllowedReactions.Contains(type ?? "") ? type!.ToLowerInvariant() : "like";

            var post = await _db.Posts.FirstOrDefaultAsync(p => p.Id == postId);
            if (post == null) return NotFound();
            if (!await CanAccessPostAsync(post, userId)) return Forbid();

            var existing = await _db.PostLikes
                .FirstOrDefaultAsync(l => l.PostId == postId && l.UserId == userId);

            bool liked;
            if (existing != null)
            {
                if (existing.ReactionType == normalizedType)
                {
                    _db.PostLikes.Remove(existing);
                    liked = false;
                }
                else
                {
                    existing.ReactionType = normalizedType;
                    _db.PostLikes.Update(existing);
                    liked = true;
                }
            }
            else
            {
                _db.PostLikes.Add(new PostLike { PostId = postId, UserId = userId, ReactionType = normalizedType });
                liked = true;
            }

            await _db.SaveChangesAsync();
            var likeCount = await _db.PostLikes.CountAsync(l => l.PostId == postId);

            if (liked && post.UserId != userId)
            {
                var currentUser = await _userManager.GetUserAsync(User);
                var name = $"{currentUser?.FirstName} {currentUser?.LastName}".Trim();

                var icon = normalizedType switch
                {
                    "love"  => "bi-heart-fill",
                    "haha"  => "bi-emoji-laughing-fill",
                    "wow"   => "bi-emoji-astonished-fill",
                    "sad"   => "bi-emoji-frown-fill",
                    "angry" => "bi-emoji-angry-fill",
                    _       => "bi-hand-thumbs-up-fill"
                };

                _db.Notifications.Add(new Notification
                {
                    UserId     = post.UserId,
                    Content    = $"{name} reacted with {normalizedType}",
                    Type       = "like",
                    RelatedUrl = $"/Home/Profile/{post.UserId}"
                });
                await _db.SaveChangesAsync();

                await _hubContext.Clients.Group(post.UserId).SendAsync("ReceiveNotification", new
                {
                    type       = "like",
                    message    = $"{name} reacted with {normalizedType}",
                    icon,
                    fromUserId = userId,
                    postId
                });
            }

            return Json(new { liked, likeCount, reactionType = normalizedType });
        }

        /// <summary>Thêm bình luận mới vào bài viết (kiểm tra quyền truy cập bài viết, giới hạn 2000 ký tự và thông báo SignalR).</summary>
        // POST /Home/AddComment
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> AddComment(int postId, string content)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Unauthorized();
            if (string.IsNullOrWhiteSpace(content)) return BadRequest();

            var post = await _db.Posts.FirstOrDefaultAsync(p => p.Id == postId);
            if (post == null) return NotFound();
            if (!await CanAccessPostAsync(post, user.Id)) return Forbid();

            var trimmed = content.Trim();
            if (trimmed.Length > 2000) trimmed = trimmed[..2000];

            var comment = new Comment
            {
                PostId    = postId,
                UserId    = user.Id,
                Content   = trimmed,
                CreatedAt = DateTime.UtcNow
            };
            _db.Comments.Add(comment);
            await _db.SaveChangesAsync();

            if (post.UserId != user.Id)
            {
                var name = $"{user.FirstName} {user.LastName}".Trim();

                _db.Notifications.Add(new Notification
                {
                    UserId     = post.UserId,
                    Content    = $"{name} commented on your post",
                    Type       = "comment",
                    RelatedUrl = $"/Home/Profile/{post.UserId}"
                });
                await _db.SaveChangesAsync();

                await _hubContext.Clients.Group(post.UserId).SendAsync("ReceiveNotification", new
                {
                    type       = "comment",
                    message    = $"{name} commented on your post",
                    icon       = "bi-chat-text-fill",
                    fromUserId = user.Id,
                    postId
                });
            }

            return Json(new
            {
                commentId        = comment.Id,
                authorName       = $"{user.FirstName} {user.LastName}".Trim(),
                authorAvatar     = user.ProfilePictureUrl,
                content          = comment.Content,
                formattedContent = HtmlFormatter.FormatPostContent(comment.Content).ToString(),
                createdAt        = comment.CreatedAt.ToString("MMM d")
            });
        }

        /// <summary>Lấy nội dung gốc & quyền riêng tư của bài viết để mở hộp thoại sửa (chỉ cho phép chủ bài viết).</summary>
        // GET /Home/GetPost/{id} — Restricted to post owner (used by Edit Post modal)
        [HttpGet]
        public async Task<IActionResult> GetPost(int id)
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Unauthorized();

            var post = await _db.Posts.FindAsync(id);
            if (post == null) return NotFound();
            if (post.UserId != userId) return Forbid();

            return Json(new { content = post.Content, privacy = post.Privacy });
        }

        /// <summary>Cập nhật nội dung và quyền riêng tư bài viết của chính chủ, trả về HTML đã định dạng an toàn.</summary>
        // POST /Home/EditPost
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> EditPost(int Id, string? Content, string? Privacy = null)
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Unauthorized();

            var post = await _db.Posts.FindAsync(Id);
            if (post == null) return NotFound();
            if (post.UserId != userId) return Forbid();

            var trimmed = (Content ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
                return Json(new { success = false, message = "Nội dung bài viết không được để trống." });
            if (trimmed.Length > 2000) trimmed = trimmed[..2000];

            post.Content = trimmed;
            if (!string.IsNullOrWhiteSpace(Privacy))
                post.Privacy = NormalizePrivacy(Privacy);
            post.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            var formatted = HtmlFormatter.FormatPostContent(post.Content).ToString();
            return Json(new { success = true, content = formatted, privacy = post.Privacy });
        }

        /// <summary>Xóa bình luận (cho phép chủ bình luận hoặc chủ bài viết thực hiện).</summary>
        // POST /Home/DeleteComment
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteComment(int commentId)
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Unauthorized();

            var comment = await _db.Comments.Include(c => c.Post).FirstOrDefaultAsync(c => c.Id == commentId);
            if (comment == null) return NotFound();

            if (comment.UserId != userId && comment.Post.UserId != userId)
                return Forbid();

            _db.Comments.Remove(comment);
            await _db.SaveChangesAsync();
            return Json(new { success = true });
        }

        /// <summary>Tải toàn bộ bình luận của một bài viết qua AJAX (có kiểm tra quyền truy cập bài viết).</summary>
        // GET /Home/AllComments?postId=X
        [HttpGet]
        public async Task<IActionResult> AllComments(int postId)
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Unauthorized();

            var post = await _db.Posts.FirstOrDefaultAsync(p => p.Id == postId);
            if (post == null) return NotFound();
            if (!await CanAccessPostAsync(post, userId)) return Forbid();

            var rawComments = await _db.Comments
                .Where(c => c.PostId == postId)
                .Include(c => c.User)
                .OrderBy(c => c.CreatedAt)
                .ToListAsync();

            var comments = rawComments.Select(c => new
            {
                id               = c.Id,
                content          = c.Content,
                formattedContent = HtmlFormatter.FormatPostContent(c.Content).ToString(),
                authorName       = $"{c.User.FirstName} {c.User.LastName}".Trim(),
                authorAvatar     = c.User.ProfilePictureUrl,
                isOwnComment     = c.UserId == userId || post.UserId == userId
            }).ToList();

            return Json(comments);
        }

        /// <summary>Ghi nhận phiếu bình chọn khảo sát (mỗi người chỉ vote 1 lần/Poll) và trả về tỷ lệ phần trăm mới.</summary>
        // POST /Home/VotePoll
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> VotePoll(int optionId)
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Unauthorized();

            var option = await _db.PollOptions
                .Include(o => o.Votes)
                .Include(o => o.Post).ThenInclude(p => p.PollOptions).ThenInclude(o => o.Votes)
                .FirstOrDefaultAsync(o => o.Id == optionId);

            if (option == null) return NotFound();
            if (!await CanAccessPostAsync(option.Post, userId)) return Forbid();

            var postId       = option.PostId;
            var allOptions   = option.Post.PollOptions.Select(o => o.Id).ToList();
            var existingVote = await _db.PollVotes
                .FirstOrDefaultAsync(v => allOptions.Contains(v.PollOptionId) && v.UserId == userId);

            if (existingVote != null)
                return Json(new { success = false, message = "Already voted." });

            _db.PollVotes.Add(new PollVote { PollOptionId = optionId, UserId = userId });
            await _db.SaveChangesAsync();

            var updatedPost = await _db.Posts
                .Include(p => p.PollOptions).ThenInclude(o => o.Votes)
                .FirstOrDefaultAsync(p => p.Id == postId);

            var totalVotes = updatedPost!.PollOptions.Sum(o => o.Votes.Count);
            var results    = updatedPost.PollOptions.Select(o => new
            {
                id         = o.Id,
                voteCount  = o.Votes.Count,
                percentage = totalVotes == 0 ? 0 : Math.Round((double)o.Votes.Count / totalVotes * 100, 1),
            }).ToList();

            return Json(new { success = true, totalVotes, results });
        }

        /// <summary>Bật/tắt theo dõi người dùng khác và đẩy thông báo SignalR khi có lượt theo dõi mới.</summary>
        // POST /Home/ToggleFollow
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> ToggleFollow(string userId)
        {
            var currentUserId = _userManager.GetUserId(User);
            if (currentUserId == null || string.IsNullOrWhiteSpace(userId) || currentUserId == userId)
                return BadRequest();

            var targetUser = await _userManager.FindByIdAsync(userId);
            if (targetUser == null || targetUser.IsBlocked)
                return NotFound();

            if (await IsBlockedEitherWayAsync(currentUserId, userId))
                return Forbid();

            var existing = await _db.Follows
                .FirstOrDefaultAsync(f => f.FollowerId == currentUserId && f.FollowedId == userId);

            if (existing != null)
                _db.Follows.Remove(existing);
            else
                _db.Follows.Add(new Follow { FollowerId = currentUserId, FollowedId = userId });

            await _db.SaveChangesAsync();

            var followerCount  = await _db.Follows.CountAsync(f => f.FollowedId == userId);
            var followingCount = await _db.Follows.CountAsync(f => f.FollowerId == userId);

            if (existing == null)
            {
                var currentUser = await _userManager.GetUserAsync(User);
                var name = $"{currentUser?.FirstName} {currentUser?.LastName}".Trim();

                _db.Notifications.Add(new Notification
                {
                    UserId     = userId,
                    Content    = $"{name} started following you",
                    Type       = "follow",
                    RelatedUrl = $"/Home/Profile/{currentUserId}"
                });
                await _db.SaveChangesAsync();

                await _hubContext.Clients.Group(userId).SendAsync("ReceiveNotification", new
                {
                    type       = "follow",
                    message    = $"{name} started following you",
                    icon       = "bi-person-plus-fill",
                    fromUserId = currentUserId
                });
            }

            return Json(new { followed = existing == null, followerCount, followingCount });
        }

        /// <summary>
        /// Trang cá nhân người dùng: chặn xem nếu bị đối phương chặn (trừ Admin/Moderator),
        /// lọc bài viết theo quyền riêng tư và ẩn địa chỉ email thật với người khác.
        /// </summary>
        // GET /Home/Profile/{id?}
        public async Task<IActionResult> Profile(string? id)
        {
            var currentUserId = _userManager.GetUserId(User)!;
            if (string.IsNullOrWhiteSpace(id)) id = currentUserId;

            var user = await _userManager.Users
                .Include(u => u.Followers)
                .Include(u => u.Following)
                .FirstOrDefaultAsync(u => u.Id == id);

            if (user == null) return NotFound();

            var isAdminOrMod = User.IsInRole("Admin") || User.IsInRole("Moderator");

            var isBlockedByTarget = await _db.BlockedUsers.AnyAsync(b => b.BlockerId == id && b.BlockedUserId == currentUserId);
            if ((isBlockedByTarget || user.IsBlocked) && !isAdminOrMod && id != currentUserId)
                return NotFound();

            var isBlockedByMe = await _db.BlockedUsers.AnyAsync(b => b.BlockerId == currentUserId && b.BlockedUserId == id);
            var isFollowing = await _db.Follows.AnyAsync(f => f.FollowerId == currentUserId && f.FollowedId == id);

            // Enforce post privacy on Profile page (prevent leaking private/followers-only posts)
            List<Post> posts;
            if (isBlockedByMe && !isAdminOrMod)
            {
                posts = new List<Post>();
            }
            else
            {
                posts = await _db.Posts
                    .Include(p => p.User)
                    .Include(p => p.Likes)
                    .Include(p => p.Comments).ThenInclude(c => c.User)
                    .Include(p => p.Media)
                    .Include(p => p.PollOptions).ThenInclude(o => o.Votes)
                    .Where(p => p.UserId == id
                             && (id == currentUserId
                                 || isAdminOrMod
                                 || p.Privacy == "public"
                                 || (p.Privacy == "followers" && isFollowing)))
                    .OrderByDescending(p => p.CreatedAt)
                    .ToListAsync();
            }

            var friendship = await _db.Friendships
                .FirstOrDefaultAsync(f => (f.RequesterId == currentUserId && f.ReceiverId == id) || (f.RequesterId == id && f.ReceiverId == currentUserId));

            string friendshipStatus = "None";
            int friendshipId = 0;
            if (friendship != null)
            {
                friendshipId = friendship.Id;
                if (friendship.Status == "Accepted")
                    friendshipStatus = "Friends";
                else if (friendship.RequesterId == currentUserId)
                    friendshipStatus = "PendingSent";
                else
                    friendshipStatus = "PendingReceived";
            }

            // Do not expose another user's private email address; display handle/username instead
            var isOwnProfile = id == currentUserId;
            var displayHandle = isOwnProfile
                ? (user.Email ?? user.UserName ?? "user")
                : (user.UserName?.Contains('@') == true ? user.UserName.Split('@')[0] : (user.UserName ?? "user"));

            // Lấy vai trò (Admin / Moderator) và danh sách chặn của người xem hiện tại
            var userRoles = (await _userManager.GetRolesAsync(user)).ToList();
            var myBlockedIds = await _db.BlockedUsers
                .Where(b => b.BlockerId == currentUserId || b.BlockedUserId == currentUserId)
                .Select(b => b.BlockerId == currentUserId ? b.BlockedUserId : b.BlockerId)
                .ToListAsync();
            var myBlockedSet = myBlockedIds.ToHashSet();

            // Nạp danh sách bạn bè (Accepted) của chủ trang cá nhân (lọc người bị khóa/chặn)
            var profileFriendships = await _db.Friendships
                .Include(f => f.Requester)
                .Include(f => f.Receiver)
                .Where(f => f.Status == "Accepted" && (f.RequesterId == id || f.ReceiverId == id))
                .OrderByDescending(f => f.AcceptedAt ?? f.CreatedAt)
                .ToListAsync();

            var profileFriends = new List<FriendUserViewModel>();
            foreach (var f in profileFriendships)
            {
                var other = f.RequesterId == id ? f.Receiver : f.Requester;
                if (other.IsBlocked || myBlockedSet.Contains(other.Id)) continue;
                profileFriends.Add(new FriendUserViewModel
                {
                    Id           = other.Id,
                    Name         = $"{other.FirstName} {other.LastName}".Trim(),
                    Avatar       = other.ProfilePictureUrl,
                    Bio          = other.Bio,
                    FriendshipId = f.Id,
                    FriendsSince = f.AcceptedAt
                });
            }

            // Tính danh sách bạn chung khi đang xem trang cá nhân của người khác
            var mutualFriends = new List<FriendUserViewModel>();
            if (!isOwnProfile)
            {
                var myFriendIds = await _db.Friendships
                    .Where(f => f.Status == "Accepted" && (f.RequesterId == currentUserId || f.ReceiverId == currentUserId))
                    .Select(f => f.RequesterId == currentUserId ? f.ReceiverId : f.RequesterId)
                    .ToListAsync();
                var myFriendSet = myFriendIds.ToHashSet();
                mutualFriends = profileFriends.Where(pf => myFriendSet.Contains(pf.Id)).ToList();
            }

            // Trích xuất lưới Ảnh & Video chỉ từ các bài viết mà người xem được phép thấy (đảm bảo quyền riêng tư)
            var imgExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".gif", ".webp" };
            var vidExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".webm", ".mov" };
            var mediaItems = new List<ProfileMediaItemViewModel>();
            foreach (var p in posts)
            {
                var urls = p.Media.Any()
                    ? p.Media.Select(m => m.ImageUrl)
                    : (!string.IsNullOrEmpty(p.ImageUrl) ? new[] { p.ImageUrl } : Array.Empty<string>());

                foreach (var url in urls)
                {
                    var ext = Path.GetExtension(url)?.ToLowerInvariant() ?? "";
                    if (imgExts.Contains(ext))
                        mediaItems.Add(new ProfileMediaItemViewModel { PostId = p.Id, Url = url, MediaType = "image", CreatedAt = p.CreatedAt });
                    else if (vidExts.Contains(ext))
                        mediaItems.Add(new ProfileMediaItemViewModel { PostId = p.Id, Url = url, MediaType = "video", CreatedAt = p.CreatedAt });
                }
            }

            // Riêng chính chủ: nạp tab "Bài viết đã thích" và danh sách "Tài khoản đã chặn" để quản lý nhanh
            var likedPosts = new List<PostFeedViewModel>();
            var blockedList = new List<BlockedUserItemViewModel>();
            if (isOwnProfile)
            {
                var myFollowingIds = await _db.Follows
                    .Where(f => f.FollowerId == currentUserId)
                    .Select(f => f.FollowedId)
                    .ToListAsync();
                var myFollowingSet = myFollowingIds.ToHashSet();

                var likedPostIds = await _db.PostLikes
                    .Where(l => l.UserId == currentUserId)
                    .OrderByDescending(l => l.LikedAt)
                    .Select(l => l.PostId)
                    .Take(30)
                    .ToListAsync();

                if (likedPostIds.Any())
                {
                    var likedPostEntities = await _db.Posts
                        .Include(p => p.User)
                        .Include(p => p.Likes)
                        .Include(p => p.Comments).ThenInclude(c => c.User)
                        .Include(p => p.Media)
                        .Include(p => p.PollOptions).ThenInclude(o => o.Votes)
                        .Where(p => likedPostIds.Contains(p.Id)
                                 && !p.User.IsBlocked
                                 && !myBlockedIds.Contains(p.UserId)
                                 && (p.Privacy == "public"
                                     || p.UserId == currentUserId
                                     || (p.Privacy == "followers" && myFollowingIds.Contains(p.UserId))))
                        .ToListAsync();

                    var orderMap = likedPostIds
                        .Select((pid, idx) => new { pid, idx })
                        .GroupBy(x => x.pid)
                        .ToDictionary(g => g.Key, g => g.First().idx);

                    likedPosts = likedPostEntities
                        .OrderBy(p => orderMap.TryGetValue(p.Id, out var ord) ? ord : int.MaxValue)
                        .Select(p => MapPostToViewModel(p, currentUserId, myFollowingSet))
                        .ToList();
                }

                blockedList = await _db.BlockedUsers
                    .Include(b => b.Blocked)
                    .Where(b => b.BlockerId == currentUserId)
                    .OrderByDescending(b => b.CreatedAt)
                    .Select(b => new BlockedUserItemViewModel
                    {
                        UserId    = b.BlockedUserId,
                        FullName  = (b.Blocked.FirstName + " " + b.Blocked.LastName).Trim(),
                        Avatar    = b.Blocked.ProfilePictureUrl,
                        BlockedAt = b.CreatedAt
                    })
                    .ToListAsync();
            }

            var vm = new ProfileViewModel
            {
                UserId             = user.Id,
                FirstName          = user.FirstName,
                LastName           = user.LastName,
                Email              = displayHandle,
                Bio                = user.Bio,
                ProfilePictureUrl  = user.ProfilePictureUrl,
                CreatedAt          = user.CreatedAt,
                PostCount          = posts.Count,
                IsOwnProfile       = isOwnProfile,
                IsOnline           = NexusHub.IsUserOnline(user.Id),
                Roles              = userRoles,
                TotalLikesReceived = posts.Sum(p => p.Likes.Count),
                FriendCount        = profileFriends.Count,
                MutualFriendCount  = mutualFriends.Count,
                FriendshipStatus   = friendshipStatus,
                FriendshipId       = friendshipId,
                Posts              = posts.Select(p => MapPostToViewModel(p, currentUserId)).ToList(),
                MediaItems         = mediaItems,
                Friends            = profileFriends,
                MutualFriends      = mutualFriends,
                LikedPosts         = likedPosts,
                BlockedUsers       = blockedList
            };

            ViewBag.IsFollowing    = isFollowing;
            ViewBag.FollowerCount  = user.Followers.Count;
            ViewBag.FollowingCount = user.Following.Count;
            ViewBag.IsBlockedByMe  = isBlockedByMe;

            return View(vm);
        }

        /// <summary>
        /// Cập nhật nhanh Họ tên, tiểu sử và ảnh đại diện ngay từ Modal trên trang Profile (qua AJAX + CSRF).
        /// </summary>
        // POST /Home/QuickUpdateProfile
        [HttpPost, ValidateAntiForgeryToken]
        [EnableRateLimiting("upload")]
        public async Task<IActionResult> QuickUpdateProfile(string firstName, string lastName, string? bio, IFormFile? profilePictureFile)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Unauthorized();

            firstName = (firstName ?? string.Empty).Trim();
            lastName  = (lastName ?? string.Empty).Trim();
            bio       = bio?.Trim();

            if (string.IsNullOrEmpty(firstName) || string.IsNullOrEmpty(lastName))
                return Json(new { success = false, message = "Họ và tên không được để trống." });

            if (firstName.Length > 50 || lastName.Length > 50)
                return Json(new { success = false, message = "Họ và tên không được vượt quá 50 ký tự." });

            if (bio != null && bio.Length > 500)
                return Json(new { success = false, message = "Tiểu sử không được vượt quá 500 ký tự." });

            if (profilePictureFile != null && profilePictureFile.Length > 0)
            {
                var check = await FileSecurityHelper.ValidateAvatarAsync(profilePictureFile);
                if (!check.IsValid)
                    return Json(new { success = false, message = check.ErrorMessage ?? "Ảnh đại diện không hợp lệ." });

                var uploadsDir = Path.Combine(_env.WebRootPath, "uploads");
                Directory.CreateDirectory(uploadsDir);
                var fileName = $"avatar_{user.Id}_{FileSecurityHelper.CreateSafeFileName(profilePictureFile.FileName, check.NormalizedExtension)}";
                using (var stream = new FileStream(Path.Combine(uploadsDir, fileName), FileMode.Create))
                {
                    await profilePictureFile.CopyToAsync(stream);
                }

                // Xóa ảnh đại diện cũ an toàn (kiểm tra đường dẫn trong wwwroot)
                if (!string.IsNullOrEmpty(user.ProfilePictureUrl)
                    && user.ProfilePictureUrl.StartsWith("/uploads/", StringComparison.Ordinal)
                    && FileSecurityHelper.TryGetSafePath(_env.WebRootPath, user.ProfilePictureUrl, out var oldPath)
                    && System.IO.File.Exists(oldPath))
                {
                    try { System.IO.File.Delete(oldPath); } catch { /* ignore */ }
                }

                user.ProfilePictureUrl = $"/uploads/{fileName}";
            }

            user.FirstName = firstName;
            user.LastName  = lastName;
            user.Bio       = bio;

            var updateRes = await _userManager.UpdateAsync(user);
            if (!updateRes.Succeeded)
                return Json(new { success = false, message = "Không thể lưu thay đổi lúc này." });

            return Json(new
            {
                success           = true,
                message           = "Cập nhật hồ sơ thành công!",
                firstName         = user.FirstName,
                lastName          = user.LastName,
                bio               = user.Bio ?? "",
                profilePictureUrl = user.ProfilePictureUrl
            });
        }

        // ── GET /Home/GetFollowers ────────────────────────────────────
        [HttpGet]
        public async Task<IActionResult> GetFollowers(string userId)
        {
            var currentUserId = _userManager.GetUserId(User);
            if (currentUserId == null || string.IsNullOrWhiteSpace(userId)) return BadRequest();

            if (userId != currentUserId && await IsBlockedEitherWayAsync(currentUserId, userId))
                return Forbid();

            var blockedUserIds = await _db.BlockedUsers
                .Where(b => b.BlockerId == currentUserId || b.BlockedUserId == currentUserId)
                .Select(b => b.BlockerId == currentUserId ? b.BlockedUserId : b.BlockerId)
                .ToListAsync();

            var followers = await _db.Follows
                .Where(f => f.FollowedId == userId && !f.Follower.IsBlocked && !blockedUserIds.Contains(f.FollowerId))
                .Include(f => f.Follower)
                .OrderByDescending(f => f.CreatedAt)
                .Select(f => new
                {
                    id             = f.Follower.Id,
                    name           = (f.Follower.FirstName + " " + f.Follower.LastName).Trim(),
                    avatar         = f.Follower.ProfilePictureUrl,
                    bio            = f.Follower.Bio ?? "Nexus user",
                    isFollowedByMe = _db.Follows.Any(x => x.FollowerId == currentUserId && x.FollowedId == f.Follower.Id),
                    isMe           = f.Follower.Id == currentUserId
                })
                .ToListAsync();

            return Json(followers);
        }

        // ── GET /Home/GetFollowing ────────────────────────────────────
        [HttpGet]
        public async Task<IActionResult> GetFollowing(string userId)
        {
            var currentUserId = _userManager.GetUserId(User);
            if (currentUserId == null || string.IsNullOrWhiteSpace(userId)) return BadRequest();

            if (userId != currentUserId && await IsBlockedEitherWayAsync(currentUserId, userId))
                return Forbid();

            var blockedUserIds = await _db.BlockedUsers
                .Where(b => b.BlockerId == currentUserId || b.BlockedUserId == currentUserId)
                .Select(b => b.BlockerId == currentUserId ? b.BlockedUserId : b.BlockerId)
                .ToListAsync();

            var following = await _db.Follows
                .Where(f => f.FollowerId == userId && !f.Followed.IsBlocked && !blockedUserIds.Contains(f.FollowedId))
                .Include(f => f.Followed)
                .OrderByDescending(f => f.CreatedAt)
                .Select(f => new
                {
                    id             = f.Followed.Id,
                    name           = (f.Followed.FirstName + " " + f.Followed.LastName).Trim(),
                    avatar         = f.Followed.ProfilePictureUrl,
                    bio            = f.Followed.Bio ?? "Nexus user",
                    isFollowedByMe = _db.Follows.Any(x => x.FollowerId == currentUserId && x.FollowedId == f.Followed.Id),
                    isMe           = f.Followed.Id == currentUserId
                })
                .ToListAsync();

            return Json(following);
        }

        /// <summary>API cuộn vô hạn (Infinite Scroll): tải thêm mỗi lần 10 bài viết tiếp theo sau 20 bài ban đầu.</summary>
        // GET /Home/GetMorePosts
        public async Task<IActionResult> GetMorePosts(int page = 1)
        {
            const int initialFeedCount = 20;
            const int pageSize = 10;
            page = Math.Max(1, page);
            var currentUserId = _userManager.GetUserId(User);

            var followingIds = await _db.Follows
                .Where(f => f.FollowerId == currentUserId)
                .Select(f => f.FollowedId)
                .ToListAsync();
            var followingSet = followingIds.ToHashSet();

            var blockedUserIds = await _db.BlockedUsers
                .Where(b => b.BlockerId == currentUserId || b.BlockedUserId == currentUserId)
                .Select(b => b.BlockerId == currentUserId ? b.BlockedUserId : b.BlockerId)
                .ToListAsync();

            // Skip past initial 20 posts from Index so page=1 fetches posts 21-30 (fixes duplicate posts bug)
            var skipCount = initialFeedCount + (page - 1) * pageSize;

            var posts = await _db.Posts
                .Include(p => p.User)
                .Include(p => p.Likes)
                .Include(p => p.Media)
                .Include(p => p.Comments).ThenInclude(c => c.User)
                .Include(p => p.PollOptions).ThenInclude(o => o.Votes)
                .Where(p => !p.User.IsBlocked
                         && !blockedUserIds.Contains(p.UserId)
                         && (p.Privacy == "public"
                             || p.UserId == currentUserId
                             || (p.Privacy == "followers" && followingIds.Contains(p.UserId))))
                .OrderByDescending(p => p.CreatedAt)
                .Skip(skipCount)
                .Take(pageSize)
                .ToListAsync();

            if (!posts.Any()) return NoContent();

            var viewModels = posts.Select(p => MapPostToViewModel(p, currentUserId, followingSet)).ToList();
            return PartialView("_PostList", viewModels);
        }

        /// <summary>Tìm kiếm người dùng và bài viết theo từ khóa (tôn trọng quyền riêng tư bài viết và danh sách chặn).</summary>
        // GET /Home/Search
        public async Task<IActionResult> Search(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return RedirectToAction("Index");

            var queryTrimmed = query.Trim();
            if (queryTrimmed.Length > 100) queryTrimmed = queryTrimmed[..100];
            var queryLower = queryTrimmed.ToLower();
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            var blockedUserIds = currentUserId != null
                ? await _db.BlockedUsers
                    .Where(b => b.BlockerId == currentUserId || b.BlockedUserId == currentUserId)
                    .Select(b => b.BlockerId == currentUserId ? b.BlockedUserId : b.BlockerId)
                    .ToListAsync()
                : new List<string>();

            var users = await _userManager.Users
                .Where(u => !u.IsBlocked
                         && !blockedUserIds.Contains(u.Id)
                         && ((u.FirstName + " " + u.LastName).ToLower().Contains(queryLower)
                             || (u.UserName != null && u.UserName.ToLower().Contains(queryLower))
                             || (u.Email != null && u.Email.ToLower().Contains(queryLower))))
                .Take(20)
                .ToListAsync();

            var friendships = currentUserId != null
                ? await _db.Friendships.Where(f => f.RequesterId == currentUserId || f.ReceiverId == currentUserId).ToListAsync()
                : new List<Friendship>();
            var follows = currentUserId != null
                ? await _db.Follows.Where(f => f.FollowerId == currentUserId).Select(f => f.FollowedId).ToListAsync()
                : new List<string>();

            var searchUsers = users.Select(u =>
            {
                var friendship = friendships.FirstOrDefault(f => f.RequesterId == u.Id || f.ReceiverId == u.Id);
                string status = "None";
                int friendshipId = 0;

                if (friendship != null)
                {
                    friendshipId = friendship.Id;
                    if (friendship.Status == "Accepted")
                        status = "Friends";
                    else if (friendship.RequesterId == currentUserId)
                        status = "PendingSent";
                    else
                        status = "PendingReceived";
                }

                var handle = u.UserName?.Contains('@') == true ? u.UserName.Split('@')[0] : (u.UserName ?? "user");

                return new SearchUserViewModel
                {
                    Id                = u.Id,
                    FirstName         = u.FirstName,
                    LastName          = u.LastName,
                    Email             = handle,
                    ProfilePictureUrl = u.ProfilePictureUrl,
                    FriendshipStatus  = status,
                    FriendshipId      = friendshipId,
                    IsFollowing       = follows.Contains(u.Id)
                };
            }).ToList();

            // Respect Privacy & BlockedUsers in search results AND include navigations for complete rendering
            var posts = await _db.Posts
                .Include(p => p.User)
                .Include(p => p.Likes)
                .Include(p => p.Media)
                .Include(p => p.Comments).ThenInclude(c => c.User)
                .Include(p => p.PollOptions).ThenInclude(o => o.Votes)
                .Where(p => !p.User.IsBlocked
                         && !blockedUserIds.Contains(p.UserId)
                         && (p.Privacy == "public"
                             || p.UserId == currentUserId
                             || (p.Privacy == "followers" && follows.Contains(p.UserId)))
                         && p.Content.ToLower().Contains(queryLower))
                .OrderByDescending(p => p.CreatedAt)
                .Take(20)
                .ToListAsync();

            var vm = new SearchViewModel
            {
                Query = queryTrimmed,
                Users = searchUsers,
                Posts = posts
            };

            return View(vm);
        }

        // ── GET /Home/Settings ────────────────────────────────────
        public async Task<IActionResult> Settings()
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return NotFound();

            var hasPassword = await _userManager.HasPasswordAsync(user);

            var vm = new SettingsViewModel
            {
                FirstName         = user.FirstName,
                LastName          = user.LastName,
                Bio               = user.Bio,
                ProfilePictureUrl = user.ProfilePictureUrl,
                HasPassword       = hasPassword
            };
            return View(vm);
        }

        /// <summary>Cập nhật Họ tên, tiểu sử và ảnh đại diện (xác thực Magic Bytes ảnh <= 5MB và xóa ảnh cũ an toàn).</summary>
        // ── POST /Home/Settings ───────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        [EnableRateLimiting("upload")]
        public async Task<IActionResult> Settings(SettingsViewModel model)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return NotFound();

            model.HasPassword = await _userManager.HasPasswordAsync(user);
            model.ProfilePictureUrl = user.ProfilePictureUrl;

            if (!ModelState.IsValid) return View(model);

            if (model.ProfilePictureFile != null && model.ProfilePictureFile.Length > 0)
            {
                var check = await FileSecurityHelper.ValidateAvatarAsync(model.ProfilePictureFile);
                if (!check.IsValid)
                {
                    ModelState.AddModelError(nameof(model.ProfilePictureFile), check.ErrorMessage ?? "Ảnh đại diện không hợp lệ.");
                    return View(model);
                }

                var uploadsDir = Path.Combine(_env.WebRootPath, "uploads");
                Directory.CreateDirectory(uploadsDir);
                var fileName = $"avatar_{user.Id}_{FileSecurityHelper.CreateSafeFileName(model.ProfilePictureFile.FileName, check.NormalizedExtension)}";
                using (var stream = new FileStream(Path.Combine(uploadsDir, fileName), FileMode.Create))
                {
                    await model.ProfilePictureFile.CopyToAsync(stream);
                }

                if (!string.IsNullOrEmpty(user.ProfilePictureUrl)
                    && user.ProfilePictureUrl.StartsWith("/uploads/", StringComparison.Ordinal)
                    && FileSecurityHelper.TryGetSafePath(_env.WebRootPath, user.ProfilePictureUrl, out var oldFilePath)
                    && System.IO.File.Exists(oldFilePath))
                {
                    try { System.IO.File.Delete(oldFilePath); } catch { /* ignore */ }
                }

                user.ProfilePictureUrl = $"/uploads/{fileName}";
            }

            user.FirstName = model.FirstName.Trim();
            user.LastName  = model.LastName.Trim();
            user.Bio       = model.Bio?.Trim();

            await _userManager.UpdateAsync(user);
            TempData["SettingsSuccess"] = "Profile updated successfully!";
            return RedirectToAction("Settings");
        }

        // ── GET /Home/Notifications ───────────────────────────────
        public async Task<IActionResult> Notifications()
        {
            var currentUserId = _userManager.GetUserId(User);
            var notifs = await _db.Notifications
                .Where(n => n.UserId == currentUserId)
                .OrderByDescending(n => n.CreatedAt)
                .Take(50)
                .ToListAsync();

            var vm = notifs.Select(n => new NotificationViewModel
            {
                Id         = n.Id,
                Content    = n.Content,
                Type       = n.Type,
                RelatedUrl = n.RelatedUrl,
                IsRead     = n.IsRead,
                CreatedAt  = n.CreatedAt
            }).ToList();

            var unread = notifs.Where(n => !n.IsRead).ToList();
            if (unread.Any())
            {
                foreach (var u in unread) u.IsRead = true;
                await _db.SaveChangesAsync();
            }

            return View(vm);
        }

        // ── POST /Home/MarkNotificationsRead ─────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> MarkNotificationsRead()
        {
            var currentUserId = _userManager.GetUserId(User);
            var unread = await _db.Notifications
                .Where(n => n.UserId == currentUserId && !n.IsRead)
                .ToListAsync();
            foreach (var n in unread) n.IsRead = true;
            if (unread.Any()) await _db.SaveChangesAsync();
            return Ok();
        }

        /// <summary>Đăng Story ảnh/video tồn tại 24h (xác thực Magic Bytes và lưu vào wwwroot/uploads/stories).</summary>
        // ── POST /Home/CreateStory ────────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        [EnableRateLimiting("upload")]
        public async Task<IActionResult> CreateStory(IFormFile mediaFile)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return RedirectToAction("Login", "Account");

            var check = await FileSecurityHelper.ValidateStoryMediaAsync(mediaFile);
            if (!check.IsValid)
            {
                TempData["FeedError"] = check.ErrorMessage ?? "Tệp Story không hợp lệ.";
                return RedirectToAction("Index");
            }

            var uploadsDir = Path.Combine(_env.WebRootPath, "uploads", "stories");
            Directory.CreateDirectory(uploadsDir);

            var fileName = $"story_{FileSecurityHelper.CreateSafeFileName(mediaFile.FileName, check.NormalizedExtension)}";
            using (var stream = new FileStream(Path.Combine(uploadsDir, fileName), FileMode.Create))
            {
                await mediaFile.CopyToAsync(stream);
            }

            var story = new Story
            {
                UserId    = user.Id,
                MediaUrl  = $"/uploads/stories/{fileName}",
                MediaType = check.MediaCategory,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            };

            _db.Stories.Add(story);
            await _db.SaveChangesAsync();
            TempData["CreatePostSuccess"] = "Story posted successfully!";

            return RedirectToAction("Index");
        }

        // ── POST /Home/DeleteStory ────────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteStory(int storyId)
        {
            var userId = _userManager.GetUserId(User);
            var story = await _db.Stories.FirstOrDefaultAsync(s => s.Id == storyId && s.UserId == userId);
            if (story == null)
                return Json(new { success = false, message = "Story not found or not yours." });

            if (FileSecurityHelper.TryGetSafePath(_env.WebRootPath, story.MediaUrl, out var filePath)
                && System.IO.File.Exists(filePath))
            {
                try { System.IO.File.Delete(filePath); } catch { /* ignore */ }
            }

            _db.Stories.Remove(story);
            await _db.SaveChangesAsync();
            return Json(new { success = true });
        }

        // ── POST /Home/DeleteAllStories ────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteAllStories()
        {
            var userId = _userManager.GetUserId(User);
            var stories = await _db.Stories.Where(s => s.UserId == userId).ToListAsync();

            if (!stories.Any()) return Json(new { success = false, message = "No stories found." });

            foreach (var story in stories)
            {
                if (FileSecurityHelper.TryGetSafePath(_env.WebRootPath, story.MediaUrl, out var filePath)
                    && System.IO.File.Exists(filePath))
                {
                    try { System.IO.File.Delete(filePath); } catch { /* ignore */ }
                }
            }

            _db.Stories.RemoveRange(stories);
            await _db.SaveChangesAsync();
            return Json(new { success = true });
        }

        /// <summary>Gửi lời mời kết bạn, tự động theo dõi và đẩy sự kiện cập nhật giao diện + thông báo qua SignalR.</summary>
        // ── POST /Home/AddFriend ──────────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> AddFriend(string targetUserId)
        {
            var currentUserId = _userManager.GetUserId(User);
            if (currentUserId == null || string.IsNullOrWhiteSpace(targetUserId) || currentUserId == targetUserId)
                return BadRequest();

            var targetUser = await _userManager.FindByIdAsync(targetUserId);
            if (targetUser == null || targetUser.IsBlocked)
                return Json(new { success = false, message = "Người dùng không tồn tại." });

            if (await IsBlockedEitherWayAsync(currentUserId, targetUserId))
                return Json(new { success = false, message = "Không thể gửi lời mời kết bạn." });

            var existing = await _db.Friendships.FirstOrDefaultAsync(f =>
                (f.RequesterId == currentUserId && f.ReceiverId == targetUserId) ||
                (f.RequesterId == targetUserId && f.ReceiverId == currentUserId));

            if (existing != null)
                return Json(new { success = false, message = "Friendship already exists or pending." });

            var friendship = new Friendship
            {
                RequesterId = currentUserId,
                ReceiverId  = targetUserId,
                Status      = "Pending",
                CreatedAt   = DateTime.UtcNow
            };

            _db.Friendships.Add(friendship);

            var existingFollow = await _db.Follows.FirstOrDefaultAsync(f => f.FollowerId == currentUserId && f.FollowedId == targetUserId);
            if (existingFollow == null)
            {
                _db.Follows.Add(new Follow { FollowerId = currentUserId, FollowedId = targetUserId });
            }

            await _db.SaveChangesAsync();

            var currentUser = await _userManager.GetUserAsync(User);
            var name = $"{currentUser?.FirstName} {currentUser?.LastName}".Trim();

            _db.Notifications.Add(new Notification
            {
                UserId     = targetUserId,
                Content    = $"{name} sent you a friend request",
                Type       = "friend",
                RelatedUrl = $"/Home/Profile/{currentUserId}"
            });
            await _db.SaveChangesAsync();

            await _hubContext.Clients.Group(targetUserId).SendAsync("FriendshipUpdated", new
            {
                status       = "PendingReceived",
                fromUserId   = currentUserId,
                friendshipId = friendship.Id
            });

            await _hubContext.Clients.Group(targetUserId).SendAsync("ReceiveNotification", new
            {
                type       = "friend",
                message    = $"{name} sent you a friend request",
                icon       = "bi-person-add",
                fromUserId = currentUserId
            });

            return Json(new { success = true, status = "PendingSent", friendshipId = friendship.Id });
        }

        /// <summary>Chấp nhận lời mời kết bạn, thiết lập theo dõi 2 chiều và thông báo thời gian thực cho người gửi.</summary>
        // ── POST /Home/AcceptFriend ───────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> AcceptFriend(int friendshipId)
        {
            var currentUserId = _userManager.GetUserId(User);
            var friendship = await _db.Friendships.FindAsync(friendshipId);

            if (friendship == null)
                return Json(new { success = false, message = "Friend request no longer exists." });

            if (friendship.ReceiverId != currentUserId || friendship.Status != "Pending")
                return BadRequest();

            if (await IsBlockedEitherWayAsync(currentUserId!, friendship.RequesterId))
                return Forbid();

            friendship.Status     = "Accepted";
            friendship.AcceptedAt = DateTime.UtcNow;

            var f1 = await _db.Follows.FirstOrDefaultAsync(f => f.FollowerId == friendship.RequesterId && f.FollowedId == friendship.ReceiverId);
            if (f1 == null) _db.Follows.Add(new Follow { FollowerId = friendship.RequesterId, FollowedId = friendship.ReceiverId });

            var f2 = await _db.Follows.FirstOrDefaultAsync(f => f.FollowerId == friendship.ReceiverId && f.FollowedId == friendship.RequesterId);
            if (f2 == null) _db.Follows.Add(new Follow { FollowerId = friendship.ReceiverId, FollowedId = friendship.RequesterId });

            await _db.SaveChangesAsync();

            var currentUser = await _userManager.GetUserAsync(User);
            var name = $"{currentUser?.FirstName} {currentUser?.LastName}".Trim();

            _db.Notifications.Add(new Notification
            {
                UserId     = friendship.RequesterId,
                Content    = $"{name} accepted your friend request",
                Type       = "friend",
                RelatedUrl = $"/Home/Profile/{currentUserId}"
            });
            await _db.SaveChangesAsync();

            await _hubContext.Clients.Group(friendship.RequesterId).SendAsync("FriendshipUpdated", new
            {
                status       = "Friends",
                fromUserId   = currentUserId,
                friendshipId = friendship.Id
            });

            await _hubContext.Clients.Group(friendship.RequesterId).SendAsync("ReceiveNotification", new
            {
                type       = "friend",
                message    = $"{name} accepted your friend request",
                icon       = "bi-person-check-fill",
                fromUserId = currentUserId
            });

            return Json(new { success = true, status = "Friends", friendshipId = friendship.Id });
        }

        // ── POST /Home/DeclineFriend ──────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> DeclineFriend(int friendshipId)
        {
            var currentUserId = _userManager.GetUserId(User);
            var friendship = await _db.Friendships.FindAsync(friendshipId);

            if (friendship == null)
                return Json(new { success = true, status = "None" });

            if (friendship.ReceiverId != currentUserId && friendship.RequesterId != currentUserId)
                return BadRequest();

            var otherUserId = friendship.RequesterId == currentUserId ? friendship.ReceiverId : friendship.RequesterId;

            _db.Friendships.Remove(friendship);
            await _db.SaveChangesAsync();

            await _hubContext.Clients.Group(otherUserId).SendAsync("FriendshipUpdated", new
            {
                status     = "None",
                fromUserId = currentUserId
            });

            return Json(new { success = true, status = "None" });
        }

        // ── POST /Home/RemoveFriend ───────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> RemoveFriend(int friendshipId)
        {
            var currentUserId = _userManager.GetUserId(User);
            var friendship = await _db.Friendships.FindAsync(friendshipId);

            if (friendship == null)
                return Json(new { success = true, status = "None" });

            if (friendship.ReceiverId != currentUserId && friendship.RequesterId != currentUserId)
                return BadRequest();

            var otherUserId = friendship.RequesterId == currentUserId ? friendship.ReceiverId : friendship.RequesterId;

            _db.Friendships.Remove(friendship);

            var f1 = await _db.Follows.FirstOrDefaultAsync(f => f.FollowerId == friendship.RequesterId && f.FollowedId == friendship.ReceiverId);
            if (f1 != null) _db.Follows.Remove(f1);

            var f2 = await _db.Follows.FirstOrDefaultAsync(f => f.FollowerId == friendship.ReceiverId && f.FollowedId == friendship.RequesterId);
            if (f2 != null) _db.Follows.Remove(f2);

            await _db.SaveChangesAsync();

            await _hubContext.Clients.Group(otherUserId).SendAsync("FriendshipUpdated", new
            {
                status     = "None",
                fromUserId = currentUserId
            });

            return Json(new { success = true, status = "None" });
        }

        // ── POST /Home/ToggleStoryLike ────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> ToggleStoryLike(int storyId, string type = "like")
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Unauthorized();

            var normalizedType = AllowedReactions.Contains(type ?? "") ? type!.ToLowerInvariant() : "like";

            var story = await _db.Stories.Include(s => s.User).FirstOrDefaultAsync(s => s.Id == storyId);
            if (story == null || story.ExpiresAt <= DateTime.UtcNow) return NotFound();

            if (story.UserId != userId && await IsBlockedEitherWayAsync(userId, story.UserId))
                return Forbid();

            var existingLike = await _db.StoryLikes.FirstOrDefaultAsync(l => l.StoryId == storyId && l.UserId == userId);

            bool liked = false;
            string finalType = normalizedType;

            if (existingLike != null)
            {
                if (existingLike.ReactionType == normalizedType)
                {
                    _db.StoryLikes.Remove(existingLike);
                    finalType = "";
                }
                else
                {
                    existingLike.ReactionType = normalizedType;
                    existingLike.LikedAt = DateTime.UtcNow;
                    liked = true;
                }
            }
            else
            {
                _db.StoryLikes.Add(new StoryLike { StoryId = storyId, UserId = userId, ReactionType = normalizedType });
                liked = true;

                if (story.UserId != userId)
                {
                    var currentUser = await _userManager.GetUserAsync(User);
                    var name = $"{currentUser?.FirstName} {currentUser?.LastName}".Trim();

                    _db.Notifications.Add(new Notification
                    {
                        UserId     = story.UserId,
                        Content    = $"{name} reacted to your story",
                        Type       = "story_like",
                        RelatedUrl = "/"
                    });

                    await _hubContext.Clients.Group(story.UserId).SendAsync("ReceiveNotification", new
                    {
                        type    = "story_like",
                        message = $"{name} reacted to your story",
                        icon    = "bi-heart-fill"
                    });
                }
            }

            await _db.SaveChangesAsync();
            return Json(new { success = true, liked, reactionType = finalType });
        }

        // ── POST /Home/RecordStoryView ────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> RecordStoryView(int storyId)
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Unauthorized();

            var story = await _db.Stories.FindAsync(storyId);
            if (story == null || story.ExpiresAt <= DateTime.UtcNow) return NotFound();

            if (story.UserId == userId) return Ok();
            if (await IsBlockedEitherWayAsync(userId, story.UserId)) return Forbid();

            var existingView = await _db.StoryViews.FirstOrDefaultAsync(v => v.StoryId == storyId && v.UserId == userId);
            if (existingView == null)
            {
                _db.StoryViews.Add(new StoryView { StoryId = storyId, UserId = userId });
                await _db.SaveChangesAsync();
            }

            return Ok();
        }

        // ── GET /Home/Friends ─────────────────────────────────────────
        public async Task<IActionResult> Friends()
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Unauthorized();

            var blockedUserIds = await _db.BlockedUsers
                .Where(b => b.BlockerId == userId || b.BlockedUserId == userId)
                .Select(b => b.BlockerId == userId ? b.BlockedUserId : b.BlockerId)
                .ToListAsync();

            var friendships = await _db.Friendships
                .Include(f => f.Requester)
                .Include(f => f.Receiver)
                .Where(f => f.RequesterId == userId || f.ReceiverId == userId)
                .ToListAsync();

            var model = new FriendsPageViewModel();

            foreach (var f in friendships)
            {
                var isRequester = f.RequesterId == userId;
                var otherUser = isRequester ? f.Receiver : f.Requester;

                if (otherUser.IsBlocked || blockedUserIds.Contains(otherUser.Id))
                    continue;

                var vm = new FriendUserViewModel
                {
                    Id           = otherUser.Id,
                    Name         = $"{otherUser.FirstName} {otherUser.LastName}".Trim(),
                    Avatar       = otherUser.ProfilePictureUrl,
                    Bio          = otherUser.Bio,
                    FriendshipId = f.Id,
                    FriendsSince = f.AcceptedAt
                };

                if (f.Status == "Accepted")
                {
                    model.Friends.Add(vm);
                }
                else if (f.Status == "Pending" && !isRequester)
                {
                    model.PendingRequests.Add(vm);
                }
            }

            return View(model);
        }

        /// <summary>Báo cáo bài viết vi phạm vào hàng đợi kiểm duyệt (ngăn báo cáo trùng lặp hoặc tự báo cáo bài mình).</summary>
        // ── Report a Post (FR12) ──────────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> ReportPost(int postId, string reason)
        {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier)!;

            var cleanReason = (reason ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanReason))
                return Json(new { success = false, message = "Vui lòng chọn lý do báo cáo." });
            if (cleanReason.Length > 500) cleanReason = cleanReason[..500];

            var post = await _db.Posts.FindAsync(postId);
            if (post == null || !await CanAccessPostAsync(post, currentUserId))
                return Json(new { success = false, message = "Bài viết không tồn tại." });

            if (post.UserId == currentUserId)
                return Json(new { success = false, message = "Không thể tự báo cáo bài viết của mình." });

            var existing = await _db.Reports
                .AnyAsync(r => r.ReporterId == currentUserId && r.TargetPostId == postId && r.Status == "Pending");
            if (existing)
                return Json(new { success = false, message = "Bạn đã báo cáo bài viết này rồi." });

            _db.Reports.Add(new Report
            {
                ReporterId   = currentUserId,
                TargetPostId = postId,
                TargetUserId = post.UserId,
                Reason       = cleanReason,
                Status       = "Pending",
                CreatedAt    = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
            return Json(new { success = true, message = "Báo cáo đã được gửi. Cảm ơn bạn!" });
        }

        /// <summary>Chặn người dùng khác và tự động gỡ bỏ toàn bộ quan hệ theo dõi / kết bạn giữa hai bên.</summary>
        // ── Block User (BR04) ─────────────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> BlockUser(string userId)
        {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
            if (string.IsNullOrWhiteSpace(userId) || userId == currentUserId)
                return Json(new { success = false, message = "Không thể tự chặn bản thân." });

            var targetExists = await _db.Users.AnyAsync(u => u.Id == userId);
            if (!targetExists)
                return Json(new { success = false, message = "Người dùng không tồn tại." });

            var already = await _db.BlockedUsers
                .AnyAsync(b => b.BlockerId == currentUserId && b.BlockedUserId == userId);
            if (!already)
            {
                _db.BlockedUsers.Add(new BlockedUser
                {
                    BlockerId     = currentUserId,
                    BlockedUserId = userId,
                    CreatedAt     = DateTime.UtcNow
                });

                // Remove any existing follows and friendships between the two users
                var followsToRemove = await _db.Follows
                    .Where(f => (f.FollowerId == currentUserId && f.FollowedId == userId)
                             || (f.FollowerId == userId && f.FollowedId == currentUserId))
                    .ToListAsync();
                if (followsToRemove.Any()) _db.Follows.RemoveRange(followsToRemove);

                var friendshipsToRemove = await _db.Friendships
                    .Where(f => (f.RequesterId == currentUserId && f.ReceiverId == userId)
                             || (f.RequesterId == userId && f.ReceiverId == currentUserId))
                    .ToListAsync();
                if (friendshipsToRemove.Any()) _db.Friendships.RemoveRange(friendshipsToRemove);

                await _db.SaveChangesAsync();
            }
            return Json(new { success = true, message = "Đã chặn người dùng này." });
        }

        // ── Unblock User ──────────────────────────────────────────────
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> UnblockUser(string userId)
        {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
            if (string.IsNullOrWhiteSpace(userId))
                return Json(new { success = false, message = "Yêu cầu không hợp lệ." });

            var block = await _db.BlockedUsers
                .FirstOrDefaultAsync(b => b.BlockerId == currentUserId && b.BlockedUserId == userId);
            if (block != null)
            {
                _db.BlockedUsers.Remove(block);
                await _db.SaveChangesAsync();
            }
            return Json(new { success = true, message = "Đã bỏ chặn người dùng này." });
        }
    }
}
