#!/usr/bin/env bash
# Bundle the X session-management libraries (libICE, libSM) into a linux-x64 publish
# directory.
#
# WHY THIS EXISTS: the X11 layer of Avalonia loads libICE.so.6 when the app starts, with no
# option that turns it off (X11Platform.Initialize builds X11PlatformLifetimeEvents, and its
# constructor calls IceAddConnectionWatch). On a system without the library - a minimal
# Wayland desktop that runs X programs through XWayland, a container, WSL - the app ended
# with an unhandled DllNotFoundException before it had a window. An AppImage has no way to
# declare a dependency, so it carries the libraries, as it carries libvlc.
#
# The app uses these copies ONLY when the system has none (see Program.LoadLinuxSessionLibraries):
# a system's own libICE belongs to that system's X setup and is the better one to use.
#
# libbsd and libmd come with them because Debian's libICE links libbsd, and a distribution
# whose own libICE does not (Fedora) has no reason to have libbsd installed.
#
# WHERE THE BYTES COME FROM: Debian bookworm's pool, pinned by version AND SHA-256. The
# digests are the ones Debian publishes in its signed Packages index, not hashes computed over
# a download. To re-pin (new version or suite):
#
#   curl -s https://deb.debian.org/debian/dists/bookworm/main/binary-amd64/Packages.gz \
#     | gzip -d | awk -v RS= '/^Package: (libice6|libsm6|libbsd0|libmd0)\n/ \
#       { n=split($0, l, "\n"); for (i=1;i<=n;i++) if (l[i] ~ /^(Package|Version|Filename|SHA256):/) print l[i] }'
#
# Usage: scripts/fetch-x11-session-linux.sh <publish-dir>

set -euo pipefail

PUBLISH="${1:?usage: fetch-x11-session-linux.sh <publish-dir>}"
[ -d "$PUBLISH" ] || { echo "publish directory not found: $PUBLISH" >&2; exit 1; }

MIRROR="https://deb.debian.org/debian"

# package|version|relative path in the pool|sha256|library file
PACKAGES=(
    "libmd0|1.0.4-2|pool/main/libm/libmd/libmd0_1.0.4-2_amd64.deb|03539fd30c509e27101d13a56e52eda9062bdf1aefe337c07ab56def25a13eab|libmd.so.0"
    "libbsd0|0.11.7-2|pool/main/libb/libbsd/libbsd0_0.11.7-2_amd64.deb|bb31cc8b40f962a85b2cec970f7f79cc704a1ae4bad24257a822055404b2c60b|libbsd.so.0"
    "libice6|1.0.10-1|pool/main/libi/libice/libice6_1.0.10-1_amd64.deb|452796e565c9d42386bd59990000ae9c37d85e142e00ee2b14df0787e2bbf970|libICE.so.6"
    "libsm6|1.2.3-1|pool/main/libs/libsm/libsm6_1.2.3-1_amd64.deb|22a420890489023346f30fecef14ea900a0788e7bf959ef826aabb83944fccfb|libSM.so.6"
)

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

DEST="$PUBLISH/x11"
mkdir -p "$DEST"

for entry in "${PACKAGES[@]}"; do
    IFS='|' read -r name version path want library <<< "$entry"
    deb="$WORK/$name.deb"

    echo "==> $name $version"
    curl -fsSL "$MIRROR/$path" -o "$deb"

    got="$(sha256sum "$deb" | cut -d' ' -f1)"
    if [ "$got" != "$want" ]; then
        echo "SHA-256 mismatch for $name" >&2
        echo "  expected $want" >&2
        echo "  actual   $got" >&2
        exit 1
    fi

    # A .deb is an ar archive whose data member is a tarball; ar and tar are on every host.
    ( cd "$WORK" && ar x "$deb" && mkdir -p "extract-$name" && tar -xf data.tar.* -C "extract-$name" && rm -f data.tar.* control.tar.* debian-binary )

    # Resolved through its symlink, so the package carries a real file under the name the
    # loader asks for.
    found="$(find "$WORK/extract-$name" -name "$library" | head -1)"
    [ -n "$found" ] || { echo "$library was not found in $name" >&2; exit 1; }
    cp -L "$found" "$DEST/$library"

    # Each library travels with Debian's own statement of its copyright and licence.
    cp "$WORK/extract-$name/usr/share/doc/$name/copyright" "$DEST/$library.copyright"
done

# Assert the four load with what is in the bundle plus a base system, the same check
# fetch-vlc-linux.sh makes: DT_NEEDED is walked, not `ldd`, so the answer does not depend on
# what the build host has installed. libuuid is part of util-linux, which no system is without.
BASELINE_LIBS="ld-linux-x86-64.so.2 libc.so.6 libm.so.6 libdl.so.2 libpthread.so.0 librt.so.1 libgcc_s.so.1 libuuid.so.1"

unmet=""
for so in "$DEST"/*.so.[0-9]; do
    for need in $(objdump -p "$so" | awk '/NEEDED/ { print $2 }'); do
        case " $BASELINE_LIBS " in *" $need "*) continue ;; esac
        [ -e "$DEST/$need" ] && continue
        unmet="$unmet  $(basename "$so") needs $need"$'\n'
    done
done

if [ -n "$unmet" ]; then
    echo "the bundled X session libraries have dependencies that are neither bundled nor part of a base system:" >&2
    printf '%s' "$unmet" >&2
    exit 1
fi

echo "bundled X session libraries: $(cd "$DEST" && ls *.so.[0-9] | tr '\n' ' ')($(du -sh "$DEST" | cut -f1))"
