using System.ComponentModel.DataAnnotations;
using EventPass.Core.Services;

namespace EventPass.Core.Models;

public class EventForm : IValidatableObject
{
    [Required, StringLength(120, MinimumLength = 1)]
    public string Name { get; set; } = "";

    [StringLength(200)]
    public string Venue { get; set; } = "";

    [StringLength(4000)]
    public string Description { get; set; } = "";

    /// <summary>Wall-clock start in <see cref="TimeZoneId"/>.</summary>
    [Required, DataType(DataType.DateTime), Display(Name = "Starts (local)")]
    public DateTime? StartLocal { get; set; }

    [Required, DataType(DataType.DateTime), Display(Name = "Ends (local)")]
    public DateTime? EndLocal { get; set; }

    [Required, StringLength(64), Display(Name = "Time zone")]
    public string TimeZoneId { get; set; } = "UTC";

    public DateTime? StartUtc() => StartLocal is { } s ? TimeZones.LocalToUtc(s, TimeZoneId) : null;
    public DateTime? EndUtc() => EndLocal is { } e ? TimeZones.LocalToUtc(e, TimeZoneId) : null;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (TimeZones.Find(TimeZoneId) is null)
        {
            yield return new ValidationResult("Unknown time zone id.", new[] { nameof(TimeZoneId) });
            yield break;
        }
        if (StartLocal is null || EndLocal is null) yield break;
        var s = StartUtc();
        var e = EndUtc();
        if (s is null) yield return new ValidationResult("The start time does not exist in this time zone (daylight-saving gap).", new[] { nameof(StartLocal) });
        if (e is null) yield return new ValidationResult("The end time does not exist in this time zone (daylight-saving gap).", new[] { nameof(EndLocal) });
        if (s is { } su && e is { } eu && eu <= su)
            yield return new ValidationResult("The event must end after it starts.", new[] { nameof(EndLocal) });
    }
}

public class TicketTypeForm : IValidatableObject
{
    [Required, StringLength(80, MinimumLength = 1)]
    public string Name { get; set; } = "";

    [Range(typeof(decimal), "0", "100000", ErrorMessage = "Price must be between 0 and 100000.")]
    public decimal Price { get; set; }

    [Range(1, 100000, ErrorMessage = "Capacity must be between 1 and 100000.")]
    public int Capacity { get; set; }

    [DataType(DataType.DateTime), Display(Name = "Sales start (local, optional)")]
    public DateTime? SalesStartLocal { get; set; }

    [DataType(DataType.DateTime), Display(Name = "Sales end (local, optional)")]
    public DateTime? SalesEndLocal { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (decimal.Round(Price, 2) != Price)
            yield return new ValidationResult("Price can have at most 2 decimal places.", new[] { nameof(Price) });
        if (SalesStartLocal is { } s && SalesEndLocal is { } e && e <= s)
            yield return new ValidationResult("Sales must end after they start.", new[] { nameof(SalesEndLocal) });
    }
}

public enum SelfRegisterRole { Attendee = 0, Organiser = 1 }

public class RegisterForm : IValidatableObject
{
    [Required, EmailAddress, StringLength(256)]
    public string Email { get; set; } = "";

    [Required, DataType(DataType.Password), StringLength(128)]
    public string Password { get; set; } = "";

    [DataType(DataType.Password), Compare(nameof(Password), ErrorMessage = "Passwords do not match."), Display(Name = "Confirm password")]
    public string ConfirmPassword { get; set; } = "";

    [StringLength(50), Display(Name = "First name (optional)")]
    public string? FirstName { get; set; }

    [Display(Name = "Account type")]
    public SelfRegisterRole AccountType { get; set; } = SelfRegisterRole.Attendee;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // Enum binding accepts any integer; DoorStaff (and anything else) must never be self-selected.
        if (!Enum.IsDefined(AccountType))
            yield return new ValidationResult("Choose Attendee or Organiser.", new[] { nameof(AccountType) });
    }
}

public class LoginForm
{
    [Required, EmailAddress, StringLength(256)]
    public string Email { get; set; } = "";
    [Required, DataType(DataType.Password), StringLength(128)]
    public string Password { get; set; } = "";
    [Display(Name = "Remember me")]
    public bool RememberMe { get; set; }
}

public class DoorStaffForm
{
    [Required, EmailAddress, StringLength(256)]
    public string Email { get; set; } = "";
    [Required, DataType(DataType.Password), StringLength(128), Display(Name = "Initial password")]
    public string InitialPassword { get; set; } = "";
}
