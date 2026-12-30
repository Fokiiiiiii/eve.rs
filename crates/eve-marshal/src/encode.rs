use crate::MAX_DEPTH;
use crate::error::{MarshalError, Result};
use crate::packed_row;
use crate::string_table::STRING_TABLE;
use crate::value::{ObjectExKind, SubStream, Value};
use crate::wire::{MARSHAL_HEADER, op};

/// Encode `value` as a marshal stream: the 0x7E magic, a zero save count and
/// the value. This is the payload of a packet, without the length prefix.
pub fn encode(value: &Value) -> Result<Vec<u8>> {
    let mut out = Vec::with_capacity(256);
    encode_into(value, &mut out)?;
    Ok(out)
}

/// Like [`encode`], appending to `out` (useful to reuse a buffer).
pub fn encode_into(value: &Value, out: &mut Vec<u8>) -> Result<()> {
    out.push(MARSHAL_HEADER);
    out.extend_from_slice(&[0, 0, 0, 0]);
    Encoder { out, depth: 0, row_scratch: Default::default() }.value(value)
}

/// Encode `value` and prefix the 4-byte little-endian payload length.
pub fn encode_packet(value: &Value) -> Result<Vec<u8>> {
    // A frame starts with four length bytes, the five-byte marshal header
    // and at least one value byte. Avoid growing the buffer just for these.
    let mut out = Vec::with_capacity(16);
    out.extend_from_slice(&[0; 4]);
    encode_into(value, &mut out)?;
    let length =
        u32::try_from(out.len() - 4).map_err(|_| MarshalError::OutOfRange("packet larger than 4 GiB"))?;
    out[..4].copy_from_slice(&length.to_le_bytes());
    Ok(out)
}

// Fixed string-table entries are indexed at compile time. Insertion in
// wire order ensures the first occurrence wins, including duplicate keys.
const INDEX_SIZE: usize = 1024;
const INDEX_MASK: usize = INDEX_SIZE - 1;

const fn table_hash(text: &str) -> usize {
    let bytes = text.as_bytes();
    let mut hash = 0xcbf2_9ce4_8422_2325u64;
    let mut index = 0;
    while index < bytes.len() {
        hash = (hash ^ bytes[index] as u64).wrapping_mul(0x0000_0100_0000_01b3);
        index += 1;
    }
    hash as usize & INDEX_MASK
}

const INDEX: [u8; INDEX_SIZE] = {
    assert!(STRING_TABLE.len() < INDEX_SIZE && STRING_TABLE.len() <= u8::MAX as usize);
    let mut slots = [0; INDEX_SIZE];
    let mut position = 0;
    while position < STRING_TABLE.len() {
        let mut slot = table_hash(STRING_TABLE[position]);
        while slots[slot] != 0 {
            slot = (slot + 1) & INDEX_MASK;
        }
        slots[slot] = (position + 1) as u8;
        position += 1;
    }
    slots
};

const STRING_TABLE_MAX_BYTES: usize = {
    let mut maximum = 0;
    let mut index = 0;
    while index < STRING_TABLE.len() {
        let length = STRING_TABLE[index].len();
        if length > maximum {
            maximum = length;
        }
        index += 1;
    }
    maximum
};

const STRING_TABLE_LENGTHS: [bool; STRING_TABLE_MAX_BYTES + 1] = {
    let mut lengths = [false; STRING_TABLE_MAX_BYTES + 1];
    let mut index = 0;
    while index < STRING_TABLE.len() {
        lengths[STRING_TABLE[index].len()] = true;
        index += 1;
    }
    lengths
};

fn string_table_index(text: &str) -> Option<u8> {
    // Neither oversized strings nor lengths absent from the table can match.
    if !STRING_TABLE_LENGTHS.get(text.len()).copied().unwrap_or(false) {
        return None;
    }
    let mut slot = table_hash(text);
    loop {
        let index = INDEX[slot];
        if index == 0 {
            return None;
        }
        if STRING_TABLE[usize::from(index) - 1] == text {
            return Some(index);
        }
        slot = (slot + 1) & INDEX_MASK;
    }
}

pub(crate) struct Encoder<'a> {
    pub(crate) out: &'a mut Vec<u8>,
    depth: usize,
    pub(crate) row_scratch: packed_row::EncodeScratch,
}

