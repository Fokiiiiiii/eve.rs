using Eve.Marshal;

namespace Eve.Services.Core;

public static class IndustryLocationWire
{
    public const string ClassName = "industry.Location";

    // A new-style Python object carries its attributes in the reduce header's state dict.
    public static IReadOnlyList<KeyValuePair<PyValue, PyValue>> State(PyObjectEx value) => value switch
    {
        { Kind: ObjectExKind.Ex1, Header: PyTuple { Items: [PyToken { Value: ClassName or "industry.job.Location" }, PyTuple, PyDict state, ..] } }
            => state.Entries,
        _ => value.Dict,
    };
}
