using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using TaskFocusAPI.Data;
using TaskFocusAPI.Library.DataAccess;
using TaskFocusAPI.Library.Models;
using TaskFocusAPI.Library.Utilities;
using TaskFocusAPI.Models;
using TaskFocusAPI.Services;

namespace TaskFocusAPI.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    [Authorize]
    public class UserController : ControllerBase
    {
        private readonly ApplicationDbContext _context;
        private readonly UserManager<IdentityUser> _userManager;
        private readonly SignInManager<IdentityUser> _signInManager;
        private readonly IUserData _userData;
        private readonly IEmailSender _emailSender;
        private readonly ILogger<UserController> _logger;
        private readonly string _appUrl;
        private readonly Registration _registration;

        public UserController(ApplicationDbContext context,
                              UserManager<IdentityUser> userManager,
                              SignInManager<IdentityUser> signInManager,
                              IUserData userData,
                              IEmailSender emailSender,
                              ILogger<UserController> logger,
                              Registration registration,
                              [FromKeyedServices("AppUrl")] string appUrl)
        {
            _context = context;
            _userManager = userManager;
            _signInManager = signInManager;
            _userData = userData;
            _emailSender = emailSender;
            _logger = logger;
            _registration = registration;
            _appUrl = appUrl;
        }

        private EmailChangeService? EmailChanges => HttpContext.RequestServices.GetService<EmailChangeService>();
        private ValidatedAccount? Account => HttpContext.Features.Get<ValidatedAccount>();

        [HttpGet]
        public async Task SendTestEmailToUser()
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var currentUser = Account is { Email: string email } account
                ? GetRecoveryRecipient(account.Id, email)
                : _userData.GetUserById(userId).First();

            await _emailSender.SendEmailAsync(currentUser, "test", "Hey, this is a test!");
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<bool> CheckUserEmailConfirmed(UserModel userModel)
        {
            IdentityUser? user = await _userManager.FindByEmailAsync(userModel.Email);
            if (user != null) { return user.EmailConfirmed; }

            return false;
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<bool> CheckUserExists(UserModel userModel)
        {
            if (Account is not null && EmailChanges is { } changes && userModel.Email is { Length: > 0 } address)
                return await changes.IsTakenAsync(_userManager.NormalizeEmail(address)!, HttpContext.RequestAborted);

            IdentityUser? user = await _userManager.FindByEmailAsync(userModel.Email);
            if (user != null) { return true; }

            return false;
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<bool> CheckPasswordValid(CheckPasswordModel checkPasswordModel)
        {
            var user = await _userManager.FindByEmailAsync(checkPasswordModel.Email);
            if (user == null) { return false; }

            var result = await _signInManager.CheckPasswordSignInAsync(user, checkPasswordModel.Password, lockoutOnFailure: true);
            if (result.IsNotAllowed && !user.EmailConfirmed)
            {
                // the web client needs a password verdict to open the confirmation page
                return await UnconfirmedPasswordCheck.CheckAsync(_userManager, user, checkPasswordModel.Password) &&
                    (await _userManager.ResetAccessFailedCountAsync(user)).Succeeded;
            }

            return result.Succeeded || result.RequiresTwoFactor;
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> SendPasswordResetEmail(UserModel userModel)
        {
            IdentityUser? existingUser = await _userManager.FindByEmailAsync(userModel.Email);
            if (existingUser?.Email is string email)
            {
                var token = await _userManager.GeneratePasswordResetTokenAsync(existingUser);
                string resetLink = BuildAccountLink("/resetpw", email, token);

                UserModel recipient = GetRecoveryRecipient(existingUser.Id, email);
                await _emailSender.SendPasswordResetLinkAsync(recipient, resetLink);

                return StatusCode(StatusCodes.Status200OK,
                    new Response { Status = "Success", Message = $"Password reset request sent to {existingUser.Email}." });
            }

            return StatusCode(StatusCodes.Status400BadRequest,
                new Response { Status = "Error", Message = "Could not send password reset email, please try again." });
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> ConfirmEmail(ConfirmEmailModel confirmEmailModel)
        {
            IdentityUser? user = await _userManager.FindByEmailAsync(confirmEmailModel.Email);
            if (user != null)
            {
                string decodedToken = confirmEmailModel.Token.Replace(" ", "+");
                if (_registration.Enabled
                    ? await _registration.ConfirmAsync(user, decodedToken)
                    : (await _userManager.ConfirmEmailAsync(user, decodedToken)).Succeeded)
                {
                    return StatusCode(StatusCodes.Status200OK,
                        new Response { Status = "Success", Message = "Email confirmed successfully." });
                }

                return BadRequest(
                new Response { Status = "Error", Message = "Could not confirm email address - tokens do not match." });
            }

            return BadRequest(
                new Response { Status = "Error", Message = "Could not confirm email address - user does not exist." });
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> ResetPassword(ResetPasswordModel model)
        {
            IdentityUser? existingUser = await _userManager.FindByEmailAsync(model.Email);
            if (existingUser != null)
            {
                string decodedToken = model.Token.Replace(" ", "+");

                var result = await ResetPasswordAndClearLockoutAsync(existingUser, decodedToken, model.Password);
                if (!result.Succeeded)
                {
                    return PasswordRejected(result);
                }

                await SendPasswordChangedNoticeAsync(existingUser);
                return Ok(new Response { Status = "Success", Message = "Password changed successfully." });
            }

            return StatusCode(StatusCodes.Status400BadRequest,
            new Response { Status = "Error", Message = "Could not reset password, please try again." });
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> SendPasswordChangeSuccessEmail(UserModel userModel)
        {
            if (EmailChanges is not null)
                return Ok(new Response { Status = "Success", Message = "Password change notice acknowledged." });

            IdentityUser? identityUser = string.IsNullOrWhiteSpace(userModel.Email)
                ? null
                : await _userManager.FindByEmailAsync(userModel.Email);
            string? email = identityUser?.Email ?? userModel.Email;
            // released clients still call this after the password request
            return Ok(new Response { Status = "Success", Message = $"Password changed successfully email sent to {email}." });
        }

        [HttpGet]
        public UserModel GetCurrentUser()
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var profile = _userData.GetUserById(userId).First();
            if (Account is { } account) profile.Email = account.Email;
            return profile;
        }

        [HttpGet]
        public UserSettingsModel GetCurrentUserSettings()
        {
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return _userData.GetUserSettingsById(userId);
        }

        [HttpPut]
        [Route("settings")]
        public IActionResult Put(UserSettingsModel updatedSettings)
        {
            if (updatedSettings.CleanUpDelayDays is < 1 or > 90 ||
                updatedSettings.DeleteDelayDays is < 1 or > 90)
            {
                return BadRequest();
            }

            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return _userData.UpdateSettingsData(updatedSettings, userId) ? Ok() : NotFound();
        }

        [Authorize(Roles = "Admin")]
        [HttpGet]
        [Route("Admin/GetAllUsers")]
        [Route("/api/User/Admin/GetAllUsers")]
        public List<ApplicationUserModel> GetAllUsers()
        {
            List<ApplicationUserModel> applicationUsers = new List<ApplicationUserModel>();

            var users = _context.Users.ToList();
            var userRoles = from user in _context.UserRoles
                            join role in _context.Roles on user.RoleId equals role.Id
                            select new { user.UserId, user.RoleId, role.Name };

            foreach (var user in users)
            {
                ApplicationUserModel applicationUserModel = new ApplicationUserModel
                {
                    Id = user.Id,
                    Email = user.Email
                };

                applicationUserModel.Roles = userRoles.Where(x => x.UserId == user.Id)
                    .ToDictionary(key => key.RoleId, val => val.Name);

                applicationUsers.Add(applicationUserModel);
            }

            return applicationUsers;
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> SendEmailConfirmationLink(UserModel userModel)
        {
            var existingUser = await _userManager.FindByEmailAsync(userModel.Email);

            if (existingUser?.Email is string email)
            {
                var token = await _userManager.GenerateEmailConfirmationTokenAsync(existingUser);
                string confirmLink = BuildAccountLink("/unconfirmedemail", email, token);
                userModel.Email = email;
                await _emailSender.SendConfirmationLinkAsync(userModel, confirmLink);
                return Ok();
            }

            return BadRequest();
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> Register(UserRegistrationModel user)
        {
            if (_registration.Enabled)
            {
                var account = await _registration.CreateAsync(user);
                if (account is null) return BadRequest();
                return await SendRegistrationConfirmationAsync(account, new UserModel
                {
                    Id = account.Id, Email = user.Email, FirstName = user.FirstName, LastName = user.LastName
                });
            }

            if (ModelState.IsValid)
            {
                var existingUser = await _userManager.FindByEmailAsync(user.Email);
                if (existingUser == null)
                {
                    IdentityUser newIdentityUser = new()
                    {
                        Email = user.Email,
                        UserName = user.Email,
                    };

                    IdentityResult result = await SaveAddressAsync(newIdentityUser.Id, _userManager.CreateAsync(newIdentityUser, user.Password));
                    if (result.Succeeded)
                    {
                        UserModel newUserModel = new UserModel() { Email = user.Email };
                        newUserModel.Id = newIdentityUser.Id;
                        newUserModel.FirstName = user.FirstName;
                        newUserModel.LastName = user.LastName;

                        _userData.CreateUser(newUserModel);
                        await _userManager.AddToRoleAsync(newIdentityUser, "User");

                        return await SendRegistrationConfirmationAsync(newIdentityUser, newUserModel);
                    }
                }
            }

            return BadRequest();
        }

        private async Task<IActionResult> SendRegistrationConfirmationAsync(IdentityUser account, UserModel recipient)
        {
            var token = await _userManager.GenerateEmailConfirmationTokenAsync(account);
            string confirmLink = BuildAccountLink("/unconfirmedemail", recipient.Email, token);
            await _emailSender.SendConfirmationLinkAsync(recipient, confirmLink);
            return Ok(new Response { Status = "Success", Message = $"User successfully created and email confirmation link sent to {recipient.Email}" });
        }

        [HttpPut]
        public async Task<IActionResult> UpdateName(ApplicationUserModel updatedUser)
        {
            if (ModelState.IsValid)
            {
                string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                IdentityUser? existingIdentityUser = await _userManager.FindByIdAsync(userId!);

                if (existingIdentityUser == null) { return BadRequest(); }
                else
                {
                    // update TaskFocusData - names
                    UserModel updatedUserModel = new()
                    {
                        Id = existingIdentityUser.Id,
                        FirstName = updatedUser.FirstName,
                        LastName = updatedUser.LastName,
                        ServerLastUpdated = updatedUser.ServerLastUpdated,
                        ClientLastUpdated = updatedUser.ClientLastUpdated
                    };

                    return _userData.UpdateUserName(updatedUserModel)
                        ? Ok()
                        : StatusCode(StatusCodes.Status500InternalServerError);
                } 
            }

            return BadRequest();
        }

        [HttpPut]
        public async Task<IActionResult> RequestUpdateEmail(ApplicationUserModel updatedUser, [FromQuery] bool resend = false)
        {
            if (EmailChanges is { } changes)
                return Account is { } account
                    ? EmailSendResponse(await changes.RequestAsync(account, updatedUser.Email, resend, HttpContext.RequestAborted))
                    : Forbid();

            if (ModelState.IsValid && !string.IsNullOrWhiteSpace(updatedUser.Email))
            {
                string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (DemoWorkspaces.StartedAt(userId) is not null) return BadRequest();
                UserModel currentUser = _userData.GetUserById(userId).First();
                IdentityUser? existingIdentityUser = await _userManager.FindByIdAsync(userId!);

                if (existingIdentityUser == null) { return BadRequest(); }
                else
                {
                    string previousEmail = string.Empty;
                    bool emailChanged = existingIdentityUser.Email != updatedUser.Email;
                    if (emailChanged) { previousEmail = existingIdentityUser.Email!; }
                    else { return BadRequest(); }

                    // send email confirmation link
                    var token = await _userManager.GenerateChangeEmailTokenAsync(existingIdentityUser, updatedUser.Email);
                    string confirmLink = BuildAccountLink("/unconfirmedupdatedemail", updatedUser.Email, token);

                    UserModel updatedUserModel = currentUser;
                    updatedUserModel.Email = updatedUser.Email;

                    await _emailSender.SendConfirmationLinkAsync(updatedUserModel, confirmLink);
                    return Ok();
                }
            }

            return BadRequest();
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> ConfirmUpdatedEmail(ConfirmUpdatedEmailModel confirmUpdatedEmailModel)
        {
            if (EmailChanges is not null) return InvalidEmailProof();

            IdentityUser? identityUser = await _userManager.FindByEmailAsync(confirmUpdatedEmailModel.OldEmail);
            if (identityUser != null)
            {
                string decodedToken = confirmUpdatedEmailModel.Token.Replace(" ", "+");
                identityUser.UserName = confirmUpdatedEmailModel.NewEmail;
                IdentityResult result = await SaveAddressAsync(identityUser.Id,
                    _userManager.ChangeEmailAsync(identityUser, confirmUpdatedEmailModel.NewEmail, decodedToken));

                if (result.Succeeded)
                {
                    // update TaskFocusData - email
                    UserModel userModel = _userData.GetUserById(identityUser.Id).First();
                    userModel.Email = confirmUpdatedEmailModel.NewEmail;
                    _userData.UpdateUser(userModel);

                    return StatusCode(StatusCodes.Status200OK,
                        new Response { Status = "Success", Message = "Update email confirmed successfully." });
                }

                if (!result.Errors.Any(error => error.Code == nameof(IdentityErrorDescriber.InvalidToken)))
                    return BadRequest(new Response { Status = "Error", Message = "Could not update the sign-in name." });
                return BadRequest(
                new Response { Status = "Error", Message = "Could not confirm updated email address - tokens do not match." });
            }

            return BadRequest(
                new Response { Status = "Error", Message = "Could not confirm updated email address - user does not exist." });
        }

        private async Task<IdentityResult> SaveAddressAsync(string userId, Task<IdentityResult> write)
        {
            try { return await write; }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                _logger.LogWarning("Could not save account address for user {UserId} (duplicate key).", userId);
                return IdentityResult.Failed();
            }
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult EmailChangeFlow() => EmailChanges is null ? NotFound() : new JsonResult("two-inbox");

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> ApproveEmailChange(EmailChangeProof model) => EmailChanges is { } changes
            ? EmailSendResponse(await changes.ApproveAsync(model.Proof, HttpContext.RequestAborted))
            : NotFound();

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> CheckEmailChangeProof(EmailChangeProof model) => EmailChanges is { } changes
            ? Ok(await changes.CheckAsync(model.Proof, Account, HttpContext.RequestAborted))
            : NotFound();

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> CompleteEmailChange(EmailChangeProof model)
        {
            if (EmailChanges is not { } changes) return NotFound();
            var matches = await changes.CompleteAsync(model.Proof, Account, HttpContext.RequestAborted);
            return matches is bool matched
                ? Ok(new { Status = "Success", Message = "Your email address has changed.", MatchesSession = matched })
                : InvalidEmailProof();
        }

        private IActionResult EmailSendResponse(EmailSendResult result)
        {
            if (result == EmailSendResult.Sent) return Ok();
            if (result == EmailSendResult.Wait)
            {
                Response.Headers.RetryAfter = "60";
                return StatusCode(StatusCodes.Status429TooManyRequests,
                    new Response { Status = "Error", Message = "Wait a minute before resending the email." });
            }
            if (result == EmailSendResult.Unavailable)
            {
                AccountSessions.RetryLater(Response);
                return new EmptyResult();
            }
            return InvalidEmailProof();
        }

        private IActionResult InvalidEmailProof() => BadRequest(new Response
        {
            Status = "Error",
            Message = "This email change cannot be completed. Try signing in with your new email or start a new request in Settings."
        });

        [HttpPut]
        public async Task<IActionResult> UpdatePassword(UserRegistrationModel updatedUserModel, [FromQuery] bool reportRejection = false)
        {
            if (EmailChanges is not null)
                return reportRejection
                    ? StatusCode(StatusCodes.Status403Forbidden, new Response
                    {
                        Status = "Error", Message = "Sign out and use Forgot password in your browser to change your password."
                    })
                    : Ok();

            // released desktops need the empty response to release their update guard and check the password
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            IdentityUser? existingUser = userId == null ? null : await _userManager.FindByIdAsync(userId);
            if (existingUser == null || string.IsNullOrEmpty(existingUser.UserName))
            {
                return reportRejection
                    ? BadRequest(new Response { Status = "Error", Message = "Could not change password, please try again." })
                    : Ok();
            }

            bool passwordMatches = await _userManager.CheckPasswordAsync(existingUser, updatedUserModel.Password);
            if (passwordMatches && existingUser.AccessFailedCount == 0 && !await _userManager.IsLockedOutAsync(existingUser))
            {
                return Ok();
            }

            var token = await _userManager.GeneratePasswordResetTokenAsync(existingUser);
            var result = await ResetPasswordAndClearLockoutAsync(existingUser, token, updatedUserModel.Password);
            if (!result.Succeeded)
            {
                return reportRejection ? PasswordRejected(result) : Ok();
            }

            if (!passwordMatches)
            {
                await SendPasswordChangedNoticeAsync(existingUser);
            }
            return Ok();
        }

        private IActionResult PasswordRejected(IdentityResult result)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(error.Code, error.Description);
            }
            return BadRequest(ModelState);
        }

        private async Task SendPasswordChangedNoticeAsync(IdentityUser user)
        {
            if (user.Email is not string email) { return; }

            try
            {
                UserModel recipient = GetRecoveryRecipient(user.Id, email);
                await _emailSender.SendEmailAsync(recipient, "Password changed", "Hello,<br><br>Your TaskFocus password has been successfully updated.");
            }
            catch (Exception ex)
            {
                // the password is already saved. a mail failure must preserve the password response.
                _logger.LogError("Could not send password change notice for user {UserId} ({FailureType}).", user.Id, ex.GetType().Name);
            }
        }

        private Task<IdentityResult> ResetPasswordAndClearLockoutAsync(IdentityUser user, string token, string password)
        {
            // Identity saves these fields with the password after validating the token and password
            user.LockoutEnd = null;
            user.AccessFailedCount = 0;
            return _userManager.ResetPasswordAsync(user, token, password);
        }

        private UserModel GetRecoveryRecipient(string userId, string email)
        {
            if (EmailChanges is not null) return new UserModel { Id = userId, Email = email };
            UserModel recipient = _userData.GetUserById(userId).FirstOrDefault() ?? new UserModel();
            recipient.Email = email;
            return recipient;
        }

        private string BuildAccountLink(string path, string? email, string token)
        {
            return QueryHelpers.AddQueryString($"{_appUrl}{path}", new Dictionary<string, string?>
            {
                ["email"] = email ?? string.Empty,
                ["token"] = token
            });
        }
    }
}
