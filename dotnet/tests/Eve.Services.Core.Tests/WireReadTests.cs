using Eve.Marshal;

namespace Eve.Services.Core.Tests;

public sealed class WireReadTests
{
    [Fact]
    public void A_client_value_reads_the_same_whichever_kind_carries_it()
    {
        Assert.Equal((7L, 7L, null, null), (WireRead.Integer(new PyInt(7)), WireRead.Integer(new PyLong(7)), WireRead.Integer(new PyReal(7)), WireRead.Integer(null)));
        Assert.Equal((7L, null, null), (WireRead.Whole(new PyReal(7)), WireRead.Whole(new PyReal(7.5)), WireRead.Whole(new PyReal(double.NaN))));
        Assert.Equal((0L, 0L, 5L), (WireRead.Positive(new PyInt(-5)), WireRead.Positive(PyNone.Instance), WireRead.Positive(new PyLong(5))));
        Assert.Equal((null, 5L), (WireRead.PositiveOrNull(new PyInt(0)), WireRead.PositiveOrNull(new PyInt(5))));
        Assert.Equal([3L, 1L], WireRead.PositiveIds(new PyTuple([new PyInt(3), new PyLong(3), new PyInt(-1), new PyStr("x"), new PyInt(1)])));
        Assert.True(WireRead.TryBoolean(new PyInt(0), out var off) && !off && WireRead.TryBoolean(PyBool.True, out var on) && on);
        Assert.False(WireRead.TryBoolean(new PyInt(2), out _) || WireRead.TryBoolean(null, out _));
    }

    [Fact]
    public void A_role_refusal_carries_its_label_as_the_pair_the_client_formats() =>
        Assert.Equal(
            MachoErrors.UserErrorPayload("CrpAccessDenied",
                [new(new PyStr("reason"), new PyTuple([new PyInt(101), new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles")]))]),
            MachoErrors.CorporationAccessDenied().Error.Payload);
}
