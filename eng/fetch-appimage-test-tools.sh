#!/bin/sh
# Stage verified, pinned AppImage tools in a disposable build directory.
set -eu
tools=${1:?usage: sh eng/fetch-appimage-test-tools.sh DIRECTORY}
mkdir -p "$tools"
tools=$(cd "$tools" && pwd -P)
arch=$(uname -m)
case "$arch" in
    x86_64)
        deploy_hash=c20cd71e3a4e3b80c3483cef793cda3f4e990aca14014d23c544ca3ce1270b4d
        tool_hash=ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0
        runtime_hash=2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d
        ;;
    aarch64)
        deploy_hash=620095110d693282b8ebeb244a95b5e911cf8f65f76c88b4b47d16ae6346fcff
        tool_hash=f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158
        runtime_hash=00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444
        ;;
    *) echo "Unsupported AppImage test architecture $arch" >&2; exit 1 ;;
esac

verify() {
    printf '%s  %s\n' "$1" "$2" | sha256sum --check --status
}
fetch() {
    file="$tools/${1##*/}"
    if [ ! -e "$file" ]; then
        pending=$(mktemp "$tools/download.XXXXXX")
        if ! curl --fail --location --silent --show-error --retry 3 "https://github.com/$1" -o "$pending" ||
            ! verify "$2" "$pending"; then
            rm -f -- "$pending"
            echo "Could not fetch and verify ${1##*/}" >&2
            return 1
        fi
        mv -- "$pending" "$file"
    fi
    if ! verify "$2" "$file"; then
        echo "Checksum mismatch for $file" >&2
        return 1
    fi
    chmod u+x "$file"
}

fetch "linuxdeploy/linuxdeploy/releases/download/1-alpha-20251107-1/linuxdeploy-$arch.AppImage" "$deploy_hash"
fetch "AppImage/appimagetool/releases/download/1.9.1/appimagetool-$arch.AppImage" "$tool_hash"
fetch "AppImage/type2-runtime/releases/download/20251108/runtime-$arch" "$runtime_hash"
printf '%s\n' "$tools"
