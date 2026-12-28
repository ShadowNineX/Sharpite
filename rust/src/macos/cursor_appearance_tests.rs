use super::preferred;

#[test]
fn transparent_cursor_overrides_a_shape_without_discarding_it() {
    let icon = Some("crosshair");
    let mut hidden = None;
    assert_eq!(preferred(hidden.as_ref(), icon.as_ref()), icon);
    hidden = Some("transparent");
    assert_eq!(preferred(hidden.as_ref(), icon.as_ref()), hidden);
    assert_eq!(preferred(hidden.as_ref(), None), hidden);
    hidden = None;
    assert_eq!(preferred(hidden.as_ref(), icon.as_ref()), icon);
    assert_eq!(preferred::<&str>(hidden.as_ref(), None), None);
}
