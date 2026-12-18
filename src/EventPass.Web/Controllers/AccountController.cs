using EventPass.Core.Entities;
using EventPass.Core.Models;
using EventPass.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EventPass.Web.Controllers;

[Route("account")]
public class AccountController : Controller
{
    private readonly UserManager<AppUser> _users;
    private readonly SignInManager<AppUser> _signIn;
    private readonly ILogger<AccountController> _log;
    private readonly DummyPasswordHash _dummy;

    public AccountController(UserManager<AppUser> users, SignInManager<AppUser> signIn, ILogger<AccountController> log, DummyPasswordHash dummy)
    {
        _users = users; _signIn = signIn; _log = log; _dummy = dummy;
    }

    [HttpGet("register")]
    public IActionResult Register() => View(new RegisterForm());

    [HttpPost("register"), EnableRateLimiting("register")]
    public async Task<IActionResult> Register(RegisterForm form)
    {
        if (!ModelState.IsValid) return View(form);
        var role = form.AccountType == SelfRegisterRole.Organiser ? Roles.Organiser : Roles.Attendee;
        var user = new AppUser { UserName = form.Email.Trim(), Email = form.Email.Trim(), FirstName = string.IsNullOrWhiteSpace(form.FirstName) ? null : form.FirstName.Trim() };
        var result = await _users.CreateAsync(user, form.Password);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors) ModelState.AddModelError(e.Code.StartsWith("Password") ? nameof(form.Password) : nameof(form.Email), e.Description);
            return View(form);
        }
        await _users.AddToRoleAsync(user, role);
        await _signIn.SignInAsync(user, isPersistent: false);
        _log.LogInformation("User registered with role {Role}", role); // no e-mail, no password
        return RedirectToAction("Index", "Home");
    }

    [HttpGet("login")]
    public IActionResult Login(string? returnUrl = null) { ViewData["ReturnUrl"] = returnUrl; return View(new LoginForm()); }

    [HttpPost("login"), EnableRateLimiting("login")]
    public async Task<IActionResult> Login(LoginForm form, string? returnUrl = null)
    {
        ViewData["ReturnUrl"] = returnUrl;
        if (!ModelState.IsValid) return View(form);
        var user = await _users.FindByEmailAsync(form.Email.Trim());
        Microsoft.AspNetCore.Identity.SignInResult result;
        if (user is null)
        {
            _dummy.Burn(form.Password); // same cost as a real check: no timing difference between known and unknown e-mails
            result = Microsoft.AspNetCore.Identity.SignInResult.Failed;
        }
        else result = await _signIn.PasswordSignInAsync(user, form.Password, form.RememberMe, lockoutOnFailure: true);
        if (result.Succeeded)
            return !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl) : RedirectToAction("Index", "Home");
        // One message for wrong password, unknown e-mail and lockout: the page never says whether an account exists.
        if (result.IsLockedOut)
        {
            _dummy.Burn(form.Password); // a locked account skips the hash inside Identity; spend the same time
            _log.LogWarning("Login blocked: account locked out"); // server log only, no e-mail
        }
        ModelState.AddModelError("", "Invalid e-mail or password.");
        return View(form);
    }

    [Authorize, HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        await _signIn.SignOutAsync();
        return RedirectToAction("Index", "Home");
    }

    [HttpGet("accessdenied")]
    public IActionResult AccessDenied() => View();
}
