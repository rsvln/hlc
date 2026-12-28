#!/bin/sh
# Установка / обновление HomeLabControl (без Docker) как службы systemd. Запускать из папки сборки:
#   sudo sh install.sh                                   # обновить установленный HLC или новая установка (спросит путь и порт)
#   sudo sh install.sh --path /opt/hlc --port 8080
#   sudo sh install.sh --admin admin --password 'secret123'
#   sudo sh install.sh --uninstall                       # служба и программа; config/ остаётся
#
# Уже установленный HLC (unit-файл службы) находится сам: путь берётся из WorkingDirectory.
# Не копируются и не меняются: config/ (конфиг, пользователи, ключи — если уже есть) и appsettings.Local.json.
# appsettings.Local.json создаётся при новой установке: порт (Urls) и, если заданы, HLC_ADMIN_USER / HLC_ADMIN_PASSWORD
# (администратор, который создаётся / восстанавливается при каждом старте — как в docker-compose).
set -e

INSTALL_PATH=
SERVICE=homeLabControl
PORT=
ADMIN_USER=
ADMIN_PASSWORD=
UNINSTALL=0

while [ $# -gt 0 ]; do
    case "$1" in
        --path) INSTALL_PATH="$2"; shift 2 ;;
        --service) SERVICE="$2"; shift 2 ;;
        --port) PORT="$2"; shift 2 ;;
        --admin) ADMIN_USER="$2"; shift 2 ;;
        --password) ADMIN_PASSWORD="$2"; shift 2 ;;
        --uninstall) UNINSTALL=1; shift ;;
        *) echo "Unknown option: $1"; exit 1 ;;
    esac
done

# Имя службы попадает в путь unit-файла — только буквы, цифры и _ . - ; не должно начинаться с - или .
case "$SERVICE" in
    ''|-*|.*|*[!a-zA-Z0-9_.-]*) echo "Invalid service name: '$SERVICE' (letters, digits, _ . - only; must not start with - or .)"; exit 1 ;;
esac

[ "$(id -u)" -eq 0 ] || { echo "Run as root: sudo sh $0 $*"; exit 1; }

# Вопрос с значением по умолчанию (Enter — принять); без терминала — сразу значение по умолчанию
ask() {
    answer=
    if [ -t 0 ]; then
        printf '%s [%s]: ' "$1" "$2" >&2
        read -r answer || answer=
    fi
    echo "${answer:-$2}"
}

EXE=HomeLabControl
UNIT=/etc/systemd/system/$SERVICE.service
SRC=$(cd "$(dirname "$0")" && pwd)

# Уже установленный HLC: путь из unit-файла службы
if [ -z "$INSTALL_PATH" ] && [ -f "$UNIT" ]; then
    INSTALL_PATH=$(sed -n 's/^WorkingDirectory=//p' "$UNIT" | head -n 1)
    [ -z "$INSTALL_PATH" ] || echo "Installed HomeLabControl found: service $SERVICE in $INSTALL_PATH"
fi
if [ -z "$INSTALL_PATH" ]; then
    if [ "$UNINSTALL" = 1 ]; then
        echo "No installed service $SERVICE found - nothing to uninstall (or pass --path / --service)"
        exit 0
    fi
    # Новая установка: путь и порт спрашиваем, Enter — значение по умолчанию
    INSTALL_PATH=$(ask "Install path" /srv/homeLabControl)
    if [ -z "$PORT" ]; then
        PORT=$(ask "Port" 8208)
        [ "$PORT" != 8208 ] || PORT=
    fi
fi
LOCAL="$INSTALL_PATH/appsettings.Local.json"

# ─── Удаление ────────────────────────────────────────────────────────────────

