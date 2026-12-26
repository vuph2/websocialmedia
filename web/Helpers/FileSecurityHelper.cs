using System.Text.RegularExpressions;

namespace web.Helpers
{
    /// <summary>
    /// Lớp tiện ích bảo mật tệp tin: kiểm tra phần mở rộng (whitelist), dung lượng,
    /// chữ ký nhị phân (Magic Bytes), tạo tên tệp an toàn và chống tấn công Path Traversal.
    /// </summary>
    public static class FileSecurityHelper
    {
        // Giới hạn dung lượng tối đa theo từng loại tệp tải lên
        public const long MaxAvatarBytes = 5 * 1024 * 1024;          // Ảnh đại diện: tối đa 5 MB
        public const long MaxImageBytes = 15 * 1024 * 1024;          // Ảnh Story: tối đa 15 MB
        public const long MaxAttachmentBytes = 50 * 1024 * 1024;     // Tệp bài viết / chat: tối đa 50 MB
        public const long MaxStoryBytes = 100 * 1024 * 1024;         // Video Story: tối đa 100 MB

        // Danh sách phần mở rộng ảnh an toàn (cố tình loại bỏ .svg để tránh nhúng script XSS)
        private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".gif", ".webp"
        };

        // Danh sách phần mở rộng video được phép phát trực tiếp
        private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".webm", ".mov"
        };

        // Danh sách phần mở rộng âm thanh được phép phát trực tiếp
        private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".wav", ".ogg"
        };

        // Danh sách phần mở rộng tài liệu & tệp nén được phép đính kèm (tải về, không thực thi)
        private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".zip", ".rar", ".7z"
        };

        // Tập hợp toàn bộ phần mở rộng hợp lệ khi tải lên hệ thống
        private static readonly HashSet<string> AllAllowedUploadExtensions = new(
            ImageExtensions.Concat(VideoExtensions).Concat(AudioExtensions).Concat(DocumentExtensions),
            StringComparer.OrdinalIgnoreCase);

        // Các ký tự cấm trong URL để tránh thoát chuỗi HTML/JS
        private static readonly char[] ForbiddenUrlChars = { '"', '\'', '<', '>', '`' };
        // Regex làm sạch tên tệp hiển thị, chỉ giữ ký tự chữ, số, dấu chấm, gạch dưới và gạch ngang
        private static readonly Regex SafeDisplayNameRegex = new(@"[^a-zA-Z0-9._-]", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
        // Regex xác thực tên tệp sao lưu CSDL (.bak cho SQL Server, .db cho SQLite)
        private static readonly Regex SafeBackupFilenameRegex = new(@"^[a-zA-Z0-9_.-]+\.(bak|db)$", RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

        /// <summary>Kết quả kiểm tra hợp lệ của tệp tải lên.</summary>
        public record FileValidationResult(bool IsValid, string? ErrorMessage, string NormalizedExtension, string MediaCategory);

        /// <summary>
        /// Kiểm tra ảnh đại diện: dung lượng <= 5MB, đuôi ảnh hợp lệ và khớp chữ ký nhị phân (Magic Bytes).
        /// </summary>
        public static async Task<FileValidationResult> ValidateAvatarAsync(IFormFile? file)
        {
            if (file == null || file.Length == 0)
                return new(false, "Vui lòng chọn tệp ảnh.", "", "");

            if (file.Length > MaxAvatarBytes)
                return new(false, "Ảnh đại diện không được vượt quá 5MB.", "", "");

            var ext = Path.GetExtension(file.FileName)?.ToLowerInvariant() ?? "";
            if (!ImageExtensions.Contains(ext))
                return new(false, "Chỉ chấp nhận ảnh định dạng JPG, PNG, GIF, hoặc WEBP.", "", "");

            if (!await MatchesMagicBytesAsync(file, ext))
                return new(false, "Nội dung tệp ảnh không hợp lệ hoặc không khớp định dạng.", "", "");

            return new(true, null, ext, "image");
        }

        /// <summary>
        /// Kiểm tra tệp Story 24h: chỉ cho phép ảnh (<= 15MB) hoặc video (<= 100MB) đúng Magic Bytes.
        /// </summary>
        public static async Task<FileValidationResult> ValidateStoryMediaAsync(IFormFile? file)
        {
            if (file == null || file.Length == 0)
                return new(false, "Vui lòng chọn tệp hình ảnh hoặc video.", "", "");

            var ext = Path.GetExtension(file.FileName)?.ToLowerInvariant() ?? "";
            var isImage = ImageExtensions.Contains(ext);
            var isVideo = VideoExtensions.Contains(ext);

            if (!isImage && !isVideo)
                return new(false, "Story chỉ hỗ trợ ảnh (JPG, PNG, GIF, WEBP) hoặc video (MP4, WEBM, MOV).", "", "");

            var maxBytes = isImage ? MaxImageBytes : MaxStoryBytes;
            if (file.Length > maxBytes)
                return new(false, $"Kích thước tệp vượt quá giới hạn cho phép ({maxBytes / (1024 * 1024)}MB).", "", "");

            if (!await MatchesMagicBytesAsync(file, ext))
                return new(false, "Nội dung tệp không hợp lệ hoặc không khớp định dạng.", "", "");

            return new(true, null, ext, isVideo ? "video" : "image");
        }

        /// <summary>
        /// Kiểm tra tệp đính kèm trong bài viết hoặc tin nhắn chat (ảnh, video, âm thanh, tài liệu <= 50MB).
        /// Phân loại MediaCategory dựa trên đuôi tệp đã xác thực thay vì tin tưởng Content-Type từ client.
        /// </summary>
        public static async Task<FileValidationResult> ValidateAttachmentAsync(IFormFile? file)
        {
            if (file == null || file.Length == 0)
                return new(false, "Tệp rỗng hoặc không hợp lệ.", "", "");

            var ext = Path.GetExtension(file.FileName)?.ToLowerInvariant() ?? "";
            if (!AllAllowedUploadExtensions.Contains(ext))
                return new(false, $"Định dạng tệp '{ext}' không được phép tải lên vì lý do bảo mật.", "", "");

            if (file.Length > MaxAttachmentBytes)
                return new(false, "Kích thước tệp không được vượt quá 50MB.", "", "");

            if (!await MatchesMagicBytesAsync(file, ext))
                return new(false, "Nội dung tệp không khớp với phần mở rộng tệp.", "", "");

            var category = ImageExtensions.Contains(ext) ? "image"
                : VideoExtensions.Contains(ext) ? "video"
                : AudioExtensions.Contains(ext) ? "audio"
                : "file";

            return new(true, null, ext, category);
        }

        /// <summary>
        /// Sinh tên tệp lưu trữ duy nhất gắn GUID nhằm tránh ghi đè và loại bỏ ký tự nguy hiểm.
        /// </summary>
        public static string CreateSafeFileName(string originalFileName, string normalizedExt, bool preserveDisplayName = false)
        {
            if (!preserveDisplayName)
                return $"{Guid.NewGuid():N}{normalizedExt}";

            var baseName = Path.GetFileNameWithoutExtension(originalFileName ?? "file");
            baseName = SafeDisplayNameRegex.Replace(baseName, "_").Trim('_');
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "file";
            if (baseName.Length > 48) baseName = baseName[..48];

            return $"{Guid.NewGuid():N}_{baseName}{normalizedExt}";
        }

        /// <summary>
        /// Kiểm tra tên tệp sao lưu hợp lệ (chỉ một phân đoạn tên tệp, không chứa dấu phân cách thư mục hay '..').
        /// </summary>
        public static bool IsSafeBackupFilename(string? filename)
        {
            if (string.IsNullOrWhiteSpace(filename)) return false;
            if (Path.GetFileName(filename) != filename) return false;
            if (filename.Contains("..") || filename.Contains('/') || filename.Contains('\\')) return false;
            return SafeBackupFilenameRegex.IsMatch(filename);
        }

        /// <summary>
        /// Chuẩn hóa đường dẫn và xác minh đường dẫn đích nằm hoàn toàn bên trong thư mục gốc (chống Path Traversal).
        /// </summary>
        public static bool TryGetSafePath(string rootDirectory, string relativePath, out string fullPath)
        {
            fullPath = string.Empty;
            if (string.IsNullOrWhiteSpace(rootDirectory) || string.IsNullOrWhiteSpace(relativePath))
                return false;

            var trimmed = relativePath.TrimStart('/', '\\');
            if (trimmed.Contains(".."))
                return false;

            var normalizedRoot = Path.GetFullPath(rootDirectory);
            if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar))
                normalizedRoot += Path.DirectorySeparatorChar;

            var combined = Path.GetFullPath(Path.Combine(normalizedRoot, trimmed));
            if (!combined.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                return false;

            fullPath = combined;
            return true;
        }

        /// <summary>
        /// Xác thực đường dẫn tệp tải lên cục bộ (/uploads/...) — ngăn client truyền URL ngoài hoặc javascript: vào Chat Hub.
        /// </summary>
        public static bool IsSafeUploadUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!url.StartsWith("/uploads/", StringComparison.Ordinal)) return false;
            if (url.Contains("..") || url.Contains('\\') || url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return false;
            if (url.IndexOfAny(ForbiddenUrlChars) >= 0) return false;

            var ext = Path.GetExtension(url)?.ToLowerInvariant() ?? "";
            return AllAllowedUploadExtensions.Contains(ext);
        }

        /// <summary>
        /// Xác thực URL hiển thị ảnh (chấp nhận ảnh nội bộ /uploads/ hoặc ảnh HTTPS như Google Avatar).
        /// </summary>
        public static bool IsSafeDisplayUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (url.IndexOfAny(ForbiddenUrlChars) >= 0) return false;

            if (url.StartsWith("/uploads/", StringComparison.Ordinal))
                return IsSafeUploadUrl(url);

            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return uri.Scheme == Uri.UriSchemeHttps;

            return false;
        }

        /// <summary>
        /// Kiểm tra phần mở rộng có phải media phát trực tiếp (ảnh/video/âm thanh) hay không.
        /// </summary>
        public static bool IsInlineMediaExtension(string? ext)
        {
            if (string.IsNullOrEmpty(ext)) return false;
            return ImageExtensions.Contains(ext) || VideoExtensions.Contains(ext) || AudioExtensions.Contains(ext);
        }

        /// <summary>
        /// Đọc 16 byte đầu của tệp để đối chiếu chữ ký nhị phân (Magic Bytes), ngăn đổi đuôi tệp độc hại giả dạng ảnh/tài liệu.
        /// </summary>
        private static async Task<bool> MatchesMagicBytesAsync(IFormFile file, string ext)
        {
            var header = new byte[16];
            int bytesRead;
            using (var stream = file.OpenReadStream())
            {
                bytesRead = await stream.ReadAsync(header.AsMemory(0, header.Length));
            }

            if (bytesRead == 0) return false;

            return ext switch
            {
                ".jpg" or ".jpeg" => bytesRead >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,
                ".png" => bytesRead >= 8 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
                                         && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A,
                ".gif" => bytesRead >= 6 && header[0] == 0x47 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x38
                                         && (header[4] == 0x37 || header[4] == 0x39) && header[5] == 0x61,
                ".webp" => bytesRead >= 12 && header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46
                                           && header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50,
                ".mp4" or ".mov" => bytesRead >= 8 && (
                    (header[4] == 0x66 && header[5] == 0x74 && header[6] == 0x79 && header[7] == 0x70) || // ftyp
                    (header[4] == 0x6D && header[5] == 0x6F && header[6] == 0x6F && header[7] == 0x76) || // moov
                    (header[4] == 0x6D && header[5] == 0x64 && header[6] == 0x61 && header[7] == 0x74) || // mdat
                    (header[4] == 0x77 && header[5] == 0x69 && header[6] == 0x64 && header[7] == 0x65)),  // wide
                ".webm" => bytesRead >= 4 && header[0] == 0x1A && header[1] == 0x45 && header[2] == 0xDF && header[3] == 0xA3,
                ".mp3" => bytesRead >= 3 && (
                    (header[0] == 0x49 && header[1] == 0x44 && header[2] == 0x33) || // Thẻ ID3
                    (header[0] == 0xFF && (header[1] & 0xE0) == 0xE0)),              // Khung đồng bộ MPEG
                ".wav" => bytesRead >= 12 && header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46
                                          && header[8] == 0x57 && header[9] == 0x41 && header[10] == 0x56 && header[11] == 0x45,
                ".ogg" => bytesRead >= 4 && header[0] == 0x4F && header[1] == 0x67 && header[2] == 0x67 && header[3] == 0x53,
                ".pdf" => bytesRead >= 5 && header[0] == 0x25 && header[1] == 0x50 && header[2] == 0x44 && header[3] == 0x46 && header[4] == 0x2D,
                ".zip" or ".docx" or ".xlsx" or ".pptx" => bytesRead >= 4 && header[0] == 0x50 && header[1] == 0x4B
                                                           && (header[2] == 0x03 || header[2] == 0x05 || header[2] == 0x07),
                ".doc" or ".xls" or ".ppt" => bytesRead >= 8 && header[0] == 0xD0 && header[1] == 0xCF && header[2] == 0x11 && header[3] == 0xE0,
                ".rar" => bytesRead >= 7 && header[0] == 0x52 && header[1] == 0x61 && header[2] == 0x72 && header[3] == 0x21 && header[4] == 0x1A && header[5] == 0x07,
                ".7z" => bytesRead >= 6 && header[0] == 0x37 && header[1] == 0x7A && header[2] == 0xBC && header[3] == 0xAF && header[4] == 0x27 && header[5] == 0x1C,
                ".txt" => !header.Take(bytesRead).Any(b => b == 0x00), // Từ chối tệp nhị phân chứa byte NUL
                _ => false
            };
        }
    }
}
