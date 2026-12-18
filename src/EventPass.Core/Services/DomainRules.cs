using System.Globalization;
using System.Text;
using EventPass.Core.Entities;

namespace EventPass.Core.Services;

public enum SaleState { NotYetOnSale, OnSale, SaleEnded, SoldOut }

/// <summary>Pure domain rules (no I/O), unit-tested directly.</summary>
public static class DomainRules
{
    /// <summary>A ticket type's capacity may never drop below the number of tickets already sold.</summary>
    public static bool IsCapacityAllowed(int newCapacity, int sold) => newCapacity >= 1 && newCapacity >= sold;

    /// <summary>Window is [start, end): start inclusive, end exclusive; a null side is open. SoldOut wins over window state only when the window is otherwise open.</summary>
    public static SaleState GetSaleState(DateTime? startUtc, DateTime? endUtc, int capacity, int sold, DateTime nowUtc)
    {
        if (startUtc is { } s && nowUtc < s) return SaleState.NotYetOnSale;
        if (endUtc is { } e && nowUtc >= e) return SaleState.SaleEnded;
        return capacity - sold <= 0 ? SaleState.SoldOut : SaleState.OnSale;
    }

    public static SaleState GetSaleState(TicketType t, DateTime nowUtc) =>
        GetSaleState(t.SalesStartUtc, t.SalesEndUtc, t.Capacity, t.Sold, nowUtc);

    public static int Remaining(int capacity, int sold) => Math.Max(0, capacity - sold);

    /// <summary>Lower-case ASCII slug: letters and digits separated by single hyphens, max 80 chars; "event" if nothing usable.</summary>
    public static string Slugify(string? name)
    {
        var sb = new StringBuilder();
        var lastHyphen = true;
        foreach (var ch in (name ?? "").Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsAsciiLetterOrDigit(ch)) { sb.Append(char.ToLowerInvariant(ch)); lastHyphen = false; }
            else if (!lastHyphen) { sb.Append('-'); lastHyphen = true; }
            if (sb.Length >= 80) break;
        }
        var s = sb.ToString().Trim('-');
        return s.Length == 0 ? "event" : s;
    }

    public static bool IsValidSlug(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 100) return false;
        if (s[0] == '-' || s[^1] == '-' || s.Contains("--")) return false;
        foreach (var c in s) if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')) return false;
        return true;
    }
}

public static class TimeZones
{
    public static TimeZoneInfo? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return null; }
        catch (InvalidTimeZoneException) { return null; }
    }

    /// <summary>
    /// Converts a wall-clock time in the zone to UTC. Returns null when the zone is unknown or the time does not exist (DST gap).
    /// An AMBIGUOUS time (clocks go back, the wall time happens twice) always resolves to the EARLIER instance, the one
    /// still on daylight-saving time (the larger UTC offset). It is deterministic; the form does not ask the user which
    /// of the two they mean, and the other instance cannot be entered.
    /// </summary>
    public static DateTime? LocalToUtc(DateTime local, string? zoneId)
    {
        var tz = Find(zoneId);
        if (tz is null) return null;
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(unspecified)) return null;
        if (tz.IsAmbiguousTime(unspecified))
        {
            var daylightOffset = tz.GetAmbiguousTimeOffsets(unspecified).Max();
            return DateTime.SpecifyKind(unspecified - daylightOffset, DateTimeKind.Utc);
        }
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, tz);
    }

    public static DateTime UtcToLocal(DateTime utc, string? zoneId)
    {
        var tz = Find(zoneId) ?? TimeZoneInfo.Utc;
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz);
    }

    /// <summary>Selectable IANA ids (contain '/') plus UTC.</summary>
    public static IReadOnlyList<string> Selectable() =>
        TimeZoneInfo.GetSystemTimeZones().Select(z => z.Id).Where(i => i == "UTC" || i.Contains('/')).OrderBy(i => i, StringComparer.Ordinal).ToList();
}
