# Nexus — Mạng Xã Hội Thời Gian Thực (ASP.NET Core MVC + SignalR)

**Nexus** là ứng dụng web mạng xã hội full-stack được xây dựng trên nền tảng **ASP.NET Core (.NET 10)**, hỗ trợ tương tác thời gian thực qua **SignalR**, đa phương tiện (ảnh, video, âm thanh, tài liệu), kiểm duyệt nội dung và vận hành linh hoạt theo cả mô hình **Local (SQL Server)** lẫn **Client–Server qua LAN/Hamachi (SQLite + YARP Reverse Proxy)**.

---

## Mục lục

- [Tính năng chính](#tính-năng-chính)
- [Kiến trúc & Công nghệ](#kiến-trúc--công-nghệ)
- [Bảo mật hệ thống](#bảo-mật-hệ-thống)
- [Cấu trúc thư mục](#cấu-trúc-thư-mục)
- [Hướng dẫn cài đặt & chạy dự án](#hướng-dẫn-cài-đặt--chạy-dự-án)
- [Cấu hình bảo mật & OAuth](#cấu-hình-bảo-mật--oauth)
- [Tài liệu kỹ thuật chi tiết](#tài-liệu-kỹ-thuật-chi-tiết)

---

## Tính năng chính

| Nhóm chức năng | Mô tả |
| --- | --- |
| **Xác thực & Tài khoản** | Đăng ký/đăng nhập bằng Email hoặc Username, đăng nhập **Google OAuth 2.0**, đổi mật khẩu (hỗ trợ cả tài khoản Google tạo mật khẩu lần đầu), phân quyền `Admin` / `Moderator` / `User`. |
| **Bảng tin & Tìm kiếm** | Bảng tin phân quyền (`Public`, `Followers Only`, `Private`), tải trang vô hạn (Infinite Scroll), tìm kiếm người dùng và bài viết, gợi ý kết nối. |
| **Bài viết đa phương tiện** | Đăng/sửa/xóa bài viết kèm cảm xúc, tải tối đa 10 tệp (ảnh, video MP4/WebM/MOV, âm thanh MP3/WAV/OGG, tài liệu PDF/Office/ZIP/RAR/7z), xem ảnh phóng to (Lightbox), tự động nhúng link YouTube/Medal.tv và thẻ xem trước liên kết. |
| **Tương tác & Khảo sát** | 6 cảm xúc (Like, Love, Haha, Wow, Sad, Angry), bình luận thời gian thực, bình chọn khảo sát (Poll) cập nhật phần trăm trực tiếp qua AJAX. |
| **Stories 24 giờ** | Đăng Story ảnh/video, thanh trượt ngang tỷ lệ dọc, thống kê lượt xem & biểu cảm, tự động dọn dẹp Story hết hạn bằng Background Service (`StoryCleanupService`). |
| **Kết bạn, Theo dõi & Chặn** | Gửi/chấp nhận/từ chối/hủy kết bạn (đồng bộ theo dõi 2 chiều), danh sách Followers/Following, chặn người dùng 2 chiều (ẩn bài viết, trang cá nhân, tìm kiếm và tin nhắn). |
| **Nhắn tin thời gian thực** | Chat trực tiếp 1-1 qua **SignalR** (`/nexusHub`), gửi ảnh/video/âm thanh/tệp, chỉ báo đang gõ (Typing Indicator), trạng thái Online/Offline và đánh dấu đã đọc. |
| **Thông báo thời gian thực** | Thông báo tức thì qua WebSocket & Toast cho lượt thích, bình luận, lời mời kết bạn, theo dõi và cảnh báo kiểm duyệt. |
| **Kiểm duyệt & Quản trị** | Báo cáo bài viết vi phạm, hàng đợi kiểm duyệt (`/Moderation/Queue`), bảng điều khiển Admin (`/Admin/Dashboard`), khóa/mở khóa tài khoản, đổi vai trò, sao lưu cơ sở dữ liệu trực tuyến (`/Admin/Backup`). |

---

## Kiến trúc & Công nghệ

- **Backend:** ASP.NET Core MVC (.NET 10), Entity Framework Core 10, ASP.NET Core Identity
- **Real-time:** ASP.NET Core SignalR (`NexusHub`)
- **Reverse Proxy:** YARP (`Yarp.ReverseProxy`) hỗ trợ kết nối từ `web` tới `server` độc lập
- **Cơ sở dữ liệu:**
  - Chế độ độc lập (`web/`): **SQL Server LocalDB** (`WebSocialMediaDB.mdf`)
  - Chế độ Server (`server/`): **SQLite** (`Data/nexus_server.db`)
- **Frontend:** Razor Views, Bootstrap 5, Bootstrap Icons, Vanilla JS + SignalR Client

### Hai chế độ vận hành

1. **Chế độ Client–Server (LAN / Hamachi):**
   - Máy chủ chạy project `server/` (`NexusServer`, cổng `5050`, CSDL SQLite).
   - Máy khách chạy project `web/` với `RemoteServer:Enabled = true` để chuyển tiếp toàn bộ HTTP & WebSocket (SignalR) qua YARP tới `RemoteServer:Url`.
2. **Chế độ cục bộ (Standalone):**
   - Đặt `RemoteServer:Enabled = false` trong `web/appsettings.json` và chạy trực tiếp project `web/` với SQL Server LocalDB.

---

## Bảo mật hệ thống

Hệ thống đã được tăng cường nhiều lớp bảo vệ theo chuẩn OWASP:

- **Chống XSS (Stored & DOM XSS):**
  - `HtmlFormatter` phân tích URL trên chuỗi gốc, kiểm tra giao thức `http`/`https`, mã hóa HTML mọi thuộc tính, sandbox `<iframe>` và đặt timeout chống ReDoS.
  - Toàn bộ render động trên giao diện (Toast, bình luận, chat, Story viewer, danh sách follow, modal admin) sử dụng DOM an toàn (`textContent` / `escapeHtml`) thay vì nội suy chuỗi trực tiếp vào `innerHTML`.
- **Kiểm soát tệp tải lên chặt chẽ (`FileSecurityHelper`):**
  - Whitelist phần mở rộng (chặn `.html`, `.svg`, `.js`, `.exe`, `.cshtml`...), xác thực **Magic Bytes** (chữ ký nhị phân) của từng định dạng, giới hạn dung lượng theo từng loại tệp.
  - Ép header `Content-Disposition: attachment` và `Content-Security-Policy: sandbox` cho tệp đính kèm trong `/uploads/`.
- **Kiểm soát truy cập & Chống IDOR:**
  - Mọi thao tác xem/sửa/xóa/thích/bình luận/bình chọn đều kiểm tra quyền sở hữu, quyền riêng tư (`public`/`followers`/`private`) và quan hệ chặn 2 chiều.
  - SignalR Hub xác thực quyền thành viên cuộc hội thoại trước khi đánh dấu đã đọc và chỉ chấp nhận `mediaUrl` hợp lệ trong `/uploads/`.
  - Kiểm tra Path Containment (`Path.GetFullPath`) cho mọi thao tác tải/xóa backup và dọn tệp media.
- **Bảo vệ phiên & Chống tấn công Brute-Force:**
  - Middleware `UseBlockedUserEnforcement()` đăng xuất và ngắt kết nối SignalR **ngay lập tức** khi tài khoản bị Admin khóa; `SecurityStampValidator` đồng bộ đổi quyền/đổi mật khẩu trong 1 phút.
  - Bật **Account Lockout** (khóa 15 phút sau 5 lần đăng nhập sai) và **Rate Limiting** (`auth`: 10 req/phút, `upload`: 20 req/phút, global: 180 req/phút).
  - Bật `ValidateAntiForgeryToken` (CSRF), Cookie `HttpOnly` + `SameSite=Lax`, **Security Headers** (`CSP`, `X-Content-Type-Options: nosniff`, `X-Frame-Options: SAMEORIGIN`, `Referrer-Policy`, `Permissions-Policy`), ẩn header `Server`, và giới hạn **CORS** theo danh sách origin cho phép.

---

## Cấu trúc thư mục

```text
websocialmedia/
├── server/                       # Máy chủ độc lập (SQLite + SignalR + MVC)
│   ├── Program.cs
│   ├── appsettings.json
│   └── server.csproj
├── web/                          # Ứng dụng Web chính (LocalDB hoặc YARP Proxy)
│   ├── Controllers/              # Account, Home, Chat, Admin, Moderation
│   ├── Data/                     # ApplicationDbContext
│   ├── Helpers/                  # HtmlFormatter, FileSecurityHelper, SecurityMiddleware
│   ├── Hubs/                     # NexusHub (SignalR)
│   ├── Migrations/               # EF Core Migrations
│   ├── Models/                   # Entities & ViewModels
│   ├── Services/                 # StoryCleanupService
│   ├── Views/                    # Giao diện Razor (.cshtml)
│   ├── wwwroot/                  # Tài nguyên tĩnh & thư mục uploads
│   ├── Program.cs
│   ├── appsettings.json
│   └── SYSTEM_FEATURES.txt       # Tài liệu ánh xạ yêu cầu (FR/NFR/BR/UC/AC)
├── run-server.bat                # Script khởi chạy nhanh NexusServer
├── web.slnx                      # Solution file
└── README.md
```

---

## Hướng dẫn cài đặt & chạy dự án

### Yêu cầu môi trường

- **.NET 10 SDK**
- **SQL Server LocalDB** *(chỉ cần khi chạy chế độ Standalone ở `web/`)*

### Cách 1: Chạy chế độ Client–Server (khuyên dùng cho LAN / Hamachi)

1. Khởi chạy máy chủ độc lập (cổng mặc định `5050`):
   ```bash
   dotnet run --project server
   ```
   *(hoặc chạy nhanh bằng file `run-server.bat` trên Windows)*

2. Kiểm tra địa chỉ máy chủ trong `web/appsettings.json`:
   ```json
   "RemoteServer": {
     "Enabled": true,
     "Url": "http://<IP_SERVER>:5050"
   }
   ```

3. Chạy Web Client:
   ```bash
   dotnet run --project web
   ```

### Cách 2: Chạy trực tiếp trên máy cục bộ (SQL Server LocalDB)

1. Mở `web/appsettings.json` và đổi `"RemoteServer": { "Enabled": false }`.
2. Chạy ứng dụng (Development tự động áp dụng Migration và khởi tạo Role):
   ```bash
   dotnet run --project web
   ```

---

## Cấu hình bảo mật & OAuth

> **Lưu ý:** Không commit mật khẩu hoặc bí mật (secrets) lên Git. Hãy cấu hình qua **User Secrets** hoặc **Biến môi trường (Environment Variables)**.

- **Mật khẩu tài khoản Admin khởi tạo lần đầu:**
  ```bash
  # PowerShell
  $env:AdminSeed__Email = "admin@nexus.com"
  $env:AdminSeed__Password = "MatKhauManh@2026!"
  ```
  *(Nếu không thiết lập, hệ thống sẽ tạo tài khoản mặc định `admin@nexus.com` ở lần chạy đầu tiên và ghi cảnh báo trong log — hãy đổi mật khẩu ngay trong phần Settings.)*

- **Cấu hình Google OAuth 2.0 (tùy chọn):**
  ```bash
  dotnet user-secrets --project web set "Authentication:Google:ClientId" "<YOUR_CLIENT_ID>"
  dotnet user-secrets --project web set "Authentication:Google:ClientSecret" "<YOUR_CLIENT_SECRET>"
  ```

- **Cấu hình CORS cho `server/` khi triển khai domain riêng:**
  Thêm mảng `Cors:AllowedOrigins` vào `server/appsettings.json` hoặc biến môi trường:
  ```json
  "Cors": {
    "AllowedOrigins": [
      "https://your-domain.example.com"
    ]
  }
  ```

---

## Tài liệu kỹ thuật chi tiết

- Xem bảng ánh xạ chi tiết từng mã yêu cầu (`FR`, `NFR`, `BR`, `UC`, `AC`) và giải thích luồng xử lý tại [web/SYSTEM_FEATURES.txt](web/SYSTEM_FEATURES.txt).
