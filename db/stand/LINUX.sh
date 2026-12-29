#!/usr/bin/env bash
# Run from the extracted kit. No JACK data or credentials required.
set -euo pipefail
umask 077
cd -- "$(dirname -- "$0")"
if [[ -f rehearse.py ]]; then cd ../..; fi
if (( $# > 1 )) || [[ ${1:-check} != check && ${1:-check} != prepare ]]; then
    echo "Используйте bash LINUX.sh check или bash LINUX.sh prepare" >&2
    exit 2
fi
[[ $(uname -s) == Linux && $(uname -m) == x86_64 ]] || { echo "СТОП. Нужен Linux x86-64."; exit 1; }
work="${AVERS_WORK:-$HOME/avers-trials}"
[[ $work == /* ]] || { echo "СТОП. Укажите абсолютный путь AVERS_WORK."; exit 1; }
if [[ ! -e $work && $work == "$HOME/avers-trials" ]]; then
    if [[ ${1:-check} == prepare ]]; then mkdir -m 700 -- "$work"; else work=$HOME; fi
fi
[[ -d $work && -w $work ]] || { echo "СТОП. Проверьте доступ к рабочей папке."; exit 1; }
echo "Linux x86-64. Доступно процессоров: $(nproc)"
awk '/^MemTotal:|^MemAvailable:/ {printf "%s %.1f GiB\n", $1, $2/1048576}' /proc/meminfo
df -Pk -- "$work" | awk 'END {printf "Свободно для работы: %.1f GiB\n", $4/1048576}'
python3 -I -B -c 'import sys; sys.exit(sys.version_info < (3,10))' || { echo "СТОП. Нужен Python 3.10+."; exit 1; }
command -v docker >/dev/null || { echo "СТОП. Нужен локальный Docker с Compose."; exit 1; }
exec python3 -I -B -X utf8 db/stand/rehearse.py "${1:-check}" --work "$work"
