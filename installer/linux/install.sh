#!/usr/bin/env bash
# Clippy for Linux -- user-local install (no sudo).
#
# Packs into Clippy-linux-x64.tar.gz next to the binary; installs into
# ~/.local/share/Clippy, links ~/.local/bin/clippy, registers the desktop
# entry and the systemd --user autostart. Existing config.json,
# portal_token.txt and clips/ are preserved: updating is an in-place copy.
set -euo pipefail

APP_DIR="$HOME/.local/share/Clippy"
BIN_DIR="$HOME/.local/bin"
SRC_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if [ ! -x "$SRC_DIR/Clippy" ]; then
    echo "error: $SRC_DIR/Clippy not found -- run this script from the archive root." >&2
    exit 1
fi

# --help touches nothing, so this only shows whether the binary starts here at all: it does not on a
# system with an older glibc. Asked before anything that works is replaced.
if ! "$SRC_DIR/Clippy" --help >/dev/null; then
    echo "error: Clippy does not run on this system (see the message above). Nothing was installed." >&2
    exit 1
fi

mkdir -p "$APP_DIR" "$BIN_DIR"

# The binary and the shipped files. User data (config.json, portal_token.txt,
# clips/, logs/) is never touched: an update is a copy over it.
install -m 755 "$SRC_DIR/Clippy" "$APP_DIR/Clippy"
[ -f "$SRC_DIR/libclippy_linux.so" ] && install -m 755 "$SRC_DIR/libclippy_linux.so" "$APP_DIR/libclippy_linux.so" || true
for file in config.example.json LICENSE THIRD-PARTY-NOTICES.md THIRD-PARTY-NOTICES-DOTNET.txt; do
    [ -f "$SRC_DIR/$file" ] && install -m 644 "$SRC_DIR/$file" "$APP_DIR/$file" || true
done
[ -f "$SRC_DIR/uninstall.sh" ] && install -m 755 "$SRC_DIR/uninstall.sh" "$APP_DIR/uninstall.sh" || true

# ~/.local/bin/clippy -- the form compositor shortcuts and terminal use.
ln -sfn "$APP_DIR/Clippy" "$BIN_DIR/clippy"
case ":$PATH:" in
    *":$BIN_DIR:"*) ;;
    *) echo "note: $BIN_DIR is not on PATH -- add it to use 'clippy' from a terminal." ;;
esac

# Menu entry (the app itself generates the icon into the hicolor theme on
# its first run and rewrites this file with the exact binary path).
mkdir -p "$HOME/.local/share/applications"
# Exec is quoted per the desktop-entry spec: a $HOME with spaces must not break
# the entry the way an unquoted path would. The app's own EnsureDesktopFile
# trims the quotes when comparing, so both writers agree on the same file.
cat > "$HOME/.local/share/applications/clippy.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Clippy
Comment=Instant replay recorder
Exec="$APP_DIR/Clippy"
Icon=clippy
Terminal=false
Categories=Utility;AudioVideo;Recorder;
DESKTOP

# Autostart: systemd --user when the session has one, XDG autostart otherwise.
# is-system-running exits non-zero for "degraded" too, and with pipefail a plain
# `... | grep -q degraded` would eat the match -- so the state is captured first.
SYSTEMD_STATE="$(systemctl --user is-system-running 2>/dev/null || true)"
if [ "$SYSTEMD_STATE" = "running" ] || [ "$SYSTEMD_STATE" = "degraded" ]; then
    mkdir -p "$HOME/.config/systemd/user"
    # default.target is reached at login, before the compositor. It is the only hook in a session that
    # never reaches graphical-session.target, so it stays unless this session shows it is not needed.
    WANTED_BY="graphical-session.target default.target"
    if systemctl --user is-active --quiet graphical-session.target; then
        WANTED_BY="graphical-session.target"
    fi
    cat > "$HOME/.config/systemd/user/clippy.service" <<SERVICE
[Unit]
Description=Clippy Instant Replay Recorder
# Ordering AFTER the portal pair: xdg-desktop-portal elects its backends once at
# startup, and a recorder starting too early would pull it up half-assembled --
# without the ScreenCast interface -- and keep it that way for the whole session.
After=graphical-session.target pipewire.service pipewire-pulse.service xdg-desktop-portal.service plasma-xdg-desktop-portal-kde.service
PartOf=graphical-session.target

[Service]
Type=simple
WorkingDirectory=$APP_DIR
ExecStart="$APP_DIR/Clippy"
Restart=on-failure
RestartSec=3

[Install]
WantedBy=$WANTED_BY
SERVICE
    systemctl --user daemon-reload
    # Not enable, which would leave the link that an earlier version made under default.target.
    systemctl --user reenable clippy.service
    # A previous install on a session without systemd may have left an XDG autostart entry: with
    # the unit enabled too, the next login would launch two recorders -- the old entry goes.
    rm -f "$HOME/.config/autostart/clippy.desktop"
    if systemctl --user is-active --quiet clippy.service; then
        systemctl --user restart clippy.service
        echo "Autostart: systemd --user clippy.service enabled and restarted with the new version."
    elif pgrep -x Clippy >/dev/null 2>&1; then
        # Started by hand: the unit is not started now, or two recorders would race for the portal.
        echo "Clippy is already running -- autostart enabled without starting a second copy."
        echo "The running copy is still the old version: quit it and start Clippy again."
    else
        systemctl --user start clippy.service
        echo "Autostart: systemd --user clippy.service enabled and started."
    fi
else
    mkdir -p "$HOME/.config/autostart"
    cat > "$HOME/.config/autostart/clippy.desktop" <<AUTOSTART
[Desktop Entry]
Type=Application
Name=Clippy
Exec="$APP_DIR/Clippy"
Icon=clippy
Terminal=false
X-GNOME-Autostart-enabled=true
AUTOSTART
    echo "systemd --user is unavailable -- XDG autostart entry created instead."
fi

# The ways to the F8/F9 hotkeys, the one that costs nothing first. A member of the
# input group has them already. No argument to id: the calling user is the default,
# and $USER is not guaranteed to exist (set -u makes a bare reference an error --
# seen as "USER: unbound variable" in a clean env).
if ! id -nG | grep -qw input; then
    cat <<HINT

NOTE on the F8/F9 hotkeys: KDE Plasma and other desktops with the global shortcuts
portal ask about them when Clippy starts, and on X11 they just work. Anywhere else,
bind these commands in the shortcut settings of your compositor (Niri: config.kdl):
    clippy --save-short
    clippy --save-long
The last resort is the input group. Clippy then reads the keyboard directly, but so
can every other program you run:
    sudo usermod -aG input \$USER      (then log in again)
    sudo gpasswd -d \$USER input       (to undo it)
HINT
fi

echo
echo "On Wayland your desktop asks once which screen Clippy may record. Nothing is recorded until"
echo "you choose one; later that is 'Select Screen' in the tray menu."
echo
echo "Installed: $APP_DIR"
echo "Launch:    'Clippy' from the application menu, or 'clippy' from a terminal."
echo "Uninstall: $APP_DIR/uninstall.sh (keeps your clips and settings)"
