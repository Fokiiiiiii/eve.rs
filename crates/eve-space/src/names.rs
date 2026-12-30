//! How the game names what is in space.
use std::fmt::Write as _;

fn decimal_len(number: i32) -> usize {
    number.unsigned_abs().checked_ilog10().unwrap_or(0) as usize + 1 + usize::from(number < 0)
}

struct Roman {
    number: i32,
    thousands: usize,
    digits: [&'static str; 3],
}

impl Roman {
    fn new(number: i32) -> Self {
        const HUNDREDS: [&str; 10] = ["", "C", "CC", "CCC", "CD", "D", "DC", "DCC", "DCCC", "CM"];
        const TENS: [&str; 10] = ["", "X", "XX", "XXX", "XL", "L", "LX", "LXX", "LXXX", "XC"];
        const ONES: [&str; 10] = ["", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX"];
        let value = number.max(0) as usize;
        Self {
            number,
            thousands: value / 1000,
            digits: [HUNDREDS[value / 100 % 10], TENS[value / 10 % 10], ONES[value % 10]],
        }
    }

    fn len(&self) -> usize {
        if self.number <= 0 {
            decimal_len(self.number)
        } else {
            self.thousands + self.digits[0].len() + self.digits[1].len() + self.digits[2].len()
        }
    }

    fn append(&self, text: &mut String) {
        if self.number <= 0 {
            write!(text, "{}", self.number).expect("writing to String cannot fail");
        } else {
            for _ in 0..self.thousands {
                text.push('M');
            }
            for digit in self.digits {
                text.push_str(digit);
            }
        }
    }
}

/// The Roman numeral of a planet's number (1 is I). Numbers below 1 are written as themselves.
pub fn roman(number: i32) -> String {
    let roman = Roman::new(number);
    let mut text = String::with_capacity(roman.len());
    roman.append(&mut text);
    text
}

fn planet_prefix(system: &str, celestial_index: i32, suffix_len: usize) -> String {
    let roman = Roman::new(celestial_index);
    let mut text = String::with_capacity(system.len() + 1 + roman.len() + suffix_len);
    text.push_str(system);
    text.push(' ');
    roman.append(&mut text);
    text
}

/// A planet: the system and its number (`Manifest IV`).
pub fn planet(system: &str, celestial_index: i32) -> String {
    planet_prefix(system, celestial_index, 0)
}

/// A moon: its planet and its number (`Manifest IV - Moon 2`).
pub fn moon(system: &str, planet_index: i32, moon_index: i32) -> String {
    let mut text = planet_prefix(system, planet_index, " - Moon ".len() + decimal_len(moon_index));
    write!(&mut text, " - Moon {moon_index}").expect("writing to String cannot fail");
    text
}

/// An asteroid belt (`Manifest IV - Asteroid Belt 1`).
pub fn belt(system: &str, planet_index: i32, belt_index: i32) -> String {
    let mut text = planet_prefix(system, planet_index, " - Asteroid Belt ".len() + decimal_len(belt_index));
    write!(&mut text, " - Asteroid Belt {belt_index}").expect("writing to String cannot fail");
    text
}

/// The star (`Manifest - Star`).
pub fn star(system: &str) -> String {
    let mut result = String::with_capacity(system.len() + " - Star".len());
    result.push_str(system);
    result.push_str(" - Star");
    result
}

/// A stargate, named for where it leads (`Stargate (Yulai)`).
pub fn stargate(destination_system: &str) -> String {
    let mut result = String::with_capacity("Stargate (".len() + destination_system.len() + 1);
    result.push_str("Stargate (");
    result.push_str(destination_system);
    result.push(')');
    result
}

/// A station: where it is, whose it is, and (for most) what kind of station it is.
pub fn station(
    system: &str,
    celestial_index: i32,
    moon_index: Option<i32>,
    owner: &str,
    operation: Option<&str>,
) -> String {
    let operation = operation.filter(|operation| !operation.is_empty());
    let moon_len = moon_index.map_or(0, |index| " - Moon ".len() + decimal_len(index));
    let operation_len = operation.map_or(0, |operation| 1 + operation.len());
    let mut text =
        planet_prefix(system, celestial_index, moon_len + " - ".len() + owner.len() + operation_len);
    if let Some(index) = moon_index {
        write!(&mut text, " - Moon {index}").expect("writing to String cannot fail");
    }
    text.push_str(" - ");
    text.push_str(owner);
    if let Some(operation) = operation {
        text.push(' ');
        text.push_str(operation);
    }
    text
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exact_capacity_and_format_for_large_signed_and_unicode_inputs() {
        assert_eq!(roman(i32::MIN), "-2147483648");
        let max = roman(i32::MAX);
        assert_eq!(max, format!("{}DCXLVII", "M".repeat(2_147_483)));
        assert_eq!(max.len(), max.capacity());
        let cases = [
            (planet("", 0), " 0"),
            (planet("星系", -3), "星系 -3"),
            (moon("星系", 1994, i32::MIN), "星系 MCMXCIV - Moon -2147483648"),
            (belt("宇宙", 4, i32::MAX), "宇宙 IV - Asteroid Belt 2147483647"),
            (station("宇宙", 0, Some(-1), "社名", Some("設備")), "宇宙 0 - Moon -1 - 社名 設備"),
            (station("", i32::MIN, None, "", Some("")), " -2147483648 - "),
            (station("", i32::MIN, None, "", None), " -2147483648 - "),
        ];
        for (actual, expected) in cases {
            assert_eq!(actual, expected);
            assert_eq!(actual.capacity(), actual.len());
        }
    }

    #[test]
    fn star_and_stargate_names_preserve_text() {
        for (input, expected_star, expected_gate) in [
            ("", " - Star", "Stargate ()"),
            ("A", "A - Star", "Stargate (A)"),
            ("星系🚀", "星系🚀 - Star", "Stargate (星系🚀)"),
            ("a(b) - {c}", "a(b) - {c} - Star", "Stargate (a(b) - {c})"),
        ] {
            let star_name = star(input);
            let gate_name = stargate(input);
            assert_eq!(star_name, expected_star);
            assert_eq!(gate_name, expected_gate);
        }
    }

    #[test]
    fn numbers_are_written_in_roman() {
        assert_eq!(roman(1), "I");
        assert_eq!(roman(4), "IV");
        assert_eq!(roman(9), "IX");
        assert_eq!(roman(14), "XIV");
        assert_eq!(roman(1994), "MCMXCIV");
        assert_eq!(roman(0), "0");
        assert_eq!(roman(-3), "-3");
    }

    #[test]
    fn celestials_are_named_as_the_reference_names_them() {
        assert_eq!(planet("Manifest", 4), "Manifest IV");
        assert_eq!(moon("Manifest", 7, 12), "Manifest VII - Moon 12");
        assert_eq!(belt("Manifest", 5, 1), "Manifest V - Asteroid Belt 1");
        assert_eq!(star("Manifest"), "Manifest - Star");
        assert_eq!(stargate("Yulai"), "Stargate (Yulai)");
    }

    #[test]
    fn a_station_is_named_for_its_place_owner_and_operation() {
        assert_eq!(
            station("Manifest", 5, None, "AIR Laboratories", Some("Trade Center")),
            "Manifest V - AIR Laboratories Trade Center"
        );
        assert_eq!(
            station("Manifest", 4, Some(5), "Paragon", Some("Fulfillment Center")),
            "Manifest IV - Moon 5 - Paragon Fulfillment Center"
        );
        assert_eq!(station("Manifest", 6, None, "CONCORD Bureau", None), "Manifest VI - CONCORD Bureau");
        assert_eq!(station("Manifest", 6, None, "CONCORD", Some("")), "Manifest VI - CONCORD");
    }
}
