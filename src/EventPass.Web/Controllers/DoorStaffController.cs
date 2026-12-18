using System.Security.Claims;
using EventPass.Core;
using EventPass.Core.Entities;
using EventPass.Core.Models;
using EventPass.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EventPass.Web.Controllers;

[Authorize(Roles = Roles.Organiser)]
[ServiceFilter(typeof(OrganiserAuditFilter))]
[Route("organiser/doorstaff")]
public class DoorStaffController : Controller
{
    private readonly UserManager<AppUser> _users;
    public DoorStaffController(UserManager<AppUser> users) => _users = users;
    private string Me => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        var now = DateTimeOffset.UtcNow;
        var staff = await _users.Users.AsNoTracking().Where(u => u.OrganiserId == Me).OrderBy(u => u.Email)
            .Select(u => new DoorStaffRow(u.Id, u.Email!, u.LockoutEnd != null && u.LockoutEnd > now)).ToListAsync();
        return View(staff);
    }

    [HttpGet("create")]
    public IActionResult Create() => View(new DoorStaffForm());

    [HttpPost("create")]
    public async Task<IActionResult> Create(DoorStaffForm form)
    {
        if (!ModelState.IsValid) return View(form);
        var email = form.Email.Trim();
        var user = new AppUser { UserName = email, Email = email, EmailConfirmed = true, OrganiserId = Me };
        var result = await _users.CreateAsync(user, form.InitialPassword);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors) ModelState.AddModelError(e.Code.StartsWith("Password") ? nameof(form.InitialPassword) : nameof(form.Email), e.Description);
            return View(form);
        }
        await _users.AddToRoleAsync(user, Roles.DoorStaff);
        return RedirectToAction(nameof(Index));
    }

    // Disabling = lockout until far in the future. Login is refused (with the generic message), the account's cookie
    // is invalidated by a new security stamp, and the scanner JWT is rejected because the API re-reads the account on every call.
    // E-mail confirmation is NOT implemented (accounts are active as soon as they are created).
    private static readonly DateTimeOffset DisabledUntil = new(9000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [HttpPost("{id}/disable")]
    public async Task<IActionResult> Disable(string id)
    {
        var user = await OwnDoorStaffAsync(id);
        if (user is null) return NotFound();
        await _users.SetLockoutEnabledAsync(user, true);
        await _users.SetLockoutEndDateAsync(user, DisabledUntil);
        await _users.UpdateSecurityStampAsync(user);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("{id}/enable")]
    public async Task<IActionResult> Enable(string id)
    {
        var user = await OwnDoorStaffAsync(id);
        if (user is null) return NotFound();
        await _users.SetLockoutEndDateAsync(user, null);
        await _users.ResetAccessFailedCountAsync(user);
        await _users.UpdateSecurityStampAsync(user);
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Only a DoorStaff account created by the calling organiser; anything else behaves as missing (404).</summary>
    private async Task<AppUser?> OwnDoorStaffAsync(string id)
    {
        var user = await _users.FindByIdAsync(id);
        return user is not null && user.OrganiserId == Me && await _users.IsInRoleAsync(user, Roles.DoorStaff) ? user : null;
    }
}

public sealed record DoorStaffRow(string Id, string Email, bool Disabled);
