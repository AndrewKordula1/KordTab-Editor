#!/bin/sh
# Install KordTab Editor for the current user — no sudo.
# Builds the self-contained linux-x64 Release (via ./build.sh) and
# installs it under ~/.local (override with PREFIX, e.g.
# PREFIX=/usr/local — the layout is $PREFIX/bin, $PREFIX/share/...).
# The publish output is a folder of assemblies, so it lives in
# $PREFIX/share/kordtab with a small launcher in $PREFIX/bin.
# No system packages are touched, and your settings and songs in
# ~/.config/KordTab are left alone.
#
# Usage: ./install.sh [--skip-build]
#   --skip-build   install the existing bin/linux-x64/ as it stands,
#                  without running build.sh first
set -e
cd "$(dirname "$0")"

SKIP_BUILD=0
case "${1:-}" in
    "") ;;
    --skip-build) SKIP_BUILD=1 ;;
    *)
        echo "install.sh: unknown option: $1" >&2
        echo "Usage: ./install.sh [--skip-build]" >&2
        exit 1
        ;;
esac

PREFIX="${PREFIX:-$HOME/.local}"
BIN_DIR="$PREFIX/bin"
APP_DIR="$PREFIX/share/kordtab"
ICON_THEME_DIR="$PREFIX/share/icons/hicolor"
APPS_DIR="$PREFIX/share/applications"
MIME_DIR="$PREFIX/share/mime"

# --- Build ---------------------------------------------------------------
if [ "$SKIP_BUILD" -eq 0 ]; then
    ./build.sh
fi
if [ ! -x bin/linux-x64/KordTab ]; then
    echo "install.sh: bin/linux-x64/KordTab not found. Run ./build.sh first." >&2
    exit 1
fi

# --- Install (overwrites whatever it replaces; no backups) ---------------
mkdir -p "$BIN_DIR" "$ICON_THEME_DIR/512x512/apps" "$APPS_DIR" "$MIME_DIR/packages"

# Replace the app folder wholesale, so assemblies from an older
# version cannot linger beside the new ones.
case "$APP_DIR" in
    */share/kordtab) rm -rf "$APP_DIR" ;;
    *) echo "install.sh: refusing to clear unexpected path: $APP_DIR" >&2; exit 1 ;;
esac
mkdir -p "$APP_DIR"
cp -a bin/linux-x64/. "$APP_DIR/"
# Debug symbols are build-machine baggage, not part of the app.
find "$APP_DIR" -name '*.pdb' -delete
chmod 755 "$APP_DIR/KordTab"

# Launcher on PATH. A wrapper rather than a symlink, so the .NET
# host always runs from the folder its assemblies are in.
cat > "$BIN_DIR/kordtab" <<EOF
#!/bin/sh
exec "$APP_DIR/KordTab" "\$@"
EOF
chmod 755 "$BIN_DIR/kordtab"

for sz in 16 24 32 48 64 128 256 512; do
    mkdir -p "$ICON_THEME_DIR/${sz}x${sz}/apps"
    install -m 644 "Assets/hicolor/${sz}x${sz}/apps/kordtab.png" \
        "$ICON_THEME_DIR/${sz}x${sz}/apps/kordtab.png"
done

# %f is the double-clicked file: KordTab opens a file named on the
# command line instead of the demo song or the last file.
cat > "$APPS_DIR/kordtab.desktop" <<EOF
[Desktop Entry]
Name=KordTab Editor
Comment=Multitrack guitar tab editor
Exec=$BIN_DIR/kordtab %f
Icon=kordtab
Type=Application
Categories=AudioVideo;Audio;Music;
MimeType=audio/x-tuxguitar;
StartupWMClass=KordTab
Terminal=false
EOF
chmod 644 "$APPS_DIR/kordtab.desktop"

# .tg is TuxGuitar's format, and KordTab reads and writes it, so this
# registers the shared audio/x-tuxguitar type TuxGuitar's own Linux
# packages use rather than inventing a KordTab-only one.  If TuxGuitar
# is installed too, both editors are offered for .tg files and the
# desktop keeps whichever default it already had; nothing here sets a
# default.  Only .tg is claimed: Guitar Pro, PowerTab and MIDI files
# open fine from the command line or File > Open, but their extensions
# belong to other apps first.
cat > "$MIME_DIR/packages/kordtab.xml" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<mime-info xmlns="http://www.freedesktop.org/standards/shared-mime-info">
  <mime-type type="audio/x-tuxguitar">
    <comment>Guitar tablature</comment>
    <glob pattern="*.tg"/>
  </mime-type>
</mime-info>
EOF
chmod 644 "$MIME_DIR/packages/kordtab.xml"

# --- Best-effort cache refreshes (never fail the install) ----------------
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    # A bare user hicolor dir may lack the index.theme the cache tool
    # wants; borrow the system one if there is one.
    if [ ! -f "$ICON_THEME_DIR/index.theme" ] \
       && [ -f /usr/share/icons/hicolor/index.theme ]; then
        cp /usr/share/icons/hicolor/index.theme "$ICON_THEME_DIR/index.theme" \
            || true
    fi
    gtk-update-icon-cache -q "$ICON_THEME_DIR" || true
fi

if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "$APPS_DIR" || true
fi

if command -v update-mime-database >/dev/null 2>&1; then
    update-mime-database "$MIME_DIR" || true
fi

# --- Report ----------------------------------------------------------------
echo "Installed:"
echo "  app:      $APP_DIR"
echo "  launcher: $BIN_DIR/kordtab"
echo "  icons:    $ICON_THEME_DIR/*/apps/kordtab.png"
echo "  menu:     $APPS_DIR/kordtab.desktop"
echo "  .tg type: $MIME_DIR/packages/kordtab.xml"
echo "Run 'kordtab' from a terminal ($BIN_DIR must be on your PATH),"
echo "or launch KordTab Editor from the app grid."
echo "Double-clicking a .tg file opens it in KordTab (if TuxGuitar is"
echo "installed too, pick KordTab under Open With to make it the default)."
