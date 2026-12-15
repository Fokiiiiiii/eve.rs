using Eve.Crimewatch;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Crimewatch;
using Xunit;

namespace Eve.Services.Crimewatch.Tests;

public sealed class PlayerBountyRpcTests
{
    [Fact]
    public async Task A_float_over_the_bounty_limit_reports_the_maximum_and_non_finite_values_are_refused()
    {
        var rpc = new PlayerBountyRpc(null!, null!, null!, null!,
            (_, _) => ValueTask.FromResult(new PlayerBountyOwner(BountyOwnerKind.Character)), () => 0);

        Assert.Equal("Bounty cannot exceed 100000000000 ISK.", await RefusalTextAsync(new PyReal(100_000_000_000.01)));
        Assert.Equal("Bounty must be at least 1000000 ISK for this target.", await RefusalTextAsync(new PyReal(double.NaN)));
        Assert.Equal("Bounty must be at least 1000000 ISK for this target.", await RefusalTextAsync(new PyReal(double.PositiveInfinity)));
        Assert.Equal("Bounty must be at least 1000000 ISK for this target.", await RefusalTextAsync(new PyReal(double.NegativeInfinity)));

        async Task<string> RefusalTextAsync(PyValue amount)
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rpc.HandleAsync(new ServiceCall
            {
                Method = "AddToBounty",
                Args = [new PyLong(90_000_001), amount],
                Session = new ClientSession { CharacterId = 90_000_002 },
            }).AsTask());
            Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
            var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header);
            var args = Assert.IsType<PyTuple>(header.Items[1]);
            var fields = Assert.IsType<PyDict>(args.Items[1]);
            return Assert.IsType<PyStr>(fields.Entries.Single(entry => JsSemantics.StringValue(entry.Key) == "notify").Value).Value;
        }
    }
}
