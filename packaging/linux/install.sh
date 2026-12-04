#!/usr/bin/env bash
set -euo pipefail

id=io.github.beepometer.eve-board-computer
data_home=${XDG_DATA_HOME:-$HOME/.local/share}
case $data_home in
    /*) ;;
    *) data_home=$HOME/.local/share ;;
esac
app_dir=$data_home/$id
bin=$HOME/.local/bin/eve-board-computer
desktop=$data_home/applications/$id.desktop
icon=$data_home/icons/hicolor/256x256/apps/$id.png
config_home=${XDG_CONFIG_HOME:-$HOME/.config}
case $config_home in
    /*) ;;
    *) config_home=$HOME/.config ;;
esac
autostart=$config_home/autostart/$id.desktop

desktop_exec_path() {
    # Exec expands field codes and applies both desktop-entry and command quoting.
    local path=$1
    path=${path//\\/\\\\\\\\}
    path=${path//\"/\\\\\"}
    path=${path//\$/\\\\\$}
    path=${path//\`/\\\\\`}
    path=${path//%/%%}
    path=${path//$'\n'/\\n}
    path=${path//$'\r'/\\r}
    printf '"%s"' "$path"
}

case ${1:-install} in
    install)
        source_dir=$(cd -- "$(dirname -- "$0")" && pwd -P)
        test -x "$source_dir/eve-board-computer"
        mkdir -p -- "$data_home" "$(dirname -- "$bin")" "$(dirname -- "$desktop")" "$(dirname -- "$icon")"
        stage=$(mktemp -d "$data_home/.$id.XXXXXXXX")
        trap 'rm -rf -- "$stage"' EXIT
        cp -R -- "$source_dir/." "$stage/"
        rm -rf -- "$app_dir"
        mv -- "$stage" "$app_dir"
        if [[ ! -e "$bin" && ! -L "$bin" ]]; then
            ln -sT -- "$app_dir/eve-board-computer" "$bin"
        elif [[ $(readlink -- "$bin" 2>/dev/null || true) != "$app_dir/eve-board-computer" ]]; then
            printf 'Kept existing command: %s\n' "$bin" >&2
        fi
        install -m 644 -- "$app_dir/$id.png" "$icon"

        exec_path=$(desktop_exec_path "$app_dir/eve-board-computer")
        while IFS= read -r line; do
            case $line in
                Exec=*) printf 'Exec=%s\n' "$exec_path" ;;
                *) printf '%s\n' "$line" ;;
            esac
        done < "$app_dir/$id.desktop" > "$desktop"
        ;;
    uninstall)
        # Preserve startup entries that point at a separate source or extracted build.
        if [[ -f "$autostart" && -d "$app_dir" ]]; then
            apphost=$(readlink -f -- "$app_dir/eve-board-computer")
            exec_path=$(desktop_exec_path "$apphost")
            if grep -Fxq -- "Exec=$exec_path \"--desktop\"" "$autostart"; then
                rm -- "$autostart"
            fi
        fi
        if [[ $(readlink -- "$bin" 2>/dev/null || true) == "$app_dir/eve-board-computer" ]]; then
            rm -- "$bin"
        fi
        rm -f -- "$desktop" "$icon"
        rm -rf -- "$app_dir"
        ;;
    *)
        echo "Usage: $0 [install|uninstall]" >&2
        exit 2
        ;;
esac
