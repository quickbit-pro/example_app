#!/bin/sh
# Turns one customer PDF into raw pixels. Input on stdin: a line holding the longest side wanted in
# pixels, then the PDF bytes. Output on stdout: one binary PPM per page, at most 31 (the caller
# refuses anything over 30, so a longer document is rejected instead of silently cut).
#
# This is the only place a customer file is parsed. It must run with no network, no access to the
# application's files and a memory limit: on servers the systemd units beside this file do that.
set -eu
PATH=/usr/bin:/bin:/usr/local/bin:/opt/homebrew/bin
export PATH
IFS= read -r side || exit 64
case "$side" in ''|*[!0-9]*) exit 64 ;; esac
[ "${#side}" -le 4 ] && [ "$side" -ge 16 ] && [ "$side" -le 2000 ] || exit 64

umask 077
dir=$(mktemp -d)
trap 'rm -rf "$dir"' EXIT INT TERM
# One byte over the limit is kept so an oversized input fails the size test below.
head -c 12582913 > "$dir/in.pdf"
[ "$(wc -c < "$dir/in.pdf")" -le 12582912 ] || exit 65

ulimit -t 30 2>/dev/null || true
ulimit -v 1572864 2>/dev/null || true
ulimit -f 262144 2>/dev/null || true
ulimit -c 0 2>/dev/null || true
pdftoppm -q -f 1 -l 31 -scale-to "$side" "$dir/in.pdf"
