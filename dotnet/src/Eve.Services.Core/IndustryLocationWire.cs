using Eve.Marshal;

namespace Eve.Services.Core;

public static class IndustryLocationWire
{
    public const string ClassName = "industry.Location";

    // A new-style Python object carries its attributes in the reduce header's state dict.
    public static IReadOnlyList<KeyValuePair<PyValue, PyValue>> State(PyObjectEx value) => value switch
    {
        // The client sends the class in the constructor tuple and the location fields as keyword arguments.
        { Kind: ObjectExKind.Ex2, Header: PyTuple { Items: [PyTuple { Items: [PyToken { Value: "industry.job.Location" or ClassName }] }, PyDict state] } }
            => state.Entries,
        { Kind: ObjectExKind.Ex1, Header: PyTuple { Items: [PyToken { Value: ClassName or "industry.job.Location" }, PyTuple, PyDict state, ..] } }
            => state.Entries,
        _ => value.Dict,
    };
}