if [ "$UNINSTALL" = 1 ]; then
    # Fail closed: удаляем только выделенный каталог, подтверждённый unit-файлом службы; все проверки — до остановки, при любой ошибке ничего не удаляется
    case "$INSTALL_PATH" in
        /*) ;;
        *) echo "Uninstall refused: install path must be absolute, got '$INSTALL_PATH' (pass --path /opt/hlc)"; exit 1 ;;
    esac
    case "/${INSTALL_PATH#/}/" in
        *//*|*/../*|*/./*) echo "Uninstall refused: '$INSTALL_PATH' must not be / and must not contain '//', '.', '..' or a trailing slash"; exit 1 ;;
    esac
    case "${INSTALL_PATH#/}" in
        */*) ;;
        *) echo "Uninstall refused: '$INSTALL_PATH' is a top-level directory, not a dedicated HomeLabControl folder"; exit 1 ;;
    esac
    REAL_PATH=$(realpath "$INSTALL_PATH" 2>/dev/null) || REAL_PATH=
    [ "${REAL_PATH:-}" = "$INSTALL_PATH" ] || { echo "Uninstall refused: '$INSTALL_PATH' is missing or not a real path without symlinks (realpath: '${REAL_PATH:-unavailable}')"; exit 1; }
    EXPECTED_EXE="$INSTALL_PATH/$EXE"
    [ -f "$UNIT" ] || { echo "Uninstall refused: $UNIT not found - cannot verify that '$INSTALL_PATH' belongs to service $SERVICE; remove files by hand"; exit 1; }
    UNIT_EXE=$(sed -n 's/^ExecStart=//p' "$UNIT" | head -n 1 | sed 's/[[:space:]].*//')
    UNIT_DIR=$(sed -n 's/^WorkingDirectory=//p' "$UNIT" | head -n 1)
    { [ "$UNIT_EXE" = "$EXPECTED_EXE" ] && [ "$UNIT_DIR" = "$INSTALL_PATH" ] && [ -f "$EXPECTED_EXE" ]; } || { echo "Uninstall refused: service $SERVICE does not run '$EXPECTED_EXE' from '$INSTALL_PATH' (ExecStart='$UNIT_EXE', WorkingDirectory='$UNIT_DIR')"; exit 1; }
    systemctl disable --now "$SERVICE" || { echo "ERROR: failed to stop and disable service $SERVICE - nothing removed"; exit 1; }
    rm -f "$UNIT" || { echo "ERROR: failed to remove $UNIT"; exit 1; }
    systemctl daemon-reload || { echo "ERROR: systemctl daemon-reload failed - run it by hand"; exit 1; }
    # Всё, кроме config/ (конфиг, пользователи, SSH-ключ деплоя) и appsettings.Local.json
    find "$INSTALL_PATH" -mindepth 1 -maxdepth 1 ! -name config ! -name appsettings.Local.json -exec rm -rf {} + || { echo "ERROR: failed to remove files from $INSTALL_PATH"; exit 1; }
    echo "Service $SERVICE removed. Kept: $INSTALL_PATH/config and appsettings.Local.json (delete by hand if not needed)."
    exit 0
fi

# ─── Проверки ────────────────────────────────────────────────────────────────

[ -f "$SRC/$EXE" ] || { echo "$EXE not found next to the script ($SRC) — run install.sh from the HomeLabControl build folder"; exit 1; }

# .NET на Linux без libssl не запускается
HAS_SSL=0
for f in /usr/lib/libssl.so* /usr/lib64/libssl.so* /usr/lib/*/libssl.so* /lib/*/libssl.so*; do
    [ -e "$f" ] && HAS_SSL=1 && break
done
if [ "$HAS_SSL" = 0 ]; then
    echo "ERROR: libssl not found — install it first: apt install libssl3 | dnf install openssl-libs | apk add libssl3"
    exit 1
fi
command -v ssh-keygen >/dev/null 2>&1 || echo "WARNING: ssh-keygen not found — agent deploy and backup keys need it: apt install openssh-client"

