using Microsoft.AspNetCore.Html;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace web.Helpers
{
    /// <summary>
    /// Bộ định dạng nội dung bài viết, bình luận và tin nhắn chat:
    /// mã hóa HTML chống XSS, tự động nhận diện URL an toàn (http/https) và tạo khung nhúng
    /// cho ảnh, video, âm thanh, YouTube, Medal.tv hoặc thẻ xem trước liên kết.
    /// </summary>
    public static class HtmlFormatter
    {
        // Giới hạn thời gian chạy Regex để chống tấn công ReDoS (Regular Expression Denial of Service)
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

        // Khớp URL http/https trực tiếp trên chuỗi gốc (trước khi HtmlEncode) để tránh lỗ hổng giải mã ngược &quot;
        private static readonly Regex RawUrlRegex = new(
            @"https?://[^\s<>""'`]+",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            RegexTimeout);

        // Trích xuất mã video YouTube dài đúng 11 ký tự an toàn
        private static readonly Regex YouTubeRegex = new(
            @"(?:youtube\.com/(?:[^/]+/.+/|(?:v|e(?:mbed)?)/|.*[?&]v=)|youtu\.be/)([a-zA-Z0-9_-]{11})(?:$|[&?#/])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            RegexTimeout);

        // Trích xuất mã clip Medal.tv chỉ chứa chữ cái, số, gạch ngang và gạch dưới
        private static readonly Regex MedalRegex = new(
            @"medal\.tv/(?:games/[^/]+/)?clips/([a-zA-Z0-9_-]{1,64})(?:$|[/?#])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            RegexTimeout);

        /// <summary>
        /// Chuyển văn bản thuần thành HTML an toàn kèm liên kết nhấp được và tối đa 5 khung nhúng (embeds).
        /// </summary>
        public static IHtmlContent FormatPostContent(string? content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return new HtmlString(string.Empty);

            var sb = new StringBuilder(content.Length + 128);
            var embeds = new List<string>();
            var lastIndex = 0;

            MatchCollection matches;
            try
            {
                matches = RawUrlRegex.Matches(content);
            }
            catch (RegexMatchTimeoutException)
            {
                // Nếu quá thời gian regex, chỉ mã hóa văn bản thuần để đảm bảo an toàn
                return new HtmlString(WebUtility.HtmlEncode(content).Replace("\n", "<br/>"));
            }

            foreach (Match match in matches)
            {
                // Mã hóa HTML phần văn bản thường nằm trước URL
                if (match.Index > lastIndex)
                {
                    var plainSegment = content[lastIndex..match.Index];
                    sb.Append(WebUtility.HtmlEncode(plainSegment));
                }

                // Tách các dấu câu cuối câu không thuộc về URL (vd: dấu chấm, phẩy, ngoặc đóng)
                var candidate = match.Value;
                var trailing = string.Empty;
                while (candidate.Length > 0 && ".,;:!?)]}".Contains(candidate[^1]))
                {
                    trailing = candidate[^1] + trailing;
                    candidate = candidate[..^1];
                }

                // Xác thực URL hợp lệ và chỉ cho phép giao thức HTTP/HTTPS
                if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    var absoluteUri = uri.AbsoluteUri;
                    var encodedHref = WebUtility.HtmlEncode(absoluteUri);
                    var encodedLabel = WebUtility.HtmlEncode(candidate);
                    var lowerPath = uri.AbsolutePath.ToLowerInvariant();

                    // 1. Nhúng ảnh trực tiếp
                    if (lowerPath.EndsWith(".jpg") || lowerPath.EndsWith(".jpeg") ||
                        lowerPath.EndsWith(".png") || lowerPath.EndsWith(".gif") || lowerPath.EndsWith(".webp"))
                    {
                        embeds.Add($"<div style=\"margin-top:0.8rem;\"><img src=\"{encodedHref}\" loading=\"lazy\" referrerpolicy=\"no-referrer\" style=\"max-width:100%; max-height:400px; display:block; border-radius:12px;\" alt=\"Embedded media\" /></div>");
                    }
                    // 2. Nhúng trình phát video trực tiếp
                    else if (lowerPath.EndsWith(".mp4") || lowerPath.EndsWith(".webm") || lowerPath.EndsWith(".mov"))
                    {
                        embeds.Add($"<div style=\"margin-top:0.8rem;\"><video src=\"{encodedHref}\" controls preload=\"metadata\" style=\"max-width:100%; max-height:400px; display:block; border-radius:12px;\"></video></div>");
                    }
                    // 3. Nhúng trình phát âm thanh trực tiếp
                    else if (lowerPath.EndsWith(".mp3") || lowerPath.EndsWith(".wav") || lowerPath.EndsWith(".ogg"))
                    {
                        embeds.Add($"<div style=\"margin-top:0.8rem;\"><audio src=\"{encodedHref}\" controls preload=\"metadata\" style=\"width:100%; max-width:400px; display:block;\"></audio></div>");
                    }
                    // 4. Nhúng video YouTube trong iframe có sandbox
                    else if (TryMatchRegex(YouTubeRegex, absoluteUri, out var ytMatch) && ytMatch.Groups.Count > 1)
                    {
                        var videoId = WebUtility.HtmlEncode(ytMatch.Groups[1].Value);
                        embeds.Add($"<div style=\"margin-top:0.8rem; border-radius:12px; overflow:hidden; position:relative; padding-bottom:56.25%; height:0;\"><iframe src=\"https://www.youtube.com/embed/{videoId}\" sandbox=\"allow-scripts allow-same-origin allow-presentation\" referrerpolicy=\"strict-origin-when-cross-origin\" style=\"position:absolute; top:0; left:0; width:100%; height:100%; border:none; border-radius:12px;\" allowfullscreen></iframe></div>");
                    }
                    // 5. Nhúng clip Medal.tv trong iframe có sandbox
                    else if (uri.Host.EndsWith("medal.tv", StringComparison.OrdinalIgnoreCase)
                             && TryMatchRegex(MedalRegex, absoluteUri, out var medalMatch) && medalMatch.Groups.Count > 1)
                    {
                        var clipId = WebUtility.HtmlEncode(medalMatch.Groups[1].Value);
                        embeds.Add($"<div style=\"margin-top:0.8rem; border-radius:12px; overflow:hidden; position:relative; padding-bottom:56.25%; height:0;\"><iframe src=\"https://medal.tv/clip/{clipId}?autoplay=0&amp;muted=0&amp;loop=0\" sandbox=\"allow-scripts allow-same-origin allow-presentation\" referrerpolicy=\"strict-origin-when-cross-origin\" style=\"position:absolute; top:0; left:0; width:100%; height:100%; border:none; border-radius:12px;\" allowfullscreen></iframe></div>");
                    }
                    // 6. Thẻ xem trước liên kết chung (Generic Link Card)
                    else
                    {
                        var safeDomain = WebUtility.HtmlEncode(string.IsNullOrEmpty(uri.Host) ? "External Link" : uri.Host);
                        embeds.Add($@"<a href=""{encodedHref}"" target=""_blank"" rel=""noopener noreferrer"" class=""link-card-anchor"">
                        <div class=""link-card-container"">
                            <div class=""link-card-icon"">
                                <i class=""bi bi-link-45deg""></i>
                            </div>
                            <div class=""link-card-info"">
                                <div class=""link-card-domain"">{safeDomain}</div>
                                <div class=""link-card-url"">{encodedLabel}</div>
                            </div>
                            <div class=""link-card-arrow"">
                                <i class=""bi bi-box-arrow-up-right""></i>
                            </div>
                        </div>
                    </a>");
                    }

                    // Thay thế URL trong văn bản bằng thẻ <a> mở tab mới an toàn
                    sb.Append($"<a href=\"{encodedHref}\" target=\"_blank\" rel=\"noopener noreferrer\" class=\"inline-link\">{encodedLabel}</a>");
                }
                else
                {
                    sb.Append(WebUtility.HtmlEncode(candidate));
                }

                if (!string.IsNullOrEmpty(trailing))
                    sb.Append(WebUtility.HtmlEncode(trailing));

                lastIndex = match.Index + match.Length;
            }

            // Mã hóa phần văn bản còn lại sau URL cuối cùng
            if (lastIndex < content.Length)
            {
                sb.Append(WebUtility.HtmlEncode(content[lastIndex..]));
            }

            // Giữ nguyên ngắt dòng khi hiển thị HTML
            var htmlWithLinks = sb.ToString().Replace("\r\n", "\n").Replace("\n", "<br/>");

            // Gắn tối đa 5 khung nhúng không trùng lặp ở cuối nội dung
            if (embeds.Count > 0)
            {
                htmlWithLinks += string.Join("", embeds.Distinct().Take(5));
            }

            return new HtmlString(htmlWithLinks);
        }

        /// <summary>Thực thi Regex an toàn có bắt ngoại lệ quá thời gian (RegexMatchTimeoutException).</summary>
        private static bool TryMatchRegex(Regex regex, string input, out Match match)
        {
            try
            {
                match = regex.Match(input);
                return match.Success;
            }
            catch (RegexMatchTimeoutException)
            {
                match = Match.Empty;
                return false;
            }
        }
    }
}
