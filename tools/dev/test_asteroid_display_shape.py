#!/usr/bin/env python3
"""Check repository-owned asteroid display DTO declarations textually.

This narrow scanner does not evaluate C# preprocessor directives or Rust cfg
attributes. It does not verify compiled activity or runtime compatibility.
"""
from pathlib import Path
import re
import sys
import unittest

ROOT = Path(__file__).resolve().parents[2]
RUST_PATH = "crates/eve-space/src/link/mod.rs"
CS_PATH = "dotnet/src/Eve.Space/SimMessages.cs"

# Logical fields, source types, and vector shape. C# lists do not enforce
# cardinality in their declaration; only Rust's fixed array does so.
FIELDS = (
    ("solar_system_id", "i32", "SolarSystemId", "int"),
    ("asteroid_id", "i64", "AsteroidId", "long"),
    ("type_id", "i32", "TypeId", "int"),
    ("group_id", "i32", "GroupId", "int"),
    ("category_id", "i32", "CategoryId", "int"),
    ("name", "String", "Name", "string"),
    ("graphic_id", "Option<i32>", "GraphicId", "int?"),
    ("position", "[f64;3]", "Position", "IReadOnlyList<double>"),
    ("direction", "[f64;3]", "Direction", "IReadOnlyList<double>"),
    ("radius", "f64", "Radius", "double"),
    ("units_remaining", "i64", "UnitsRemaining", "long"),
)


def mask_noncode(source: str, *, nested_blocks: bool) -> str:
    """Mask line/block comments and ordinary quoted literals, preserving newlines.

    This is intentionally a narrow declaration scanner, not a language parser.
    Raw/verbatim strings are unsupported and fail closed if encountered.
    Rust block comments may nest; C# block comments may not.
    """
    out = list(source)
    def blank(start: int, end: int):
        out[start:end] = ["\n" if ch == "\n" else " " for ch in source[start:end]]

    i = 0
    while i < len(source):
        start = i
        if source.startswith("//", i):
            i = source.find("\n", i + 2)
            if i < 0:
                i = len(source)
        elif source.startswith("/*", i):
            i += 2
            depth = 1
            while depth and i < len(source):
                if nested_blocks and source.startswith("/*", i):
                    depth += 1
                    i += 2
                elif source.startswith("*/", i):
                    depth -= 1
                    i += 2
                else:
                    i += 1
            if depth:
                raise AssertionError("unterminated block comment")
        elif source.startswith(('"""', '@"'), i) or (
            nested_blocks and re.compile(r'r#*"').match(source, i)
        ):
            raise AssertionError("unsupported raw/verbatim string in declaration source")
        elif source[i] == '"':
            i += 1
            while i < len(source) and source[i] != '"':
                i += 2 if source[i] == "\\" else 1
            if i >= len(source):
                raise AssertionError("unterminated quoted literal")
            i += 1
        elif source[i] == "'" and (char := re.compile(r"'(?:\\.|[^'\\\n])'").match(source, i)):
            i += len(char.group())
        else:
            i += 1
            continue
        blank(start, i)
    return "".join(out)


RUST_RECORD = r"^[ \t]*pub\s+struct\s+AsteroidPlacement\s*\{([^{}]*)\}"
CS_RECORD = r"^[ \t]*public\s+sealed\s+record\s+SimPlaceAsteroid\s*\(([^()]*)\)\s*:\s*SimMessage\s*;"


def single_record(source: str, pattern: str, *, nested_blocks: bool) -> str:
    records = re.findall(pattern, mask_noncode(source, nested_blocks=nested_blocks), re.MULTILINE)
    if len(records) != 1:
        raise AssertionError(f"expected one selected record, got {len(records)}")
    return records[0].strip().rstrip(",")


def normalized_type(kind: str) -> str:
    # Ignore whitespace around type punctuation, but not inside identifiers.
    return re.sub(r"\s*([<>\[\];?])\s*", r"\1", kind.strip())


def rust_fields(source: str) -> list[tuple[str, str]]:
    body = single_record(source, RUST_RECORD, nested_blocks=True)
    result = []
    for field in body.split(","):
        match = re.fullmatch(r"\s*pub\s+(\w+)\s*:\s*(.+?)\s*", field, re.DOTALL)
        if not match:
            raise AssertionError(f"unrecognized Rust field: {field!r}")
        name, kind = match.groups()
        result.append((name, normalized_type(kind)))
    return result


