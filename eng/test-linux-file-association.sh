# Source after installing the demo into an isolated root and setting the XDG directories.
check_file_association() {
    package_root=$1
    work=$2
    data=$XDG_DATA_HOME
    document="$work/Open with spaces #1.spdoc"
    mime=application/vnd.sharpite.demo
    mkdir -p "$data/mime/packages" "$data/applications"
    cp "$package_root/usr/share/mime/packages/sharpite-demo.xml" "$data/mime/packages/"
    update-mime-database "$data/mime"
    printf 'A Sharpite document\n' > "$document"
    gio info -a standard::content-type "$document" | grep -Fx "  standard::content-type: $mime"

    # Keep GIO's real MIME dispatch while pointing it at the isolated install and recording the app exit.
    export SHARPITE_FILE_PROBE_APP="$package_root/usr/bin/sharpite-demo"
    export SHARPITE_FILE_PROBE_LOG="$work/file-open.log"
    export SHARPITE_FILE_PROBE_EXIT="$work/file-open.exit"
    cat > "$work/launch-document" <<'EOF'
#!/bin/sh
timeout -k 5s 45s "$SHARPITE_FILE_PROBE_APP" --smoke --no-tray --test-file-activation "$@" > "$SHARPITE_FILE_PROBE_LOG" 2>&1
printf '%s\n' "$?" > "$SHARPITE_FILE_PROBE_EXIT.tmp"
mv "$SHARPITE_FILE_PROBE_EXIT.tmp" "$SHARPITE_FILE_PROBE_EXIT"
EOF
    chmod +x "$work/launch-document"
    sed "s|^Exec=/usr/bin/sharpite-demo |Exec=\"$work/launch-document\" |" \
        "$package_root/usr/share/applications/sharpite-demo.desktop" > "$data/applications/sharpite-demo.desktop"
    gio mime "$mime" sharpite-demo.desktop
    gio open "$document"
    for _ in $(seq 1 50); do
        if [ -f "$SHARPITE_FILE_PROBE_EXIT" ]; then break; fi
        sleep 1
    done
    if [ ! -f "$SHARPITE_FILE_PROBE_EXIT" ] || [ "$(cat "$SHARPITE_FILE_PROBE_EXIT")" -ne 0 ]; then
        cat "$SHARPITE_FILE_PROBE_LOG" >&2
        return 1
    fi
    grep '^PASS: ' "$SHARPITE_FILE_PROBE_LOG"
    echo 'PASS: GIO opened the associated document in the installed app'
}