if [ -n "$ADMIN_USER$ADMIN_PASSWORD" ]; then
    [ -n "$ADMIN_USER" ] && [ "${#ADMIN_PASSWORD}" -ge 8 ] || { echo "--admin and --password go together, password at least 8 characters"; exit 1; }
    case "$ADMIN_USER$ADMIN_PASSWORD" in *\"*|*\\*) echo "Admin name / password must not contain \" or \\"; exit 1 ;; esac
fi

# ─── Файлы ───────────────────────────────────────────────────────────────────

systemctl stop "$SERVICE" 2>/dev/null || true
mkdir -p "$INSTALL_PATH"

if [ "$SRC" != "$(cd "$INSTALL_PATH" && pwd)" ]; then
    find "$SRC" -mindepth 1 -maxdepth 1 ! -name appsettings.Local.json ! -name config -exec cp -a {} "$INSTALL_PATH/" \;
    # config/ из сборки (пример конфига) — только при первой установке
    if [ ! -f "$INSTALL_PATH/config/HomeLabControl.yaml" ] && [ -d "$SRC/config" ]; then
        mkdir -p "$INSTALL_PATH/config"
        cp -a "$SRC/config/." "$INSTALL_PATH/config/"
        echo "Sample config copied to $INSTALL_PATH/config — edit it in the UI: Config -> YAML"
    fi
    echo "Files copied to $INSTALL_PATH"
fi
# Распакованный на Windows архив теряет бит исполнения; агенты для деплоя — тоже
chmod +x "$INSTALL_PATH/$EXE" "$INSTALL_PATH/createdump" "$INSTALL_PATH/agent/linux-x64/HomeLabControlAgent" 2>/dev/null || true

# ─── Порт и администратор: appsettings.Local.json ────────────────────────────

if [ -f "$LOCAL" ]; then
    echo "appsettings.Local.json exists — kept"
    [ -z "$PORT$ADMIN_USER" ] || echo "WARNING: --port / --admin are not applied to an existing $LOCAL — edit it by hand and run: systemctl restart $SERVICE"
else
    {
        echo "{"
        [ -z "$ADMIN_USER" ] || echo "  \"HLC_ADMIN_USER\": \"$ADMIN_USER\","
        [ -z "$ADMIN_USER" ] || echo "  \"HLC_ADMIN_PASSWORD\": \"$ADMIN_PASSWORD\","
        echo "  \"Urls\": \"http://0.0.0.0:${PORT:-8208}\""
        echo "}"
    } > "$LOCAL"
    chmod 600 "$LOCAL"
    echo "appsettings.Local.json created"
fi

SERVICE_PORT=$(sed -n 's/.*"Urls": *"[^"]*:\([0-9]*\)".*/\1/p' "$LOCAL" | head -n 1)
SERVICE_PORT=${SERVICE_PORT:-8208}

# ─── Служба ──────────────────────────────────────────────────────────────────

sed -e "s#/srv/homeLabControl#$INSTALL_PATH#g" -e '/^#/d' "$SRC/homelabcontrol.service" > "$UNIT"
systemctl daemon-reload
systemctl enable "$SERVICE" >/dev/null 2>&1
systemctl restart "$SERVICE"

# ─── Проверка ────────────────────────────────────────────────────────────────

CODE=
if command -v curl >/dev/null 2>&1; then
    for i in $(seq 1 30); do
        CODE=$(curl -s -o /dev/null -w '%{http_code}' "http://localhost:$SERVICE_PORT/login" 2>/dev/null) || true
        case "$CODE" in 2*|3*) break ;; esac
        sleep 1
    done
fi

echo
case "$CODE" in
    2*|3*) echo "HomeLabControl is running: http://$(hostname):$SERVICE_PORT" ;;
    *) echo "Service: $(systemctl is-active "$SERVICE"). Log: journalctl -u $SERVICE -n 50" ;;
esac
[ -n "$ADMIN_USER" ] || grep -q HLC_ADMIN_USER "$LOCAL" || echo "No admin configured: the first visit opens /setup to create one."
