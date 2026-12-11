#!/usr/bin/env sh
set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)

rm -rf "$SCRIPT_DIR/ModTemplate/bin" "$SCRIPT_DIR/ModTemplate/obj"
