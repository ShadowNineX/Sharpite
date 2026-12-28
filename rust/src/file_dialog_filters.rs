use std::ffi::CStr;

const MAX_GROUPS: usize = 16;
const MAX_NAME_UNITS: usize = 128;
const MAX_EXTENSIONS: usize = 64;
const MAX_EXTENSION_LENGTH: usize = 32;
const MAX_WIRE_LENGTH: usize =
    MAX_GROUPS * (MAX_NAME_UNITS * 3 + 2) + MAX_EXTENSIONS * (MAX_EXTENSION_LENGTH + 1);

#[derive(Debug, PartialEq, Eq)]
pub(crate) struct NamedFilter<'a> {
    pub(crate) name: &'a str,
    pub(crate) extensions: &'a str,
}

pub(crate) fn parse_named_filters(wire: &CStr) -> Option<Vec<NamedFilter<'_>>> {
    if wire.to_bytes().len() > MAX_WIRE_LENGTH {
        return None;
    }

    let mut groups = Vec::new();
    let mut extension_count = 0;
    for row in wire.to_str().ok()?.split('\n') {
        if groups.len() == MAX_GROUPS {
            return None;
        }
        let (name, extensions) = row.split_once('\t')?;
        if name.trim().is_empty()
            || name.encode_utf16().count() > MAX_NAME_UNITS
            || name.chars().any(char::is_control)
        {
            return None;
        }

        for extension in extensions.split(',') {
            extension_count += 1;
            if extension_count > MAX_EXTENSIONS
                || !(1..=MAX_EXTENSION_LENGTH).contains(&extension.len())
                || !extension.bytes().all(|value| value.is_ascii_alphanumeric())
            {
                return None;
            }
        }
        groups.push(NamedFilter { name, extensions });
    }
    Some(groups)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::CString;

    #[test]
    fn named_filters_keep_the_names_extensions_and_order() {
        assert_eq!(
            parse_named_filters(c"Documents 📄\tmd,TXT\nArchive\tZip,7z").unwrap(),
            [
                NamedFilter {
                    name: "Documents 📄",
                    extensions: "md,TXT"
                },
                NamedFilter {
                    name: "Archive",
                    extensions: "Zip,7z"
                },
            ]
        );
    }

    #[test]
    fn named_filters_reject_blank_control_or_malformed_fields() {
        for wire in [
            c"",
            c"\tzip",
            c" \tzip",
            c"Archive\r\tzip",
            c"Arc\u{0085}hive\tzip",
            c"Archive\tZIP\n",
            c"Archive\tZIP\tjar",
            c"Archive",
            c"Archive\t",
            c"Archive\tzip,",
            c"Archive\t.zip",
            c"Archive\tz*p",
            c"Archive\tarchive/zip",
            c"Archive\tfile_zip",
            c"Archive\té",
            c"Archive\t\xff",
        ] {
            assert!(parse_named_filters(wire).is_none(), "{wire:?}");
        }
    }

    #[test]
    fn named_filters_enforce_group_name_and_total_extension_boundaries() {
        let accepts = |input: String| parse_named_filters(&CString::new(input).unwrap()).is_some();
        let row = format!("{}\t{}", "📄".repeat(64), "z".repeat(MAX_EXTENSION_LENGTH));
        assert!(accepts(vec![row.clone(); MAX_GROUPS].join("\n")));
        assert!(!accepts(vec![row; MAX_GROUPS + 1].join("\n")));
        assert!(!accepts(format!("{}\tzip", "📄".repeat(65))));
        assert!(!accepts(format!(
            "Archive\t{}",
            "z".repeat(MAX_EXTENSION_LENGTH + 1)
        )));
        let extensions = vec!["zip"; MAX_EXTENSIONS].join(",");
        assert!(accepts(format!("Archive\t{extensions}")));
        assert!(!accepts(format!("Archive\t{extensions}\nMore\tjar")));
    }
}
