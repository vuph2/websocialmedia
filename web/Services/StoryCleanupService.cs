using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using web.Data;
using web.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;

namespace web.Services
{
    /// <summary>
    /// Dịch vụ chạy nền (BackgroundService) định kỳ mỗi 1 giờ:
    /// tự động tìm các Story đã quá hạn 24h, xóa tệp media vật lý an toàn và xóa bản ghi trong CSDL.
    /// </summary>
    public class StoryCleanupService : BackgroundService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<StoryCleanupService> _logger;

        public StoryCleanupService(IServiceProvider serviceProvider, ILogger<StoryCleanupService> logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("StoryCleanupService running at: {time}", DateTimeOffset.Now);

                try
                {
                    // Tạo DI scope riêng cho mỗi chu kỳ vì DbContext có vòng đời Scoped
                    using (var scope = _serviceProvider.CreateScope())
                    {
                        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                        var env = scope.ServiceProvider.GetRequiredService<IWebHostEnvironment>();

                        // Truy vấn tất cả Story đã hết hạn hiển thị
                        var expiredStories = await dbContext.Stories
                            .Where(s => s.ExpiresAt < DateTime.UtcNow)
                            .ToListAsync(stoppingToken);

                        if (expiredStories.Any())
                        {
                            foreach (var story in expiredStories)
                            {
                                // Xóa tệp media vật lý sau khi kiểm tra đường dẫn nằm trong wwwroot (chống Path Traversal)
                                if (!string.IsNullOrEmpty(story.MediaUrl)
                                    && FileSecurityHelper.TryGetSafePath(env.WebRootPath, story.MediaUrl, out var filePath)
                                    && System.IO.File.Exists(filePath))
                                {
                                    System.IO.File.Delete(filePath);
                                }
                                dbContext.Stories.Remove(story);
                            }

                            await dbContext.SaveChangesAsync(stoppingToken);
                            _logger.LogInformation($"Cleaned up {expiredStories.Count} expired stories.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error occurred while cleaning up stories.");
                }

                // Tạm nghỉ 1 giờ trước chu kỳ dọn dẹp tiếp theo
                await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
            }
        }
    }
}
