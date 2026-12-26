using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.RegularExpressions;
using web.Helpers;
using web.Models;

namespace web.Controllers
{
    /// <summary>
    /// Controller quản lý xác thực tài khoản: Đăng nhập, Đăng ký, Đăng nhập Google OAuth 2.0,
    /// Đăng xuất và Đổi mật khẩu (áp dụng Rate Limiting & Account Lockout).
    /// </summary>
    public class AccountController : Controller
    {
        private static readonly Regex ValidUsernameRegex = new(@"^[a-zA-Z0-9._-]{3,30}$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
        private static readonly EmailAddressAttribute EmailValidator = new();

        private readonly UserManager<ApplicationUser> _userManager;
        private readonly SignInManager<ApplicationUser> _signInManager;
        private readonly RoleManager<IdentityRole> _roleManager;
        private readonly GoogleAuthSettings _googleSettings;

        public AccountController(
            UserManager<ApplicationUser> userManager,
            SignInManager<ApplicationUser> signInManager,
            RoleManager<IdentityRole> roleManager,
            GoogleAuthSettings googleSettings)
        {
            _userManager = userManager;
            _signInManager = signInManager;
            _roleManager = roleManager;
            _googleSettings = googleSettings;
        }

        /// <summary>
        /// Hiển thị trang Đăng nhập / Đăng ký (tự chuyển về trang chủ nếu người dùng đã đăng nhập).
        /// </summary>
        // GET /Account/Login
        [HttpGet]
        public IActionResult Login()
        {
            if (User.Identity?.IsAuthenticated == true)
                return RedirectToAction("Index", "Home");

            ViewData["GoogleEnabled"] = _googleSettings.Enabled;
            return View(new LoginPageViewModel());
        }

        /// <summary>
        /// Xử lý đăng nhập bằng Email hoặc Username: kiểm tra mật khẩu, kích hoạt khóa tạm (Lockout)
        /// khi sai liên tiếp và từ chối nếu tài khoản đang bị Admin khóa.
        /// </summary>
        // POST /Account/Login
        [HttpPost, ActionName("Login"), ValidateAntiForgeryToken]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> LoginPost()
        {
            var email      = Request.Form["Login.Email"].ToString().Trim();
            var password   = Request.Form["Login.Password"].ToString();
            var rememberMe = Request.Form["Login.RememberMe"].ToString().Contains("true");

            var vm = new LoginPageViewModel { ActiveTab = "login" };
            ViewData["GoogleEnabled"] = _googleSettings.Enabled;

            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
            {
                vm.ErrorMessage = "Vui lòng nhập email và mật khẩu.";
                return View(vm);
            }

            var user = await _userManager.FindByEmailAsync(email) ?? await _userManager.FindByNameAsync(email);
            if (user == null)
            {
                vm.ErrorMessage = "Email hoặc mật khẩu không đúng.";
                return View(vm);
            }

            // Enable lockout on repeated failures to mitigate brute-force attacks
            var result = await _signInManager.PasswordSignInAsync(
                user.UserName!, password, rememberMe, lockoutOnFailure: true);

            if (result.IsLockedOut)
            {
                vm.ErrorMessage = "Tài khoản tạm thời bị khóa do đăng nhập sai quá nhiều lần. Vui lòng thử lại sau 15 phút.";
                return View(vm);
            }

            if (result.Succeeded)
            {
                if (user.IsBlocked)
                {
                    await _signInManager.SignOutAsync();
                    vm.ErrorMessage = $"Tài khoản của bạn đã bị khóa. Lý do: {user.BlockedReason ?? "Vi phạm chính sách cộng đồng."}";
                    return View(vm);
                }
                return RedirectToAction("Index", "Home");
            }

            vm.ErrorMessage = "Email hoặc mật khẩu không đúng.";
            return View(vm);
        }

        /// <summary>
        /// Xử lý đăng ký tài khoản mới: kiểm tra định dạng Email/Username/Mật khẩu, tạo người dùng,
        /// gán vai trò mặc định "User" và đăng nhập ngay.
        /// </summary>
        // POST /Account/Register
        [HttpPost, ActionName("Register"), ValidateAntiForgeryToken]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> RegisterPost()
        {
            var firstName       = Request.Form["Register.FirstName"].ToString().Trim();
            var lastName        = Request.Form["Register.LastName"].ToString().Trim();
            var username        = Request.Form["Register.Username"].ToString().Trim();
            var email           = Request.Form["Register.Email"].ToString().Trim();
            var password        = Request.Form["Register.Password"].ToString();
            var confirmPassword = Request.Form["Register.ConfirmPassword"].ToString();

            var vm = new LoginPageViewModel { ActiveTab = "register" };
            ViewData["GoogleEnabled"] = _googleSettings.Enabled;

            if (string.IsNullOrEmpty(firstName) || string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
            {
                vm.ErrorMessage = "Vui lòng điền đầy đủ các trường bắt buộc.";
                return View("Login", vm);
            }

            if (firstName.Length > 50 || lastName.Length > 50)
            {
                vm.ErrorMessage = "Họ và tên không được vượt quá 50 ký tự.";
                return View("Login", vm);
            }

            if (!EmailValidator.IsValid(email) || email.Length > 256)
            {
                vm.ErrorMessage = "Địa chỉ email không hợp lệ.";
                return View("Login", vm);
            }

            if (!string.IsNullOrEmpty(username) && !ValidUsernameRegex.IsMatch(username))
            {
                vm.ErrorMessage = "Username phải dài 3-30 ký tự và chỉ gồm chữ cái, số, dấu chấm, gạch dưới hoặc gạch ngang.";
                return View("Login", vm);
            }

            if (password != confirmPassword)
            {
                vm.ErrorMessage = "Mật khẩu xác nhận không khớp.";
                return View("Login", vm);
            }

            if (password.Length < 8 || password.Length > 100)
            {
                vm.ErrorMessage = "Mật khẩu phải có từ 8 đến 100 ký tự.";
                return View("Login", vm);
            }

            var resolvedUserName = string.IsNullOrEmpty(username) ? email : username;

            var user = new ApplicationUser
            {
                FirstName = firstName,
                LastName  = lastName,
                UserName  = resolvedUserName,
                Email     = email,
                CreatedAt = DateTime.UtcNow
            };

            var result = await _userManager.CreateAsync(user, password);

            if (result.Succeeded)
            {
                if (await _roleManager.RoleExistsAsync("User"))
                    await _userManager.AddToRoleAsync(user, "User");
                await _signInManager.SignInAsync(user, isPersistent: false);
                return RedirectToAction("Index", "Home");
            }

            vm.ErrorMessage = string.Join(" ", result.Errors.Select(e => e.Description));
            return View("Login", vm);
        }

        /// <summary>
        /// Chuyển hướng người dùng sang trang xác thực Google OAuth 2.0.
        /// </summary>
        // GET /Account/GoogleLogin
        [HttpGet]
        public IActionResult GoogleLogin()
        {
            if (!_googleSettings.Enabled)
            {
                TempData["Error"] = "Google sign-in is not configured.";
                return RedirectToAction("Login");
            }

            var redirectUrl = Url.Action("GoogleCallback", "Account", null, Request.Scheme);
            var properties  = _signInManager.ConfigureExternalAuthenticationProperties("Google", redirectUrl);
            return Challenge(properties, "Google");
        }

        /// <summary>
        /// Xử lý phản hồi (callback) từ Google OAuth: đăng nhập tài khoản đã liên kết,
        /// liên kết tài khoản theo email sẵn có hoặc tự động tạo người dùng mới.
        /// </summary>
        // GET /Account/GoogleCallback
        [HttpGet]
        public async Task<IActionResult> GoogleCallback(string? remoteError = null)
        {
            if (remoteError != null)
            {
                TempData["Error"] = "Đăng nhập Google thất bại. Vui lòng thử lại.";
                return RedirectToAction("Login");
            }

            var info = await _signInManager.GetExternalLoginInfoAsync();
            if (info == null)
            {
                TempData["Error"] = "Không thể lấy thông tin từ Google. Vui lòng thử lại.";
                return RedirectToAction("Login");
            }

            var result = await _signInManager.ExternalLoginSignInAsync(
                info.LoginProvider, info.ProviderKey,
                isPersistent: false, bypassTwoFactor: true);

            if (result.Succeeded)
            {
                var user = await _userManager.FindByLoginAsync(info.LoginProvider, info.ProviderKey);
                if (user?.IsBlocked == true)
                {
                    await _signInManager.SignOutAsync();
                    TempData["Error"] = $"Tài khoản của bạn đã bị khóa. Lý do: {user.BlockedReason ?? "Vi phạm chính sách cộng đồng."}";
                    return RedirectToAction("Login");
                }
                return RedirectToAction("Index", "Home");
            }

            var email     = info.Principal.FindFirstValue(ClaimTypes.Email)?.Trim() ?? "";
            var firstName = (info.Principal.FindFirstValue(ClaimTypes.GivenName) ?? "User").Trim();
            var lastName  = (info.Principal.FindFirstValue(ClaimTypes.Surname) ?? "").Trim();
            var picture   = info.Principal.Claims
                                .FirstOrDefault(c => c.Type.Contains("picture"))?.Value;

            if (firstName.Length > 50) firstName = firstName[..50];
            if (lastName.Length > 50) lastName = lastName[..50];
            var safePicture = FileSecurityHelper.IsSafeDisplayUrl(picture) ? picture : null;

            if (string.IsNullOrEmpty(email))
            {
                TempData["Error"] = "Không thể lấy địa chỉ email từ Google.";
                return RedirectToAction("Login");
            }

            var existingUser = await _userManager.FindByEmailAsync(email);
            if (existingUser != null)
            {
                if (existingUser.IsBlocked)
                {
                    TempData["Error"] = $"Tài khoản của bạn đã bị khóa. Lý do: {existingUser.BlockedReason ?? "Vi phạm chính sách cộng đồng."}";
                    return RedirectToAction("Login");
                }
                await _userManager.AddLoginAsync(existingUser, info);
                await _signInManager.SignInAsync(existingUser, isPersistent: false);
                return RedirectToAction("Index", "Home");
            }

            var newUser = new ApplicationUser
            {
                UserName          = email,
                Email             = email,
                FirstName         = firstName,
                LastName          = lastName,
                ProfilePictureUrl = safePicture,
                EmailConfirmed    = true,
                CreatedAt         = DateTime.UtcNow
            };

            var createResult = await _userManager.CreateAsync(newUser);
            if (!createResult.Succeeded)
            {
                TempData["Error"] = string.Join(", ", createResult.Errors.Select(e => e.Description));
                return RedirectToAction("Login");
            }

            if (await _roleManager.RoleExistsAsync("User"))
                await _userManager.AddToRoleAsync(newUser, "User");
            await _userManager.AddLoginAsync(newUser, info);
            await _signInManager.SignInAsync(newUser, isPersistent: false);
            return RedirectToAction("Index", "Home");
        }

        /// <summary>
        /// Đăng xuất và xóa cookie phiên đăng nhập hiện tại.
        /// </summary>
        // POST /Account/Logout
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Logout()
        {
            await _signInManager.SignOutAsync();
            return RedirectToAction("Login");
        }

        /// <summary>
        /// Đổi mật khẩu (hoặc tạo mật khẩu lần đầu cho tài khoản đăng nhập bằng Google)
        /// và cập nhật SecurityStamp để làm mới phiên đăng nhập an toàn.
        /// </summary>
        // POST /Account/ChangePassword
        [HttpPost, ValidateAntiForgeryToken, Authorize]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model)
        {
            if (!ModelState.IsValid)
            {
                var errors = string.Join(" ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
                return Json(new { success = false, message = errors });
            }

            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Unauthorized();

            var hasPassword = await _userManager.HasPasswordAsync(user);

            IdentityResult result;
            if (!hasPassword)
            {
                result = await _userManager.AddPasswordAsync(user, model.NewPassword);
            }
            else
            {
                if (string.IsNullOrEmpty(model.CurrentPassword))
                {
                    return Json(new { success = false, message = "Vui lòng nhập mật khẩu hiện tại." });
                }
                result = await _userManager.ChangePasswordAsync(user, model.CurrentPassword, model.NewPassword);
            }

            if (result.Succeeded)
            {
                await _userManager.UpdateSecurityStampAsync(user);
                await _signInManager.RefreshSignInAsync(user);
                return Json(new { success = true, message = "Đổi mật khẩu thành công!" });
            }

            return Json(new { success = false, message = string.Join(" ", result.Errors.Select(e => e.Description)) });
        }
    }
}
