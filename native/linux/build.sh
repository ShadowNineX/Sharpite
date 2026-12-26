#!/bin/sh
# Keep the established build entry point for source consumers.
exec sh "$(dirname "$0")/../rust/build.sh" "$@"
