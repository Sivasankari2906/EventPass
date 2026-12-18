using EventPass.Core.Services;

namespace EventPass.Tests;

public class TicketingTests : IClassFixture<DbFixture>
{
    private readonly DbFixture _f;
    public TicketingTests(DbFixture f) => _f = f;

    [Fact]
    public async Task Twenty_parallel_buyers_for_five_tickets_exactly_five_succeed()
    {
        var (_, typeId) = await _f.SeedAsync(capacity: 5);
        var gate = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            return await _f.Service.ReserveAndIssueAsync(typeId, 1);
        })).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(5, results.Count(r => r.Status == ReserveStatus.Ok));
        Assert.Equal(15, results.Count(r => r.Status == ReserveStatus.SoldOut));
        Assert.Equal(5, await _f.SoldAsync(typeId));
        Assert.Equal(5, await _f.TicketCountAsync(typeId));
        var ids = results.SelectMany(r => r.PublicIds).ToList();
        Assert.Equal(5, ids.Distinct().Count());
        Assert.All(ids, id => Assert.True(PublicIdGenerator.IsWellFormed(id)));
    }

    [Fact]
    public async Task Multi_ticket_order_is_all_or_nothing()
    {
        var (_, typeId) = await _f.SeedAsync(capacity: 3);
        var big = await _f.Service.ReserveAndIssueAsync(typeId, 4);
        Assert.Equal(ReserveStatus.SoldOut, big.Status);
        Assert.Equal(0, await _f.SoldAsync(typeId));
        var ok = await _f.Service.ReserveAndIssueAsync(typeId, 3);
        Assert.Equal(ReserveStatus.Ok, ok.Status);
        Assert.Equal(3, ok.PublicIds.Count);
        Assert.Equal(3, await _f.SoldAsync(typeId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task Non_positive_quantity_is_refused(int qty)
    {
        var (_, typeId) = await _f.SeedAsync(capacity: 5);
        var r = await _f.Service.ReserveAndIssueAsync(typeId, qty);
        Assert.Equal(ReserveStatus.InvalidQuantity, r.Status);
        Assert.Equal(0, await _f.SoldAsync(typeId));
        Assert.Equal(0, await _f.TicketCountAsync(typeId));
    }

    [Fact]
    public async Task Unknown_ticket_type_is_reported()
    {
        var r = await _f.Service.ReserveAndIssueAsync(999_999, 1);
        Assert.Equal(ReserveStatus.UnknownTicketType, r.Status);
    }

    [Fact]
    public async Task Refund_frees_capacity_once()
    {
        var (_, typeId) = await _f.SeedAsync(capacity: 1);
        var a = await _f.Service.ReserveAndIssueAsync(typeId, 1);
        Assert.Equal(ReserveStatus.SoldOut, (await _f.Service.ReserveAndIssueAsync(typeId, 1)).Status);

        var tasks = Enumerable.Range(0, 10).Select(_ => Task.Run(() => _f.Service.RefundAsync(a.PublicIds[0]))).ToArray();
        var res = await Task.WhenAll(tasks);
        Assert.Equal(1, res.Count(x => x == RefundResult.Refunded));
        Assert.Equal(9, res.Count(x => x == RefundResult.AlreadyRefunded));
        Assert.Equal(0, await _f.SoldAsync(typeId));
        Assert.Equal(ReserveStatus.Ok, (await _f.Service.ReserveAndIssueAsync(typeId, 1)).Status);
    }

    [Fact]
    public async Task Checked_in_ticket_cannot_be_refunded_and_unknown_refund_is_not_found()
    {
        var (ev, typeId) = await _f.SeedAsync(capacity: 2);
        var a = await _f.Service.ReserveAndIssueAsync(typeId, 1);
        Assert.Equal(CheckInResult.Ok, await _f.Service.CheckInAsync(a.PublicIds[0], ev));
        Assert.Equal(RefundResult.AlreadyCheckedIn, await _f.Service.RefundAsync(a.PublicIds[0]));
        Assert.Equal(1, await _f.SoldAsync(typeId));
        Assert.Equal(RefundResult.NotFound, await _f.Service.RefundAsync(PublicIdGenerator.New()));
    }

    [Fact]
    public void Qr_png_has_png_signature_and_content()
    {
        var png = QrService.Png(PublicIdGenerator.New());
        Assert.True(png.Length > 100);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.Take(8).ToArray());
        Assert.Throws<ArgumentException>(() => QrService.Png(""));
    }

    [Fact]
    public void Public_ids_are_128_bit_base64url_and_unique()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => PublicIdGenerator.New()).ToList();
        Assert.Equal(1000, ids.Distinct().Count());
        Assert.All(ids, id =>
        {
            Assert.Equal(22, id.Length);
            Assert.Equal(16, System.Buffers.Text.Base64Url.DecodeFromChars(id).Length);
        });
    }
}
