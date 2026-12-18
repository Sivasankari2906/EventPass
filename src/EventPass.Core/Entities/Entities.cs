using Microsoft.AspNetCore.Identity;

namespace EventPass.Core.Entities;

public enum TicketStatus { Valid = 0, CheckedIn = 1, Refunded = 2 }

public static class Roles
{
    public const string Organiser = "Organiser";
    public const string Attendee = "Attendee";
    public const string DoorStaff = "DoorStaff";
    public static readonly string[] All = { Organiser, Attendee, DoorStaff };
}

public class AppUser : IdentityUser
{
    /// <summary>Set only for DoorStaff accounts: the Id of the organiser who created (and owns) the account.</summary>
    public string? OrganiserId { get; set; }
    /// <summary>Optional first name; the only personal name shown to door staff and in organiser reports.</summary>
    public string? FirstName { get; set; }
}

public class Event
{
    public int Id { get; set; }
    /// <summary>URL-safe unique identifier used in /e/{slug}. Null only for legacy rows created before stage 2A.</summary>
    public string? Slug { get; set; }
    public string Name { get; set; } = "";
    public string Venue { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime StartsAtUtc { get; set; }
    public DateTime EndsAtUtc { get; set; }
    /// <summary>IANA time zone id (for example Europe/London) used to display and edit the event's local times.</summary>
    public string TimeZoneId { get; set; } = "UTC";
    public bool IsPublished { get; set; }
    /// <summary>Id of the owning organiser (AppUser.Id). Null only for legacy rows.</summary>
    public string? OrganiserId { get; set; }
    public List<TicketType> TicketTypes { get; set; } = new();
}

public class TicketType
{
    public int Id { get; set; }
    public int EventId { get; set; }
    public Event? Event { get; set; }
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
    public int Capacity { get; set; }
    public int Sold { get; set; }
    /// <summary>Sales window in UTC; null means open-ended on that side.</summary>
    public DateTime? SalesStartUtc { get; set; }
    public DateTime? SalesEndUtc { get; set; }
}

public class Order
{
    public int Id { get; set; }
    public int TicketTypeId { get; set; }
    public TicketType? TicketType { get; set; }
    public int Quantity { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    /// <summary>Buyer (AppUser.Id). Null only for stage-1 orders created through the service directly.</summary>
    public string? UserId { get; set; }
    /// <summary>Client-supplied checkout GUID. One checkout creates one Order per ticket type, all sharing this key.</summary>
    public string? IdempotencyKey { get; set; }
    public decimal Total { get; set; }
    /// <summary>SIMULATED payment: "DEMO" when paid through the demo button. No real payment exists.</summary>
    public string? PaymentMethod { get; set; }
    public DateTime? PaidAtUtc { get; set; }
}

public class Ticket
{
    public int Id { get; set; }
    /// <summary>Random 128-bit id, Base64Url (22 chars). The only identifier exposed outside the system.</summary>
    public string PublicId { get; set; } = "";
    public int OrderId { get; set; }
    public Order? Order { get; set; }
    public int TicketTypeId { get; set; }
    public TicketType? TicketType { get; set; }
    public int EventId { get; set; }
    public Event? Event { get; set; }
    public TicketStatus Status { get; set; } = TicketStatus.Valid;
    public DateTime? CheckedInAt { get; set; }
}
