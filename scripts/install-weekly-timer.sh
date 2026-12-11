#!/usr/bin/env bash
set -euo pipefail

case "${1:-}" in
    "")     mode=preview ;;
    --live) mode=live ;;
    *) echo "Usage: $0 [--live]" >&2; exit 2 ;;
esac
if (( $# > 1 )); then echo "Usage: $0 [--live]" >&2; exit 2; fi

cd "$(dirname "$0")/.."
dotnet=$(command -v dotnet)
app="${XDG_DATA_HOME:-$HOME/.local/share}/timecamp-seeder"
units="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
state="${XDG_STATE_HOME:-$HOME/.local/state}/timecamp-seeder"
mkdir -p "$units"
"$dotnet" publish TimeCampSeederApp.csproj -c Release -o "$app"

args=--dry-run
if [[ "$mode" == live ]]; then
    mkdir -p "$state"
    if [[ ! -e "$state/next-week" ]]; then
        # Start with the week due at the next Monday 09:00 run.
        export TZ=America/Argentina/Buenos_Aires
        offset=$(( $(date +%u) - 1 ))
        if (( offset == 0 && 10#$(date +%H) < 9 )); then offset=7; fi
        date -d "today -$offset days" +%F > "$state/next-week"
    fi
    args="--catch-up-file \"$state/next-week\""
fi

cat > "$units/timecamp-seeder.service" <<EOF
[Unit]
Description=Seed completed weeks in TimeCamp
StartLimitIntervalSec=2h
StartLimitBurst=4

[Service]
Type=oneshot
WorkingDirectory=$PWD
Environment=TZ=America/Argentina/Buenos_Aires
ExecStart="$dotnet" "$app/TimeCampSeederApp.dll" seed --previous-week $args
Restart=on-failure
RestartSec=15min
EOF

cat > "$units/timecamp-seeder.timer" <<'EOF'
[Unit]
Description=Run TimeCampSeeder every Monday morning

[Timer]
OnCalendar=Mon *-*-* 09:00:00 America/Argentina/Buenos_Aires
Persistent=true

[Install]
WantedBy=timers.target
EOF

systemd-analyze --user verify "$units/timecamp-seeder.service" "$units/timecamp-seeder.timer"
systemctl --user daemon-reload
systemctl --user enable timecamp-seeder.timer
systemctl --user restart timecamp-seeder.timer
echo "TimeCampSeeder mode: $mode"
systemctl --user list-timers timecamp-seeder.timer --no-pager
