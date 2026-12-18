#!/bin/sh
# Uninstall KordTab Editor for the current user.
# Removes exactly what install.sh put under ~/.local (override with
# PREFIX, same as install.sh): the app folder, the launcher, the
# icon, the menu entry, and the .tg MIME type.  Your settings, autosave and recent
# files in ~/.config/KordTab are kept, and the project directory
# itself (source, build output) is not touched.  Safe to run more
# than once.

PREFIX="${PREFIX:-$HOME/.local}"
BIN_DIR="$PREFIX/bin"
APP_DIR="$PREFIX/share/kordtab"
ICON_THEME_DIR="$PREFIX/share/icons/hicolor"
APPS_DIR="$PREFIX/share/applications"
MIME_DIR="$PREFIX/share/mime"

# --- Remove, reporting only what was actually there ----------------------
if [ -d "$APP_DIR" ]; then
    case "$APP_DIR" in
        */share/kordtab) rm -rf "$APP_DIR" && echo "Removed: $APP_DIR" ;;
        *) echo "uninstall.sh: refusing to clear unexpected path: $APP_DIR" >&2; exit 1 ;;
    esac
fi

remove_one () {
    if [ -e "$1" ]; then
        rm -f "$1" && echo "Removed: $1"
    fi
}

remove_one "$BIN_DIR/kordtab"
for sz in 16 24 32 48 64 128 256 512; do
    remove_one "$ICON_THEME_DIR/${sz}x${sz}/apps/kordtab.png"
done
remove_one "$APPS_DIR/kordtab.desktop"
remove_one "$MIME_DIR/packages/kordtab.xml"

# --- Best-effort cache refreshes (never fail the uninstall) --------------
if command -v gtk-update-icon-cache >/dev/null 2>&1 \
   && [ -f "$ICON_THEME_DIR/index.theme" ]; then
    gtk-update-icon-cache -q "$ICON_THEME_DIR" || true
fi

if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "$APPS_DIR" || true
fi

if command -v update-mime-database >/dev/null 2>&1 \
   && [ -d "$MIME_DIR/packages" ]; then
    update-mime-database "$MIME_DIR" || true
fi

echo "Uninstall complete. Settings in ~/.config/KordTab were kept."
