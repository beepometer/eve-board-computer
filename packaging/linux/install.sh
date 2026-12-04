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
        ln -sfnT -- "$app_dir/eve-board-computer" "$bin"
        install -m 644 -- "$app_dir/$id.png" "$icon"

        # Exec expands field codes and applies both desktop-entry and command quoting.
        exec_path=$app_dir/eve-board-computer
        exec_path=${exec_path//\\/\\\\\\\\}
        exec_path=${exec_path//\"/\\\\\"}
        exec_path=${exec_path//\$/\\\\\$}
        exec_path=${exec_path//\`/\\\\\`}
        exec_path=${exec_path//%/%%}
        while IFS= read -r line; do
            case $line in
                Exec=*) printf 'Exec="%s" --desktop\n' "$exec_path" ;;
                *) printf '%s\n' "$line" ;;
            esac
        done < "$app_dir/$id.desktop" > "$desktop"
        ;;
    uninstall)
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