def cs_fields(source: str) -> list[tuple[str, str]]:
    body = single_record(source, CS_RECORD, nested_blocks=False)
    result = []
    for field in body.split(","):
        match = re.fullmatch(r"\s*(.+?)\s+(\w+)\s*", field, re.DOTALL)
        if not match:
            raise AssertionError(f"unrecognized C# field: {field!r}")
        kind, name = match.groups()
        result.append((name, normalized_type(kind)))
    return result


# Fixed synthetic declarations, independent of live declaration formatting.
RUST_SAMPLE = """pub struct AsteroidPlacement {
    pub solar_system_id: i32, pub asteroid_id: i64, pub type_id: i32,
    pub group_id: i32, pub category_id: i32, pub name: String,
    pub graphic_id: Option<i32>, pub position: [f64;3],
    pub direction: [f64;3], pub radius: f64, pub units_remaining: i64,
}"""
CS_SAMPLE = """public sealed record SimPlaceAsteroid(
    int SolarSystemId, long AsteroidId, int TypeId, int GroupId,
    int CategoryId, string Name, int? GraphicId,
    IReadOnlyList<double> Position, IReadOnlyList<double> Direction,
    double Radius, long UnitsRemaining) : SimMessage;"""


class AsteroidDisplayShapeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.rust = (ROOT / RUST_PATH).read_text(encoding="utf-8")
        cls.cs = (ROOT / CS_PATH).read_text(encoding="utf-8")

    def validate(self, rust: str, cs: str):
        self.assertEqual([(r, t) for r, t, _, _ in FIELDS], rust_fields(rust))
        self.assertEqual([(c, t) for _, _, c, t in FIELDS], cs_fields(cs))

    def test_current_display_record(self):
        self.validate(self.rust, self.cs)

    def test_fixed_synthetic_positive(self):
        self.validate(RUST_SAMPLE, CS_SAMPLE)

    def test_comments_and_whitespace_do_not_change_shape(self):
        rust = RUST_SAMPLE.replace("pub struct", "   pub /* nested /* comment */ */ struct")
        rust = rust.replace("Option<i32>", "Option < i32 >").replace("[f64;3]", "[ f64 ; 3 ]")
        cs = CS_SAMPLE.replace("public sealed", "  public\n/* comment */ sealed")
        cs = cs.replace("IReadOnlyList<double>", "IReadOnlyList < double >").replace("int? GraphicId", "int ? GraphicId")
        self.validate("// ignored declaration\n" + rust, "/* ignored text */\n" + cs)

    def test_schema_drift_is_detected(self):
        rust, cs = RUST_SAMPLE, CS_SAMPLE
        changes = [
            (rust.replace("Option<i32>", "i32"), cs),
            (rust.replace("[f64;3]", "[f64;4]"), cs),
            (rust.replace("units_remaining", "quantity"), cs),
            (rust.replace("i32", "i 32", 1), cs),
            (rust, cs.replace("int? GraphicId", "int GraphicId")),
            (rust, cs.replace("IReadOnlyList<double>", "IReadOnlyList<float>")),
            (rust, cs.replace("int TypeId, int GroupId", "int GroupId, int TypeId")),
            ("/*\n" + rust + "\n*/", cs),
            (rust, "/*\n" + cs + "\n*/"),
            ("\n".join("//" + line for line in rust.splitlines()), cs),
            (rust, "\n".join("//" + line for line in cs.splitlines())),
            ("/*\n" + rust + "\n*/\n" + rust.replace("Option<i32>", "i32"), cs),
            (rust, "/*\n" + cs + "\n*/\n" + cs.replace("int? GraphicId", "int GraphicId")),
            (rust + "\n" + rust, cs),
            (rust, cs + "\n" + cs),
        ]
        for changed_rust, changed_cs in changes:
            with self.subTest(rust=changed_rust, cs=changed_cs):
                self.assertNotEqual((rust, cs), (changed_rust, changed_cs))
                with self.assertRaises(AssertionError):
                    self.validate(changed_rust, changed_cs)


if __name__ == "__main__":
    if len(sys.argv) >= 3 and sys.argv[1] == "--root":
        ROOT = Path(sys.argv.pop(2)).resolve()
        sys.argv.pop(1)
    unittest.main()
