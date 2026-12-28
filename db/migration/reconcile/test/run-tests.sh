#!/usr/bin/env bash
# Автотесты сверки (db/migration/reconcile) на чистом PostgreSQL, без Oracle.
# Нужна роль с CREATEDB. В исходной базе не меняем контрольные запросы и схемы.
#   PGHOST=localhost PGUSER=avers PGPASSWORD=avers_dev PGDATABASE=avers bash db/migration/reconcile/test/run-tests.sh
set -euo pipefail
export PGOPTIONS="${PGOPTIONS:-} -c client_min_messages=warning"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d)"
maintenance="${PGDATABASE:-postgres}"
test_db="avers_recon_test_$$_${RANDOM}_$RANDOM"
created=false
cleanup() {
  rm -rf "$work"
  if [[ $created == true ]]; then dropdb --maintenance-db="$maintenance" "$test_db"; fi
}
trap cleanup EXIT
createdb --maintenance-db="$maintenance" --template=template0 "$test_db"
created=true
export PGDATABASE="$test_db"

echo "== 1. Функции сверки"
psql -X -q -v ON_ERROR_STOP=1 -f "$here/test.sql"

echo "== 2. Пустая бухгалтерская проверка блокирует приёмку"
psql -X -q -v ON_ERROR_STOP=1 <<'SQL'
drop schema if exists legacy_e2e cascade;
create schema legacy_e2e;
create table legacy_e2e.street (id integer primary key, name varchar(50), created date);
insert into legacy_e2e.street values (1, 'Учебная', '2001-02-03'), (2, 'Тестовая', null);
SQL
# Отпечаток «Oracle» в формате db/stand/oracle/fingerprint.sql
cat >"$work/oracle.csv" <<'CSV'
STREET;;rows;2
STREET;ID;nn;2
STREET;ID;sum;3
STREET;NAME;nn;2
STREET;NAME;len;15
STREET;CREATED;nn;1
STREET;CREATED;min;2001-02-03 00:00:00
STREET;CREATED;max;2001-02-03 00:00:00
CSV
if psql -X -q -v schema=legacy_e2e -v oracle_csv="$work/oracle.csv" -f "$here/../run.sql" >"$work/missing-business.txt" 2>&1; then
  echo "ОШИБКА: run.sql принял перенос без бухгалтерской сверки" >&2
  exit 1
fi
grep -q 'Бухгалтерская сверка не пройдена' "$work/missing-business.txt"
# Только синтетический тест: известные константы не являются рабочими запросами бухгалтерии.
psql -X -q -c "update recon.business_check set query = 'select ' || expected::text"

echo "== 3. Полный прогон run.sql: одинаковые данные → код 0"
psql -X -q -v schema=legacy_e2e -v oracle_csv="$work/oracle.csv" -f "$here/../run.sql" >"$work/ok.txt"
grep -q 'ИТОГ: расхождений нет' "$work/ok.txt"

echo "== 4. Расхождение бухгалтерии блокирует приёмку"
psql -X -q -c "update recon.business_check set query = 'select 1' where code = 'total_2026_08'"
if psql -X -q -v schema=legacy_e2e -v oracle_csv="$work/oracle.csv" -f "$here/../run.sql" >"$work/bad-business.txt" 2>&1; then
  echo "ОШИБКА: run.sql не заметил расхождение бухгалтерии" >&2
  exit 1
fi
grep -q 'Бухгалтерская сверка не пройдена' "$work/bad-business.txt"
echo "== 4а. Первая строка совпадает, но итогов несколько"
psql -X -q -v ON_ERROR_STOP=1 -c "update recon.business_check set query = 'select ' || expected::text || ' union all select 0' where code = 'total_2026_08'"
if psql -X -q -v schema=legacy_e2e -v oracle_csv="$work/oracle.csv" -f "$here/../run.sql" >"$work/multiple.txt" 2>&1; then
  echo "ОШИБКА: run.sql принял несколько контрольных сумм вместо одной" >&2
  exit 1
fi
grep -q 'Бухгалтерская сверка не пройдена' "$work/multiple.txt"
psql -X -q -c "update recon.business_check set query = 'select ' || expected::text"

echo "== 5. Полный прогон run.sql: расхождение → код не 0"
psql -X -q <<'SQL'
update legacy_e2e.street set name = 'Учебна' where id = 1;
SQL
if psql -X -q -v schema=legacy_e2e -v oracle_csv="$work/oracle.csv" -f "$here/../run.sql" >"$work/bad.txt" 2>&1; then
  echo "ОШИБКА: run.sql не заметил расхождение" >&2
  exit 1
fi
grep -q 'ИТОГ: есть расхождения' "$work/bad.txt"

echo "== 6. Пустая сторона → код не 0"
if psql -X -q -v schema=legacy_nothing -v oracle_csv="$work/oracle.csv" -f "$here/../run.sql" >"$work/empty.txt" 2>&1; then
  echo "ОШИБКА: run.sql принял сверку с пустой стороной" >&2
  exit 1
fi
grep -q 'сверять нечего' "$work/empty.txt"

echo "Все тесты сверки пройдены."
