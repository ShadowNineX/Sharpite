# Shared by the disposable macOS disk-image fixtures.
create_fixture_dmg() (
    destination=$1
    log_directory=$2
    shift 2
    attempt=1
    while :; do
        log="$log_directory/create-image-$attempt.log"
        if LC_ALL=C "$@" >"$log" 2>&1; then
            cat "$log"
            return 0
        else
            status=$?
        fi
        cat "$log" >&2
        if [ "$attempt" -ge 3 ] || [ -e "$destination" ] || [ -L "$destination" ] ||
            [ "$(tail -n 1 "$log")" != 'hdiutil: create failed - Resource busy' ]; then
            return "$status"
        fi
        echo "Disk image resource busy on attempt $attempt. Retrying in $attempt second(s)." >&2
        sleep "$attempt"
        attempt=$((attempt + 1))
    done
)
