"""Verify that the managed fixture used the real FileChooser and Documents portals."""

import re
import sys
from pathlib import Path, PurePosixPath


def assert_named_filters(request):
    # dbus-monitor renders filters as a(sa(us)) and current_filter as (sa(us)).
    first = (
        'struct { string "Text documents" array [ '
        'struct { uint32 0 string "*.[tT][xX][tT]" } '
        'struct { uint32 0 string "*.[tT][eE][xX][tT]" } ] }'
    )
    second = (
        'struct { string "Archives" array [ '
        'struct { uint32 0 string "*.[zZ][iI][pP]" } '
        'struct { uint32 0 string "*.7[zZ]" } ] }'
    )
    for key, expected in (
        ("filters", f"variant array [ {first} {second} ]"),
        ("current_filter", f"variant {first}"),
    ):
        entries = re.findall(
            rf'(?ms)^( +)dict entry\(\n +string "{key}"\n(.*?)^\1\)$',
            request,
        )
        lexeme_pattern = r'"[^"\n]*"|[^\s"]+'
        if len(entries) != 1 or re.findall(lexeme_pattern, entries[0][1]) != re.findall(lexeme_pattern, expected):
            raise SystemExit(f"Unexpected {key} in the managed OpenFile request.")


bus = Path(sys.argv[1]).read_text(encoding="utf-8")
app = Path(sys.argv[2]).read_text(encoding="utf-8")
messages = re.split(r"(?m)(?=^(?:method call|signal) )", bus)
document = re.search(r"(?m)^DOCUMENT: (/.+)$", app)
if not document:
    raise SystemExit("Missing the document path read inside Flatpak.")
document_uri = PurePosixPath(document[1]).as_uri()
for title, status in (("Sharpite portal cancel", 1), ("Sharpite portal choose", 0)):
    calls = [
        message for message in messages
        if "interface=org.freedesktop.portal.FileChooser; member=OpenFile" in message
        and f'string "{title}"' in message
    ]
    if len(calls) != 1:
        raise SystemExit(f"Expected exactly one public OpenFile request for {title}.")
    sender = re.search(r"sender=:([\d.]+)\b", calls[0])
    token = re.search(r'string "handle_token"\s+variant\s+string "([A-Za-z0-9_]+)"', calls[0])
    if sender is None or token is None:
        raise SystemExit(f"Missing sender or token for {title}.")
    request_path = f'/org/freedesktop/portal/desktop/request/{sender[1].replace(".", "_")}/{token[1]}'
    backends = [
        message for message in messages
        if "interface=org.freedesktop.impl.portal.FileChooser; member=OpenFile" in message
        and f'object path "{request_path}"' in message
        and 'string "org.sharpite.PortalPickerCi"' in message
        and f'string "{title}"' in message
    ]
    responses = [
        message for message in messages
        if f"path={request_path}; interface=org.freedesktop.portal.Request; member=Response" in message
    ]
    if len(backends) != 1 or len(responses) != 1:
        raise SystemExit(f"Missing correlated backend request or response for {title}.")
    actual_status = re.search(r"\n +uint32 (\d+)\n", responses[0])
    if actual_status is None or int(actual_status[1]) != status:
        raise SystemExit(f"Unexpected response status for {title}.")
    if status == 0:
        assert_named_filters(calls[0])
        if f'string "{document_uri}"' not in responses[0]:
            raise SystemExit("The portal returned a different document from the one read by the fixture.")

print("PASS: FileChooser requests and responses match the Flatpak app and the selected document")
print("PASS: FileChooser OpenFile carries ordered named filters and the first default group")
