using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Security.Claims;
using web.Data;
using web.Models;
using web.Helpers;

namespace web.Hubs
{
    /// <summary>
    /// SignalR Hub trung tâm xử lý toàn bộ giao tiếp thời gian thực (WebSocket):
    /// quản lý trạng thái Online, nhắn tin trực tiếp 1-1, chỉ báo đang gõ và trạng thái đã đọc.
    /// </summary>
    [Authorize]
    public class NexusHub : Hub
    {
        // Ánh xạ an toàn đa luồng: userId -> tập các ConnectionId đang mở (hỗ trợ mở nhiều tab trình duyệt)
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _onlineUsers = new();

        // Các loại tệp đính kèm hợp lệ trong tin nhắn chat
        private static readonly HashSet<string> AllowedMediaTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "image", "video", "audio", "file"
        };

        private readonly ApplicationDbContext _db;

        public NexusHub(ApplicationDbContext db)
        {
            _db = db;
        }

        /// <summary>
        /// Khi client kết nối: từ chối ngay nếu tài khoản bị khóa, đánh dấu Online và đưa vào Group theo userId.
        /// </summary>
        public override async Task OnConnectedAsync()
        {
            var userId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!string.IsNullOrEmpty(userId))
            {
                // Ngắt kết nối ngay lập tức nếu tài khoản đang bị Admin khóa
                var isBlocked = await _db.Users.AsNoTracking()
                    .Where(u => u.Id == userId)
                    .Select(u => u.IsBlocked)
                    .FirstOrDefaultAsync();

                if (isBlocked)
                {
                    Context.Abort();
                    return;
                }

                // Ghi nhận ConnectionId hiện tại vào danh sách đang trực tuyến
                var connections = _onlineUsers.GetOrAdd(userId, _ => new ConcurrentDictionary<string, byte>());
                connections[Context.ConnectionId] = 0;

                // Tham gia SignalR Group mang tên userId để server dễ dàng đẩy tin nhắn/thông báo tới mọi tab của user
                await Groups.AddToGroupAsync(Context.ConnectionId, userId);
            }

