using Eve.Content;
using Eve.Marshal;
using Eve.Services;
using Xunit;

namespace Eve.Host.Tests;

public sealed class AbyssalErrorAdapterTests
{
    [Fact]
    public void Invalid_key_arguments_are_a_tuple_including_the_empty_case()
    {
        foreach (var args in new PyValue[][] { [], [new PyInt(2500)] })
        {
            var error = AbyssalErrorAdapter.ClientError(3, args);
            var expected = MachoErrors.UserErrorPayload("AbyssError",
                [new KeyValuePair<PyValue, PyValue>(new PyStr("errors"),
                    new PyList([new PyTuple([new PyInt(3), new PyTuple(args)])]))]);
            Assert.Equal(expected, error.Error.Payload);
        }
    }

    [Fact]
    public void Fleet_mismatch_uses_the_shipped_Abyss_error_code()
    {
        var error = AbyssalErrorAdapter.FromRule(
            new AbyssalRuleException(AbyssalRuleCode.FleetMismatch, "membership differs"),
            isGateActivation: false);

        var errors = new PyList([
            new PyTuple([new PyInt(25), new PyTuple([])]),
        ]);
        var payload = MachoErrors.UserErrorPayload(
            "AbyssError",
            [new KeyValuePair<PyValue, PyValue>(new PyStr("errors"), errors)]);
        Assert.Equal(payload, error.Error.Payload);
    }


    [Fact]
    public void Admission_conflict_uses_the_clients_active_encounter_error()
    {
        var error = AbyssalErrorAdapter.FromRule(
            new AbyssalRuleException(AbyssalRuleCode.AdmissionConflict, "run already active"),
            isGateActivation: false);

        var payload = MachoErrors.UserErrorPayload(
            "AbyssError",
            [new(new PyStr("errors"), PyList.Of(Py.Tuple(new PyInt(1), new PyTuple([]))))]);
        Assert.Equal(payload, error.Error.Payload);
    }

    [Theory]
    [InlineData(AbyssalRuleCode.GateLocked)]
    [InlineData(AbyssalRuleCode.InvalidGate)]
    public void Gate_validation_refusal_contains_readable_text(AbyssalRuleCode rule)
    {
        var error = AbyssalErrorAdapter.FromRule(
            new AbyssalRuleException(rule, "gate validation failed"),
            isGateActivation: true);

        Assert.Equal(
            MachoErrors.CustomNotify("This gate cannot be activated.").Payload,
            error.Error.Payload);
    }

    [Fact]
    public void A_non_gate_rule_error_is_never_converted_to_gate_denial()
    {
        var error = AbyssalErrorAdapter.FromRule(
            new AbyssalRuleException(AbyssalRuleCode.RunExpired, "deadline passed"),
            isGateActivation: true);

        var errors = new PyList([
            new PyTuple([new PyInt(32), new PyTuple([])]),
        ]);
        var payload = MachoErrors.UserErrorPayload(
            "AbyssError",
            [new KeyValuePair<PyValue, PyValue>(new PyStr("errors"), errors)]);
        Assert.Equal(payload, error.Error.Payload);
    }

    [Fact]
    public void High_security_filament_refusal_matches_the_client_notification()
    {
        var error = AbyssalErrorAdapter.SecurityRestricted();

        var payload = MachoErrors.UserErrorPayload(
            "AbyssError",
            [new(new PyStr("errors"), PyList.Of(Py.Tuple(new PyInt(36), new PyTuple([]))))]);
        Assert.Equal(payload, error.Error.Payload);
    }
}