impl<'a> Encoder<'a> {
    /// The `PutSizeEx` length: one byte below 255, else 0xFF and a u32.
    pub(crate) fn size(&mut self, size: usize) -> Result<()> {
        if size < 0xff {
            self.out.push(size as u8);
        } else {
            let size =
                u32::try_from(size).map_err(|_| MarshalError::OutOfRange("length larger than 4 GiB"))?;
            self.out.push(0xff);
            self.out.extend_from_slice(&size.to_le_bytes());
        }
        Ok(())
    }

    fn integer(&mut self, value: i64) {
        match value {
            -1 => self.out.push(op::MINUS_ONE),
            0 => self.out.push(op::ZERO_INTEGER),
            1 => self.out.push(op::ONE_INTEGER),
            -128..=127 => self.out.extend_from_slice(&[op::BYTE, value as i8 as u8]),
            -32768..=32767 => {
                self.out.push(op::SIGNED_SHORT);
                self.out.extend_from_slice(&(value as i16).to_le_bytes());
            }
            -2_147_483_648..=2_147_483_647 => {
                self.out.push(op::LONG);
                self.out.extend_from_slice(&(value as i32).to_le_bytes());
            }
            _ => {
                self.out.push(op::LONG_LONG);
                self.out.extend_from_slice(&value.to_le_bytes());
            }
        }
    }

    fn string(&mut self, text: &str) -> Result<()> {
        if !text.is_ascii() {
            self.sized(op::WSTRING_UTF8, text.as_bytes())?;
            return Ok(());
        }
        match text.len() {
            0 => self.out.push(op::EMPTY_STRING),
            1 => self.out.extend_from_slice(&[op::CHAR_STRING, text.as_bytes()[0]]),
            length => {
                if let Some(index) = string_table_index(text) {
                    self.out.extend_from_slice(&[op::STRING_TABLE_ITEM, index]);
                } else {
                    self.out.push(op::LONG_STRING);
                    self.size(length)?;
                    self.out.extend_from_slice(text.as_bytes());
                }
            }
        }
        Ok(())
    }

    fn byte_string(&mut self, bytes: &[u8]) -> Result<()> {
        match bytes.len() {
            0 => self.out.push(op::EMPTY_STRING),
            1 => self.out.extend_from_slice(&[op::CHAR_STRING, bytes[0]]),
            length @ 2..=255 => {
                self.out.extend_from_slice(&[op::SHORT_STRING, length as u8]);
                self.out.extend_from_slice(bytes);
            }
            length => {
                self.out.push(op::LONG_STRING);
                self.size(length)?;
                self.out.extend_from_slice(bytes);
            }
        }
        Ok(())
    }

    fn sized(&mut self, opcode: u8, bytes: &[u8]) -> Result<()> {
        self.out.push(opcode);
        self.size(bytes.len())?;
        self.out.extend_from_slice(bytes);
        Ok(())
    }

    fn pairs(&mut self, pairs: &[(Value, Value)], value_first: bool) -> Result<()> {
        for (key, value) in pairs {
            if value_first {
                self.value(value)?;
                self.value(key)?;
            } else {
                self.value(key)?;
                self.value(value)?;
            }
        }
        Ok(())
    }

    pub(crate) fn value(&mut self, value: &Value) -> Result<()> {
        if self.depth >= MAX_DEPTH {
            return Err(MarshalError::TooDeep);
        }
        self.depth += 1;
        let result = self.value_inner(value);
        self.depth -= 1;
        result
    }