            await base.OnConnectedAsync();
        }

        /// <summary>
        /// Khi client ngắt kết nối: gỡ ConnectionId và xóa khỏi danh sách Online nếu không còn tab nào mở.
        /// </summary>
        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            var userId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!string.IsNullOrEmpty(userId))
            {
                if (_onlineUsers.TryGetValue(userId, out var connections))
                {
                    connections.TryRemove(Context.ConnectionId, out _);
                    if (connections.IsEmpty)
                    {
                        _onlineUsers.TryRemove(new KeyValuePair<string, ConcurrentDictionary<string, byte>>(userId, connections));
                    }
                }

                await Groups.RemoveFromGroupAsync(Context.ConnectionId, userId);
            }

            await base.OnDisconnectedAsync(exception);
        }

        /// <summary>
        /// Gửi tin nhắn trực tiếp tới người nhận: kiểm tra chặn/khóa/media hợp lệ, lưu CSDL và phát thời gian thực.
        /// </summary>
        public async Task SendDirectMessage(string recipientId, string content, string? mediaUrl = null, string? mediaType = null)
        {
            var senderId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(senderId) || string.IsNullOrWhiteSpace(recipientId) || recipientId == senderId)
                return;

            // Chuẩn hóa nội dung và giới hạn tối đa 2000 ký tự
            content = content?.Trim() ?? string.Empty;
            if (content.Length > 2000) content = content[..2000];

            // Xác thực đường dẫn tệp đính kèm: chỉ chấp nhận tệp đã upload hợp lệ trong /uploads/
            string? safeMediaUrl = null;
            string? safeMediaType = null;
            if (!string.IsNullOrWhiteSpace(mediaUrl))
            {
                if (!FileSecurityHelper.IsSafeUploadUrl(mediaUrl))
                    return;

                safeMediaUrl = mediaUrl;
                safeMediaType = (!string.IsNullOrWhiteSpace(mediaType) && AllowedMediaTypes.Contains(mediaType))
                    ? mediaType.ToLowerInvariant()
                    : "file";
            }

            if (string.IsNullOrEmpty(content) && string.IsNullOrEmpty(safeMediaUrl))
                return;

            // Xác minh cả người gửi và người nhận đều tồn tại và không bị Admin khóa
            var sender = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == senderId);
            var recipient = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == recipientId);
            if (sender == null || sender.IsBlocked || recipient == null || recipient.IsBlocked)
                return;

            // Chặn gửi tin nếu một trong hai người đã chặn người kia
            var isBlocked = await _db.BlockedUsers.AnyAsync(b =>
                (b.BlockerId == senderId && b.BlockedUserId == recipientId) ||
                (b.BlockerId == recipientId && b.BlockedUserId == senderId));
            if (isBlocked)
                return;

            // Sắp xếp 2 ID theo thứ tự từ điển để đảm bảo mỗi cặp người dùng chỉ có duy nhất 1 hội thoại
            var user1Id = string.Compare(senderId, recipientId, StringComparison.Ordinal) < 0 ? senderId : recipientId;
            var user2Id = user1Id == senderId ? recipientId : senderId;

            // Tìm hội thoại sẵn có hoặc tạo mới
            var conversation = await _db.Conversations
                .FirstOrDefaultAsync(c => c.User1Id == user1Id && c.User2Id == user2Id);

            if (conversation == null)
            {
                conversation = new Conversation
                {
                    User1Id = user1Id,
                    User2Id = user2Id,
                    CreatedAt = DateTime.UtcNow,
                    LastMessageAt = DateTime.UtcNow
                };
                _db.Conversations.Add(conversation);
                await _db.SaveChangesAsync();
            }
            else
            {
                conversation.LastMessageAt = DateTime.UtcNow;
            }

            // Lưu tin nhắn vào CSDL
            var message = new ChatMessage
            {
                ConversationId = conversation.Id,
                SenderId = senderId,
                Content = content,
                MediaUrl = safeMediaUrl,
                MediaType = safeMediaType,
                SentAt = DateTime.UtcNow,
                IsRead = false
            };
            _db.ChatMessages.Add(message);
            await _db.SaveChangesAsync();

            var senderName = $"{sender.FirstName} {sender.LastName}".Trim();
            if (string.IsNullOrEmpty(senderName)) senderName = "User";
            var senderAvatar = sender.ProfilePictureUrl;

            // Định dạng HTML an toàn cho nội dung và tạo đoạn xem trước dạng chữ thuần (cho Toast & danh sách hội thoại)
            var formattedContent = string.IsNullOrEmpty(content) ? string.Empty : HtmlFormatter.FormatPostContent(content).ToString();
            var plainTextPreview = !string.IsNullOrEmpty(content)
                ? (content.Length > 60 ? content[..60] + "…" : content)
                : (safeMediaType switch
                {
                    "image" => "[Hình ảnh]",
                    "video" => "[Video]",
                    "audio" => "[Âm thanh]",
                    _ => "[Tệp đính kèm]"
                });

            var payload = new
            {
                id = message.Id,
                conversationId = conversation.Id,
                senderId,
                senderName,
                senderAvatar,
                content = formattedContent,
                plainTextPreview,
                mediaUrl = message.MediaUrl,
                mediaType = message.MediaType,
                sentAt = message.SentAt.ToString("o"),
                isRead = false
            };

            // Đẩy tin nhắn thời gian thực tới cả người nhận và các tab đang mở của người gửi
            await Clients.Group(recipientId).SendAsync("ReceiveDirectMessage", payload);
            await Clients.Group(senderId).SendAsync("ReceiveDirectMessage", payload);
        }

        /// <summary>
        /// Đánh dấu tin nhắn trong hội thoại đã đọc — có kiểm tra quyền thành viên để chống IDOR.
        /// </summary>
        public async Task MarkConversationRead(int conversationId)
        {
            var userId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return;

            // Bảo mật: xác nhận người gọi thực sự là thành viên của cuộc hội thoại này
            var isParticipant = await _db.Conversations.AnyAsync(c =>
                c.Id == conversationId && (c.User1Id == userId || c.User2Id == userId));
            if (!isParticipant) return;

            var unread = await _db.ChatMessages
                .Where(m => m.ConversationId == conversationId && m.SenderId != userId && !m.IsRead)
                .ToListAsync();

            foreach (var m in unread) m.IsRead = true;
            await _db.SaveChangesAsync();

            // Báo cho người gửi biết tin nhắn đã được xem (hiển thị dấu tích xanh 2 gạch)
            if (unread.Any())
            {
                var otherUserId = unread.First().SenderId;
                await Clients.Group(otherUserId).SendAsync("MessagesRead", new
                {
                    conversationId,
                    readByUserId = userId
                });
            }
        }

        /// <summary>
        /// Gửi chỉ báo "đang nhập tin nhắn..." tới đối phương (bỏ qua nếu hai bên đã chặn nhau).
        /// </summary>
        public async Task SendTypingIndicator(string recipientId)
        {
            var userId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId) || string.IsNullOrWhiteSpace(recipientId) || recipientId == userId)
                return;

            var isBlocked = await _db.BlockedUsers.AnyAsync(b =>
                (b.BlockerId == userId && b.BlockedUserId == recipientId) ||
                (b.BlockerId == recipientId && b.BlockedUserId == userId));
            if (isBlocked) return;

            var sender = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
            if (sender == null || sender.IsBlocked) return;

            var name = $"{sender.FirstName} {sender.LastName}".Trim();
            if (string.IsNullOrEmpty(name)) name = "Someone";

            await Clients.Group(recipientId).SendAsync("UserTyping", new
            {
                userId,
                name
            });
        }

        /// <summary>
        /// Kiểm tra một người dùng hiện có ít nhất 1 kết nối SignalR đang hoạt động hay không.
        /// </summary>
        public static bool IsUserOnline(string userId)
            => _onlineUsers.TryGetValue(userId, out var conns) && !conns.IsEmpty;
    }
}
