using EventPass.Core.Services;

namespace EventPass.Tests;

public class CheckInTests : IClassFixture<DbFixture>
{
    private readonly DbFixture _f;
    public CheckInTests(DbFixture f) => _f = f;

    private async Task<(int Ev, int Type, string Id)> OneTicketAsync(TimeSpan? ends = null)
    {
        var (ev, type) = await _f.SeedAsync(10, ends);
        var r = await _f.Service.ReserveAndIssueAsync(type, 1);
        return (ev, type, r.PublicIds[0]);
    }

    [Fact]
    public async Task Twenty_parallel_scans_of_one_ticket_exactly_one_ok()
    {
        _f.Time.Set(DbFixture.T0);
        var (ev, _, id) = await OneTicketAsync();
        var gate = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            return await _f.Service.CheckInAsync(id, ev);
        })).ToArray();
        gate.SetResult();
        var res = await Task.WhenAll(tasks);
        Assert.Equal(1, res.Count(r => r == CheckInResult.Ok));
        Assert.Equal(19, res.Count(r => r == CheckInResult.AlreadyUsed));
    }

    [Fact]
    public async Task Second_scan_is_already_used()
    {
        var (ev, _, id) = await OneTicketAsync();
        Assert.Equal(CheckInResult.Ok, await _f.Service.CheckInAsync(id, ev));
        Assert.Equal(CheckInResult.AlreadyUsed, await _f.Service.CheckInAsync(id, ev));
    }

    [Fact]
    public async Task Wrong_event_is_rejected_and_ticket_stays_usable()
    {
        var (ev, _, id) = await OneTicketAsync();
        var (otherEv, _) = await _f.SeedAsync(1);
        Assert.Equal(CheckInResult.WrongEvent, await _f.Service.CheckInAsync(id, otherEv));
        Assert.Equal(CheckInResult.Ok, await _f.Service.CheckInAsync(id, ev));
    }

    [Fact]
    public async Task Refunded_ticket_is_rejected()
    {
        var (ev, _, id) = await OneTicketAsync();
        Assert.Equal(RefundResult.Refunded, await _f.Service.RefundAsync(id));
        Assert.Equal(CheckInResult.Refunded, await _f.Service.CheckInAsync(id, ev));
    }

    [Fact]
    public async Task Unknown_id_is_invalid()
    {
        var (ev, _, _) = await OneTicketAsync();
        Assert.Equal(CheckInResult.Invalid, await _f.Service.CheckInAsync(PublicIdGenerator.New(), ev));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("' OR 1=1 --xxxxxxxxxxxx")]
    public async Task Malformed_id_is_invalid(string? bad)
    {
        var (ev, _, _) = await OneTicketAsync();
        Assert.Equal(CheckInResult.Invalid, await _f.Service.CheckInAsync(bad, ev));
    }

    [Fact]
    public async Task Tampered_id_is_invalid_and_real_ticket_unaffected()
    {
        var (ev, _, id) = await OneTicketAsync();
        // flip last char (still well-formed), change case of first letter, and swap a middle char
        var flipped = id[..^1] + (id[^1] == 'A' ? 'B' : 'A');
        var lowered = id.ToLowerInvariant() == id ? id.ToUpperInvariant() : id.ToLowerInvariant();
        Assert.Equal(CheckInResult.Invalid, await _f.Service.CheckInAsync(flipped, ev));
        Assert.Equal(CheckInResult.Invalid, await _f.Service.CheckInAsync(lowered, ev));
        Assert.Equal(CheckInResult.Invalid, await _f.Service.CheckInAsync(id + "A", ev));
        Assert.Equal(CheckInResult.Ok, await _f.Service.CheckInAsync(id, ev));
    }

    [Fact]
    public async Task Event_ended_is_rejected_using_injected_time()
    {
        var (ev, _, id) = await OneTicketAsync(ends: TimeSpan.FromHours(2));
        try
        {
            _f.Time.Set(DbFixture.T0.AddHours(2));          // exactly at end: ended
            Assert.Equal(CheckInResult.EventEnded, await _f.Service.CheckInAsync(id, ev));
            _f.Time.Set(DbFixture.T0.AddHours(2).AddTicks(-10_000_000)); // 1 s before end: ok
            Assert.Equal(CheckInResult.Ok, await _f.Service.CheckInAsync(id, ev));
        }
        finally { _f.Time.Set(DbFixture.T0); }
    }
}