    fn value_inner(&mut self, value: &Value) -> Result<()> {
        match value {
            Value::None => self.out.push(op::NONE),
            Value::Bool(flag) => self.out.push(if *flag { op::TRUE } else { op::FALSE }),
            Value::Int(number) => self.integer(*number),
            Value::Long(number) => {
                self.out.push(op::LONG_LONG);
                self.out.extend_from_slice(&number.to_le_bytes());
            }
            Value::Real(number) => {
                if *number == 0.0 {
                    self.out.push(op::ZERO_REAL);
                } else {
                    self.out.push(op::REAL);
                    self.out.extend_from_slice(&number.to_le_bytes());
                }
            }
            Value::BigUnsigned(bytes) => {
                self.out.push(op::VAR_INTEGER);
                let needs_sign_padding = bytes.last().is_some_and(|byte| byte & 0x80 != 0);
                self.size(bytes.len() + usize::from(needs_sign_padding))?;
                self.out.extend_from_slice(bytes);
                if needs_sign_padding {
                    self.out.push(0);
                }
            }
            Value::BigSigned(bytes) => self.sized(op::VAR_INTEGER, bytes)?,
            Value::Str(text) => self.string(text)?,
            Value::Bytes(bytes) => self.byte_string(bytes)?,
            Value::Buffer(bytes) => self.sized(op::BUFFER, bytes)?,
            Value::WString(text) => {
                if text.is_empty() {
                    self.out.push(op::EMPTY_WSTRING);
                } else {
                    self.sized(op::WSTRING_UTF8, text.as_bytes())?;
                }
            }
            Value::Token(text) => self.sized(op::TOKEN, text.as_bytes())?,
            Value::Tuple(items) => {
                match items.len() {
                    0 => self.out.push(op::EMPTY_TUPLE),
                    1 => self.out.push(op::ONE_TUPLE),
                    2 => self.out.push(op::TWO_TUPLE),
                    length => {
                        self.out.push(op::TUPLE);
                        self.size(length)?;
                    }
                }
                for item in items {
                    self.value(item)?;
                }
            }
            Value::List(items) => match items.len() {
                0 => self.out.push(op::EMPTY_LIST),
                1 => {
                    self.out.push(op::ONE_LIST);
                    self.value(&items[0])?;
                }
                length => {
                    self.out.push(op::LIST);
                    self.size(length)?;
                    for item in items {
                        self.value(item)?;
                    }
                }
            },
            Value::Dict(entries) => {
                self.out.push(op::DICT);
                self.size(entries.len())?;
                // The wire stores each pair value first, then key.
                self.pairs(entries, true)?;
            }
            Value::Object { name, args } => {
                self.out.push(op::OBJECT);
                self.value(name)?;
                self.value(args)?;
            }
            Value::ObjectEx { kind, header, list, dict } => {
                self.out.push(match kind {
                    ObjectExKind::Ex1 => op::OBJECT_EX1,
                    ObjectExKind::Ex2 => op::OBJECT_EX2,
                });
                self.value(header)?;
                for item in list {
                    self.value(item)?;
                }
                self.out.push(op::PACKED_TERMINATOR);
                self.pairs(dict, false)?;
                self.out.push(op::PACKED_TERMINATOR);
            }
            Value::SubStruct(inner) => {
                self.out.push(op::SUB_STRUCT);
                self.value(inner)?;
            }
            Value::SubStream(SubStream::Decoded(inner)) => {
                self.out.push(op::SUB_STREAM);
                self.length_prefixed(|encoder| {
                    encoder.out.push(MARSHAL_HEADER);
                    encoder.out.extend_from_slice(&[0, 0, 0, 0]);
                    encoder.value(inner)
                })?;
            }
            Value::SubStream(SubStream::Raw(bytes)) => self.sized(op::SUB_STREAM, bytes)?,
            Value::Checksummed { checksum, value } => {
                self.out.push(op::CHECKSUMMED_STREAM);
                self.out.extend_from_slice(&checksum.to_le_bytes());
                self.value(value)?;
            }
            Value::CPickled(bytes) => {
                let end = crate::pickle::find_end(bytes, 0, bytes.len())?;
                if end != bytes.len() {
                    return Err(MarshalError::Unencodable("pickle has bytes after its STOP opcode"));
                }
                self.out.push(op::CPICKLED);
                self.out.extend_from_slice(bytes);
            }
            Value::PackedRow(row) => packed_row::encode(self, row)?,
            Value::SavedGraph(graph) => self.value(graph.root())?,
            Value::SavedReference(reference) => {
                let value =
                    reference.value().ok_or(MarshalError::Unencodable("unresolved saved reference"))?;
                self.value(&value)?;
            }
        }
        Ok(())
    }

    /// Write a size field followed by whatever `body` appends, without
    /// building the body in a scratch buffer: the body is encoded in place
    /// behind a one-byte size slot, and widened afterwards if it turns out
    /// to need the five-byte form.
    fn length_prefixed(&mut self, body: impl FnOnce(&mut Self) -> Result<()>) -> Result<()> {
        let slot = self.out.len();
        self.out.push(0);
        let start = self.out.len();
        body(self)?;
        let length = self.out.len() - start;
        if length < 0xff {
            self.out[slot] = length as u8;
        } else {
            let length =
                u32::try_from(length).map_err(|_| MarshalError::OutOfRange("length larger than 4 GiB"))?;
            self.out[slot] = 0xff;
            self.out.splice(start..start, length.to_le_bytes());
        }
        Ok(())
    }
}
