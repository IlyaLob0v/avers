#!/usr/bin/env bash
# Проверяем решения скрипта по кодам возврата, без Docker и настоящего дампа.
set -euo pipefail
# shellcheck disable=SC1091
source "$(dirname "${BASH_SOURCE[0]}")/stand.sh" help >/dev/null

DUMPS=$(mktemp -d)
trap 'rm -f "$DUMPS/sample.dmp" "$DUMPS/empty.dmp" "$DUMPS/steps"; rmdir "$DUMPS"' EXIT
printf 'fixture' >"$DUMPS/sample.dmp"
: >"$DUMPS/empty.dmp"

cmd_up() { echo up >>"$DUMPS/steps"; }
drop_ora_schema() { echo drop >>"$DUMPS/steps"; }
ora_sql() { cat >/dev/null; }
mock_import() { echo import >>"$DUMPS/steps"; return "$rc_fixture"; }
COMPOSE=(mock_import)
after_import() { echo checked >>"$DUMPS/steps"; }
cmd_accruals() { echo continued >>"$DUMPS/steps"; exit 0; }

check_import() {
  local command=$1 file=$2 rc_fixture=$3 expected=$4 steps=$5 result=0
  : >"$DUMPS/steps"
  (trap - EXIT; main "$command" "$file") >/dev/null 2>&1 || result=$?
  if [[ $result != "$expected" || $(paste -sd, "$DUMPS/steps") != "$steps" ]]; then
    echo "FAIL $command $file rc=$rc_fixture: exit=$result, steps=$(paste -sd, "$DUMPS/steps")" >&2
    return 1
  fi
}

for cmd in import import-exp; do
  check_import "$cmd" sample.dmp 0 0 up,drop,import,checked
  check_import "$cmd" sample.dmp 5 1 up,drop,import
  check_import "$cmd" sample.dmp 2 1 up,drop,import
  check_import "$cmd" empty.dmp 0 1 ''
  check_import "$cmd" missing.dmp 0 1 ''
  check_import "$cmd" ./sample.dmp 0 1 ''
done
check_import all sample.dmp 0 0 up,drop,import,checked,continued
check_import all empty.dmp 0 1 ''
check_import all sample.dmp 5 1 up,drop,import
echo "JACK: 15 проверок импорта пройдены"
